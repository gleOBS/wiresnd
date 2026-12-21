using System;
using System.Globalization;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Threading;
using WireSnd.Inputs.Dlna;

namespace WireSnd.Platform.Windows
{
    /// <summary>
    /// Decodes MP3, AAC / M4A, FLAC (Windows 10) and WMA through the Media Foundation Source Reader, by direct COM
    /// interop. The data comes through our own HTTP stream (redirects, Range, cancellation), not through MF's own
    /// network stack. Where Media Foundation or a codec is missing (N editions, old Windows) the factory throws
    /// <see cref="NotSupportedException"/>, and <see cref="MimeTypes"/> lists only what is installed.
    /// </summary>
    public sealed class MediaFoundationDecoderFactory : IMediaDecoderFactory, IMediaFormatSupport
    {
        static readonly string[] FlacTypes = { "audio/flac", "audio/x-flac" };
        static readonly string[] AacTypes = { "audio/aac", "audio/aacp", "audio/x-aac", "audio/mp4", "audio/x-m4a", "audio/m4a" };
        static readonly string[] Mp3Types = { "audio/mpeg", "audio/mp3", "audio/x-mpeg" };
        static readonly object init = new object();
        static int state;   // 0 not tried, 1 started, −1 unavailable
        static string[] mimes;

        /// <summary>True when Media Foundation could be started on this machine.</summary>
        public static bool IsAvailable => EnsureStarted();

        static bool EnsureStarted()
        {
            if (state != 0) return state > 0;
            lock (init)
            {
                if (state != 0) return state > 0;
                try { state = Mf.MFStartup(Mf.Version, 0) >= 0 ? 1 : -1; }
                catch (Exception) { state = -1; }   // DllNotFound / EntryPointNotFound: no Media Foundation
                return state > 0;
            }
        }

        /// <summary>MIME types of the codecs that are really installed (empty when Media Foundation is missing).</summary>
        public IReadOnlyList<string> MimeTypes
        {
            get
            {
                if (mimes != null) return mimes;
                var l = new List<string>();
                if (EnsureStarted())
                {
                    try
                    {
                        if (Mf.HasDecoder(Mf.AudioFormat(0x0055))) l.AddRange(Mp3Types);
                        if (Mf.HasDecoder(Mf.AudioFormat(0x1610))) l.AddRange(AacTypes);
                        if (Mf.HasDecoder(Mf.AudioFormat(0xF1AC))) l.AddRange(FlacTypes);
                        if (Mf.HasDecoder(Mf.AudioFormat(0x0161)) || Mf.HasDecoder(Mf.AudioFormat(0x0162))) l.Add("audio/x-ms-wma");
                    }
                    catch (Exception) { }
                }
                mimes = l.ToArray();
                return mimes;
            }
        }

        /// <inheritdoc/>
        public IMediaDecoder Open(Uri url, string mimeHint, long startPositionMs)
        {
            if (url == null) throw new ArgumentNullException(nameof(url));
            if (!EnsureStarted()) throw new NotSupportedException(L.T("mf.unavailable"));
            var stream = HttpMediaStream.Open(url, 0);
            try
            {
                Stream data = stream;
                if (stream.KnownLength < 0)
                {
                    // chunked / no Content-Length (the Windows media server does this): Media Foundation needs a size and seeking,
                    // so the body is read to memory first (bounded; a stream that never ends is refused)
                    data = SpoolToMemory(stream);
                }
                return new MfDecoder(stream, data, url, string.IsNullOrEmpty(mimeHint) ? stream.ContentType : mimeHint, startPositionMs);
            }
            catch (Exception)
            {
                stream.Dispose();
                throw;
            }
        }

        const long MaxSpoolBytes = 256L * 1024 * 1024;

