using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WireSnd.Platform.Windows
{
    /// <summary>The managed stream as an IStream for MFCreateMFByteStreamOnStream.</summary>
    [ClassInterface(ClassInterfaceType.None)]
    internal sealed class ComStream : IStream
    {
        readonly Stream s;
        readonly object sync = new object();
        public Exception LastError;

        public ComStream(Stream s) { this.s = s; }

        // The COM callable wrapper publishes the exception's HRESULT to Media Foundation.
        static IOException Fail(int hr) => new IOException("stream", hr);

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
}