        static MemoryStream SpoolToMemory(HttpMediaStream s)
        {
            var ms = new MemoryStream();
            var buf = new byte[65536];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                ms.Write(buf, 0, n);
                if (ms.Length > MaxSpoolBytes) { ms.Dispose(); throw new NotSupportedException(L.T("mf.tooLong")); }
            }
            ms.Position = 0;
            return ms;
        }

        // ---- decoder -----------------------------------------------------------------------------------

        sealed class MfDecoder : IMediaDecoder
        {
            const int MaxSampleFloats = 384000 * 2 * 2;
            const uint FirstAudio = 0xFFFFFFFD, AllStreams = 0xFFFFFFFE, MediaSource = 0xFFFFFFFF;
            readonly object gate = new object();
            readonly HttpMediaStream http;
            readonly ComStream com;
            IMFByteStream byteStream;
            IMFSourceReader reader;
            int disposed;
            bool eof;
            float[] pend = Array.Empty<float>();
            int pendPos, pendLen;   // floats
            readonly int rate;
            readonly long duration;

            readonly Stream body;

            public MfDecoder(HttpMediaStream http, Stream body, Uri url, string mime, long startMs)
            {
                this.http = http;
                this.body = body;
                com = new ComStream(body);
                try
                {
                    Check(Mf.MFCreateMFByteStreamOnStream(com, out byteStream), L.T("mf.w.stream"));
                    try
                    {
                        var attrs = (IMFAttributes)byteStream;
                        var kn = Mf.ByteStreamOriginName; attrs.SetString(ref kn, url.AbsolutePath);
                        if (!string.IsNullOrEmpty(mime)) { var kc = Mf.ByteStreamContentType; attrs.SetString(ref kc, mime); }
                    }
                    catch (Exception) { }
                    Check(Mf.MFCreateSourceReaderFromByteStream(byteStream, null, out reader), L.T("mf.w.format"));
                    Check(reader.SetStreamSelection(AllStreams, 0), L.T("mf.w.select"));
                    Check(reader.SetStreamSelection(FirstAudio, 1), L.T("mf.w.noAudio"));

                    int nativeRate = 44100;
                    if (reader.GetNativeMediaType(FirstAudio, 0, out var native) >= 0 && native != null)
                    {
                        var k = Mf.MtSamplesPerSecond;
                        if (native.GetUINT32(ref k, out int r) >= 0 && r >= 8000 && r <= 384000) nativeRate = r;
                        Marshal.FinalReleaseComObject(native);
                    }
                    Check(Mf.MFCreateMediaType(out var want), L.T("mf.w.type"));
                    try
                    {
                        var major = Mf.MediaTypeAudio; var sub = Mf.AudioFormatFloat;
                        var kMajor = Mf.MtMajorType; var kSub = Mf.MtSubtype;
                        want.SetGUID(ref kMajor, ref major);
                        want.SetGUID(ref kSub, ref sub);
                        Set(want, Mf.MtChannels, 2);
                        Set(want, Mf.MtSamplesPerSecond, nativeRate);
                        Set(want, Mf.MtBitsPerSample, 32);
                        Set(want, Mf.MtBlockAlignment, 8);
                        Set(want, Mf.MtAvgBytesPerSecond, nativeRate * 8);
                        Set(want, Mf.MtAllSamplesIndependent, 1);
                        Check(reader.SetCurrentMediaType(FirstAudio, IntPtr.Zero, want), L.T("mf.w.float"));
                    }
                    finally { Marshal.FinalReleaseComObject(want); }

                    rate = nativeRate;
                    if (reader.GetCurrentMediaType(FirstAudio, out var cur) >= 0 && cur != null)
                    {
                        var k = Mf.MtSamplesPerSecond;
                        if (cur.GetUINT32(ref k, out int r) >= 0 && r >= 8000) rate = r;
                        Marshal.FinalReleaseComObject(cur);
                    }

                    duration = -1;
                    var pv = new PropVariant();
                    var kd = Mf.PdDuration;
                    if (reader.GetPresentationAttribute(MediaSource, ref kd, ref pv) >= 0 && pv.vt == 21) duration = pv.value / 10000;   // VT_UI8, 100 ns
                    if (startMs > 0)
                    {
                        var none = Guid.Empty;
                        var pos = new PropVariant { vt = 20, value = startMs * 10000 };   // VT_I8
                        Check(reader.SetCurrentPosition(ref none, ref pos), L.T("mf.w.seek"));
                    }
                }
                catch (Exception)
                {
                    Dispose();
                    throw;
                }
            }

            static void Set(IMFAttributes a, Guid key, int value) => a.SetUINT32(ref key, value);

            Exception Failure(int hr, string what)
            {
                var inner = com.LastError;
                if (inner != null) return new IOException(L.T("mf.readErr", inner.Message), inner);
                return new NotSupportedException(L.T("mf.notOpened", what, hr.ToString("X8", CultureInfo.InvariantCulture)));
            }

            void Check(int hr, string what)
            {
                if (hr < 0) throw Failure(hr, what);
            }

            public int SampleRate => rate;
            public long DurationMs => duration;

            public int Read(float[] dst, int maxFrames)
            {
                lock (gate)
                {
                    if (disposed != 0 || eof || maxFrames <= 0) return 0;
                    int want = Math.Min(maxFrames, dst.Length / 2);
                    while (pendPos >= pendLen)
                    {
                        if (!Fetch()) return 0;
                    }
                    int frames = Math.Min(want, (pendLen - pendPos) / 2);
                    Array.Copy(pend, pendPos, dst, 0, frames * 2);
                    pendPos += frames * 2;
                    return frames;
                }
            }

            /// <summary>Next decoded sample into <c>pend</c>; false at the end of the stream.</summary>
            bool Fetch()
            {
                pendPos = pendLen = 0;
                for (int guard = 0; guard < 1000; guard++)
                {
                    int hr = reader.ReadSample(FirstAudio, 0, out _, out uint flags, out _, out IMFSample sample);
                    if (disposed != 0) return false;
                    if (hr < 0) throw com.LastError != null ? (Exception)new IOException(L.T("mf.readErr", com.LastError.Message), com.LastError) : new IOException(L.T("mf.decodeErr", hr.ToString("X8", CultureInfo.InvariantCulture)));
                    if ((flags & 1) != 0) throw new IOException(L.T("mf.streamErr"));
                    if ((flags & 0x20) != 0)   // the output type changed in the middle: a stream we cannot follow
                    {
                        int newRate = rate;
                        if (reader.GetCurrentMediaType(FirstAudio, out var cur) >= 0 && cur != null)
                        {
                            var k = Mf.MtSamplesPerSecond;
                            cur.GetUINT32(ref k, out newRate);
                            Marshal.FinalReleaseComObject(cur);
                        }
                        if (newRate != rate) { if (sample != null) Marshal.FinalReleaseComObject(sample); throw new NotSupportedException(L.T("mf.rateChange")); }
                    }
                    if (sample != null)
                    {
                        try
                        {
                            if (sample.ConvertToContiguousBuffer(out var buf) >= 0 && buf != null)
                            {
                                try
                                {
                                    if (buf.Lock(out IntPtr p, out _, out int len) >= 0)
                                    {
                                        try
                                        {
                                            int floats = len / 4;
                                            // a hostile file must not make the decoder ask for an unbounded buffer: two seconds of stereo at the highest rate is the ceiling
                                            if (len < 0 || floats > MaxSampleFloats) throw new IOException(L.T("mf.bigBlock"));
                                            if (floats > 0)
                                            {
                                                if (pend.Length < floats) pend = new float[floats];
                                                Marshal.Copy(p, pend, 0, floats);
                                                pendLen = floats & ~1;
                                            }
                                        }
                                        finally { buf.Unlock(); }
                                    }
                                }
                                finally { Marshal.FinalReleaseComObject(buf); }
                            }
                        }
                        finally { Marshal.FinalReleaseComObject(sample); }
                    }
                    if (pendLen > 0) return true;
                    if ((flags & 2) != 0) { eof = true; return false; }
                }
                return false;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                http.Dispose();   // first: a ReadSample blocked on the network fails and returns
                lock (gate)
                {
                    if (reader != null) { Marshal.FinalReleaseComObject(reader); reader = null; }
                    if (byteStream != null) { Marshal.FinalReleaseComObject(byteStream); byteStream = null; }
                    if (!ReferenceEquals(body, http)) { try { body.Dispose(); } catch (Exception) { } }
                }
            }
        }

        /// <summary>The managed stream as an IStream for MFCreateMFByteStreamOnStream.</summary>
        [ClassInterface(ClassInterfaceType.None)]
        sealed class ComStream : IStream
        {
            readonly Stream s;
            readonly object sync = new object();
            public Exception LastError;

            public ComStream(Stream s) { this.s = s; }

            static COMException Fail(int hr) => new COMException("stream", hr);

            public void Read(byte[] pv, int cb, IntPtr pcbRead)
            {
                try
                {
                    int n;
                    // IStream::Read must return all cb bytes unless the stream ended: a short read means "end" to Media Foundation
                    lock (sync)
                    {
                        n = 0;
                        while (n < cb)
                        {
                            int r = s.Read(pv, n, cb - n);
                            if (r <= 0) break;
                            n += r;
                        }
                    }
                    if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, n);
                }
                catch (Exception e) { LastError = e; throw Fail(unchecked((int)0x80004005)); }
            }

            public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
            {
                try
                {
                    long p;
                    lock (sync) p = s.Seek(dlibMove, (SeekOrigin)dwOrigin);
                    if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, p);
                }
                catch (Exception e) { LastError = e; throw Fail(unchecked((int)0x80004005)); }
            }

            public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG pstatstg, int grfStatFlag)
            {
                pstatstg = new System.Runtime.InteropServices.ComTypes.STATSTG { type = 2, cbSize = s.Length, grfMode = 0 };
            }

            public void Write(byte[] pv, int cb, IntPtr pcbWritten) { throw Fail(unchecked((int)0x80030005)); }   // STG_E_ACCESSDENIED
            public void SetSize(long libNewSize) { throw Fail(unchecked((int)0x80030005)); }
            public void CopyTo(IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten) { throw Fail(unchecked((int)0x80004001)); }
            public void Commit(int grfCommitFlags) { }
            public void Revert() { throw Fail(unchecked((int)0x80004001)); }
            public void LockRegion(long libOffset, long cb, int dwLockType) { throw Fail(unchecked((int)0x80030001)); }
            public void UnlockRegion(long libOffset, long cb, int dwLockType) { throw Fail(unchecked((int)0x80030001)); }
            public void Clone(out IStream ppstm) { ppstm = null; throw Fail(unchecked((int)0x80004001)); }
        }

        // ---- interop -----------------------------------------------------------------------------------

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public long value;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MftRegisterTypeInfo
        {
            public Guid MajorType;
            public Guid Subtype;
        }

        [ComImport, Guid("ad4c1b00-4bf7-422f-9175-756693d9130d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFByteStream { }

        [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] int GetUINT32(ref Guid key, out int value);
            [PreserveSig] int GetUINT64(ref Guid key, out long value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out int length);
            [PreserveSig] int GetString(ref Guid key, IntPtr buf, int size, out int length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr str, out int length);
            [PreserveSig] int GetBlobSize(ref Guid key, out int size);
            [PreserveSig] int GetBlob(ref Guid key, IntPtr buf, int size, out int sizeWritten);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buf, out int size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, int value);
            [PreserveSig] int SetUINT64(ref Guid key, long value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, IntPtr buf, int size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetItemByIndex(int index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes dest);
        }

        [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaType : IMFAttributes
        {
            [PreserveSig] new int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] new int GetItemType(ref Guid key, out int type);
            [PreserveSig] new int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] new int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] new int GetUINT32(ref Guid key, out int value);
            [PreserveSig] new int GetUINT64(ref Guid key, out long value);
            [PreserveSig] new int GetDouble(ref Guid key, out double value);
            [PreserveSig] new int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] new int GetStringLength(ref Guid key, out int length);
            [PreserveSig] new int GetString(ref Guid key, IntPtr buf, int size, out int length);
            [PreserveSig] new int GetAllocatedString(ref Guid key, out IntPtr str, out int length);
            [PreserveSig] new int GetBlobSize(ref Guid key, out int size);
            [PreserveSig] new int GetBlob(ref Guid key, IntPtr buf, int size, out int sizeWritten);
            [PreserveSig] new int GetAllocatedBlob(ref Guid key, out IntPtr buf, out int size);
            [PreserveSig] new int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] new int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] new int DeleteItem(ref Guid key);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32(ref Guid key, int value);
            [PreserveSig] new int SetUINT64(ref Guid key, long value);
            [PreserveSig] new int SetDouble(ref Guid key, double value);
            [PreserveSig] new int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] new int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] new int SetBlob(ref Guid key, IntPtr buf, int size);
            [PreserveSig] new int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out int count);
            [PreserveSig] new int GetItemByIndex(int index, out Guid key, IntPtr value);
            [PreserveSig] new int CopyAllItems(IMFAttributes dest);
            [PreserveSig] int GetMajorType(out Guid type);
            [PreserveSig] int IsCompressedFormat(out int compressed);
            [PreserveSig] int IsEqual(IMFMediaType other, out int flags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr representation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr representation);
        }

        [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSample : IMFAttributes
        {
            [PreserveSig] new int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] new int GetItemType(ref Guid key, out int type);
            [PreserveSig] new int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] new int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] new int GetUINT32(ref Guid key, out int value);
            [PreserveSig] new int GetUINT64(ref Guid key, out long value);
            [PreserveSig] new int GetDouble(ref Guid key, out double value);
            [PreserveSig] new int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] new int GetStringLength(ref Guid key, out int length);
            [PreserveSig] new int GetString(ref Guid key, IntPtr buf, int size, out int length);
            [PreserveSig] new int GetAllocatedString(ref Guid key, out IntPtr str, out int length);
            [PreserveSig] new int GetBlobSize(ref Guid key, out int size);
            [PreserveSig] new int GetBlob(ref Guid key, IntPtr buf, int size, out int sizeWritten);
            [PreserveSig] new int GetAllocatedBlob(ref Guid key, out IntPtr buf, out int size);
            [PreserveSig] new int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] new int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] new int DeleteItem(ref Guid key);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32(ref Guid key, int value);
            [PreserveSig] new int SetUINT64(ref Guid key, long value);
            [PreserveSig] new int SetDouble(ref Guid key, double value);
            [PreserveSig] new int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] new int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] new int SetBlob(ref Guid key, IntPtr buf, int size);
            [PreserveSig] new int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object unknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out int count);
            [PreserveSig] new int GetItemByIndex(int index, out Guid key, IntPtr value);
            [PreserveSig] new int CopyAllItems(IMFAttributes dest);
            [PreserveSig] int GetSampleFlags(out int flags);
            [PreserveSig] int SetSampleFlags(int flags);
            [PreserveSig] int GetSampleTime(out long time);
            [PreserveSig] int SetSampleTime(long time);
            [PreserveSig] int GetSampleDuration(out long duration);
            [PreserveSig] int SetSampleDuration(long duration);
            [PreserveSig] int GetBufferCount(out int count);
            [PreserveSig] int GetBufferByIndex(int index, out IMFMediaBuffer buffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
            [PreserveSig] int RemoveBufferByIndex(int index);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out int length);
            [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
        }

        [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out int length);
            [PreserveSig] int SetCurrentLength(int length);
            [PreserveSig] int GetMaxLength(out int length);
        }

        [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(uint stream, out int selected);
            [PreserveSig] int SetStreamSelection(uint stream, int selected);
            [PreserveSig] int GetNativeMediaType(uint stream, uint index, out IMFMediaType type);
            [PreserveSig] int GetCurrentMediaType(uint stream, out IMFMediaType type);
            [PreserveSig] int SetCurrentMediaType(uint stream, IntPtr reserved, IMFMediaType type);
            [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, ref PropVariant position);
            [PreserveSig] int ReadSample(uint stream, uint controlFlags, out uint actualStream, out uint streamFlags, out long timestamp, out IMFSample sample);
            [PreserveSig] int Flush(uint stream);
            [PreserveSig] int GetServiceForStream(uint stream, ref Guid service, ref Guid riid, out IntPtr obj);
            [PreserveSig] int GetPresentationAttribute(uint stream, ref Guid attribute, ref PropVariant value);
        }

        static class Mf
        {
            public const int Version = 0x00020070;

            [DllImport("mfplat.dll")] public static extern int MFStartup(int version, int flags);
            [DllImport("mfplat.dll")] public static extern int MFCreateMediaType(out IMFMediaType type);
            [DllImport("mfplat.dll")] public static extern int MFCreateMFByteStreamOnStream(IStream stream, out IMFByteStream byteStream);
            [DllImport("mfreadwrite.dll")] public static extern int MFCreateSourceReaderFromByteStream(IMFByteStream byteStream, IMFAttributes attributes, out IMFSourceReader reader);
            [DllImport("mfplat.dll")] static extern int MFTEnumEx(Guid category, uint flags, ref MftRegisterTypeInfo input, IntPtr output, out IntPtr activates, out uint count);

            public static Guid MediaTypeAudio = new Guid("73647561-0000-0010-8000-00AA00389B71");
            public static Guid AudioFormatFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");
            public static Guid MtMajorType = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
            public static Guid MtSubtype = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
            public static Guid MtChannels = new Guid("37e48bf5-645e-4c5b-89de-ada9e29b696a");
            public static Guid MtSamplesPerSecond = new Guid("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
            public static Guid MtAvgBytesPerSecond = new Guid("1aab75c8-cfef-451c-ab95-ac034b8e1731");
            public static Guid MtBlockAlignment = new Guid("322de230-9eeb-43bd-ab7a-ff412251541d");
            public static Guid MtBitsPerSample = new Guid("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
            public static Guid MtAllSamplesIndependent = new Guid("c9173739-5e56-461c-b713-46fb995cb95f");
            public static Guid PdDuration = new Guid("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
            public static Guid ByteStreamOriginName = new Guid("fc358288-3cb6-460c-a424-b6681260375a");
            public static Guid ByteStreamContentType = new Guid("fc358289-3cb6-460c-a424-b6681260375a");
            static Guid audioDecoderCategory = new Guid("9ea73fb4-ef7a-4559-8d5d-719d8f0426c7");

            /// <summary>MFAudioFormat_* are WAVE_FORMAT tags in the Data1 of a base GUID.</summary>
            public static Guid AudioFormat(int waveTag) => new Guid(waveTag, 0, 0x0010, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71);

            public static bool HasDecoder(Guid subtype)
            {
                var info = new MftRegisterTypeInfo { MajorType = MediaTypeAudio, Subtype = subtype };
                if (MFTEnumEx(audioDecoderCategory, 0x3, ref info, IntPtr.Zero, out IntPtr list, out uint count) < 0) return false;
                try { return count > 0; }
                finally
                {
                    if (list != IntPtr.Zero)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr p = Marshal.ReadIntPtr(list, i * IntPtr.Size);
                            if (p != IntPtr.Zero) Marshal.Release(p);
                        }
                        Marshal.FreeCoTaskMem(list);
                    }
                }
            }
        }
    }
}
