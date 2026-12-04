using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>
    /// A readable, seekable view of an HTTP/HTTPS resource: redirects are followed (at most five, http/https
    /// only), seeking uses Range requests when the server supports them. <see cref="Dispose"/> may be called
    /// from another thread and aborts a blocked connect, handshake or read at once.
    /// <para>
    /// Network policy (see <see cref="MediaNetPolicy"/>): on every hop, redirects included, the host name is
    /// resolved here, loopback / link-local / unspecified / multicast / broadcast addresses and the addresses of
    /// this PC are refused, and the connection goes to exactly the checked address (no second name lookup between
    /// check and connect, so DNS rebinding does not help). For https the certificate is checked against the host
    /// name of the URL. A connection that delivers no byte for 20 s fails. The request is plain HTTP/1.1 with
    /// <c>Connection: close</c> over a socket owned by this class, which is what makes both the pinning and the
    /// instant abort possible.
    /// </para>
    /// </summary>
    public sealed class HttpMediaStream : Stream
    {
        const int MaxRedirects = 5;
        const int MaxHeaderBytes = 32 * 1024;
        const int MaxTrailerLines = 32;
        enum Mode { None, Length, Chunked, ToEof }

        readonly Uri url;
        readonly int timeoutMs;
        readonly MediaNetPolicy policy;
        readonly object sync = new object();
        readonly ManualResetEvent aborted = new ManualResetEvent(false);
        CancellationTokenRegistration registration;
        Socket socket;
        Stream net;
        readonly byte[] rbuf = new byte[8192];
        int rpos, rlen;
        long headerDeadline;   // Stopwatch ticks while the headers are read, else 0
        Mode mode;
        long left;             // Length: bytes left; Chunked: bytes left in the current chunk
        bool chunksDone;
        long position;
        long total = -1;
        bool ranges;
        string contentType = "";
        volatile bool disposed;

        HttpMediaStream(Uri url, int timeoutMs, MediaNetPolicy policy)
        {
            this.url = url;
            this.timeoutMs = timeoutMs;
            this.policy = policy ?? MediaNetPolicy.Strict;
        }

        /// <summary>Requests <paramref name="url"/> from byte <paramref name="offset"/>. Throws <see cref="IOException"/> on HTTP errors and refused addresses.</summary>
        public static HttpMediaStream Open(Uri url, long offset = 0, int timeoutMs = 10000)
            => Open(url, offset, timeoutMs, MediaOpenContext.Policy, MediaOpenContext.Token);

        internal static HttpMediaStream Open(Uri url, long offset, int timeoutMs, MediaNetPolicy policy, CancellationToken token)
        {
            if (url == null) throw new ArgumentNullException(nameof(url));
            var s = new HttpMediaStream(url, timeoutMs, policy);
            try
            {
                if (token.CanBeCanceled) s.registration = token.Register(s.Abort);
                s.OpenAt(offset);
            }
            catch (Exception) { s.Dispose(); throw; }
            return s;
        }

        /// <summary>Content-Type of the response (empty when absent).</summary>
        public string ContentType => contentType;

        static long Ticks(int ms) => Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;

        void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(HttpMediaStream));
        }

        // ---- connecting --------------------------------------------------------------------------------

        /// <summary>Waits for an async operation, but wakes at once when the stream is disposed or the deadline passes.</summary>
        void WaitFor(WaitHandle h, long deadline)
        {
            while (true)
            {
                ThrowIfDisposed();
                long leftMs = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (leftMs <= 0) throw new IOException("Таймаут соединения");
                int i;
                try { i = WaitHandle.WaitAny(new[] { h, aborted }, (int)Math.Min(leftMs, int.MaxValue)); }
                catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(HttpMediaStream)); }
                if (i == 0) return;
                if (i == 1) throw new ObjectDisposedException(nameof(HttpMediaStream));
            }
        }

        IPAddress[] Resolve(Uri u, long deadline)
        {
            if (u.HostNameType == UriHostNameType.IPv4 || u.HostNameType == UriHostNameType.IPv6)
            {
                if (IPAddress.TryParse(u.Host.Trim('[', ']'), out var lit)) return new[] { lit };
                throw new IOException("Неверный адрес в URL");
            }
            string host = u.IdnHost;
            if (IPAddress.TryParse(host, out var ip)) return new[] { ip };
            if (policy.Resolver != null)
            {
                var fake = policy.Resolver(host);   // tests: null means "ask DNS"
                if (fake != null) return fake;
            }
            var ar = Dns.BeginGetHostAddresses(host, null, null);
            WaitFor(ar.AsyncWaitHandle, deadline);
            return Dns.EndGetHostAddresses(ar);
        }

        /// <summary>Resolves, filters by the policy and connects to a checked address; the socket is published for Dispose.</summary>
        Socket Connect(Uri u, long deadline)
        {
            var all = Resolve(u, deadline);
            var ok = new List<IPAddress>();
            foreach (var a in all) if (!NetGuard.IsForbidden(a, policy.AllowLoopback, policy.AllowOwn) && ok.Count < 4) ok.Add(a);
            if (ok.Count == 0) throw new IOException("Адрес источника запрещён: " + u.Host);
            Exception last = null;
            foreach (var a in ok)
            {
                var s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                lock (sync)
                {
                    if (disposed) { s.Close(); throw new ObjectDisposedException(nameof(HttpMediaStream)); }
                    socket = s;
                }
                try
                {
                    var ar = s.BeginConnect(new IPEndPoint(a, u.Port), null, null);
                    WaitFor(ar.AsyncWaitHandle, deadline);
                    s.EndConnect(ar);
                    return s;
                }
                catch (Exception e)
                {
                    lock (sync) if (socket == s) socket = null;
                    try { s.Close(); } catch (Exception) { }
                    if (disposed) throw new ObjectDisposedException(nameof(HttpMediaStream));
                    last = e;
                }
            }
            throw new IOException("Не удалось подключиться к " + u.Host + ": " + (last?.Message ?? ""), last);
        }

        // ---- one request -------------------------------------------------------------------------------

        int RawFill()
        {
            if (headerDeadline != 0 && Stopwatch.GetTimestamp() > headerDeadline) throw new IOException("Таймаут ответа");
            int n = net.Read(rbuf, 0, rbuf.Length);
            if (n <= 0) return 0;
            rpos = 0;
            rlen = n;
            return n;
        }

        int RawRead(byte[] b, int o, int c)
        {
            if (rpos < rlen)
            {
                int n = Math.Min(c, rlen - rpos);
                Buffer.BlockCopy(rbuf, rpos, b, o, n);
                rpos += n;
                return n;
            }
            if (headerDeadline != 0 && Stopwatch.GetTimestamp() > headerDeadline) throw new IOException("Таймаут ответа");
            return net.Read(b, o, c);
        }

        string RawLine(int max)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (rpos >= rlen && RawFill() == 0) throw new IOException("Соединение закрыто");
                int c = rbuf[rpos++];
                if (c == '\n') return sb.ToString();
                if (c == '\r') continue;
                if (sb.Length >= max) throw new IOException("Слишком длинная строка ответа");
                sb.Append((char)c);
            }
        }

        sealed class Head
        {
            public int Code;
            public readonly Dictionary<string, string> H = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Get(string n) => H.TryGetValue(n, out var v) ? v : null;
        }

        Head Request(Uri u, long offset)
        {
            long deadline = Ticks(timeoutMs);
            var s = Connect(u, deadline);
            s.ReceiveTimeout = timeoutMs;
            s.SendTimeout = timeoutMs;
            Stream st = new NetworkStream(s, false);
            lock (sync)
            {
                if (disposed) { try { s.Close(); } catch (Exception) { } throw new ObjectDisposedException(nameof(HttpMediaStream)); }
                net = st;
            }
            if (u.Scheme == Uri.UriSchemeHttps)
            {
                var ssl = new SslStream(st, false);
                lock (sync) net = ssl;
                ssl.AuthenticateAsClient(u.IdnHost);   // the certificate must match the name in the URL
                st = ssl;
            }
            string host = u.IdnHost;
            if (host.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal)) host = "[" + host + "]";
            if (!u.IsDefaultPort) host += ":" + u.Port.ToString(CultureInfo.InvariantCulture);
            string path = u.PathAndQuery;
            if (path.Length == 0) path = "/";
            var req = new StringBuilder();
            req.Append("GET ").Append(path).Append(" HTTP/1.1\r\nHost: ").Append(host).Append("\r\n");
            req.Append("User-Agent: WireSnd/1.0 UPnP/1.0 DLNADOC/1.50\r\nAccept: */*\r\nAccept-Encoding: identity\r\n");
            // what DLNA media servers (Windows Media Player sharing, MiniDLNA, Serviio) expect from a renderer that downloads a stream
            req.Append("transferMode.dlna.org: Streaming\r\ngetcontentFeatures.dlna.org: 1\r\nConnection: close\r\n");
            if (offset > 0) req.Append("Range: bytes=").Append(offset.ToString(CultureInfo.InvariantCulture)).Append("-\r\n");
            req.Append("\r\n");
            var bytes = Encoding.ASCII.GetBytes(req.ToString());
            st.Write(bytes, 0, bytes.Length);
            st.Flush();

            rpos = rlen = 0;
            headerDeadline = deadline;
            try
            {
                for (int interim = 0; interim < 5; interim++)
                {
                    var head = new Head();
                    string line = RawLine(8192);
                    var parts = line.Split(' ');
                    if (parts.Length < 2 || !parts[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out head.Code))
                        throw new IOException("Неверный ответ сервера");
                    int bytesSeen = 0, lines = 0;
                    while (true)
                    {
                        string h = RawLine(8192);
                        if (h.Length == 0) break;
                        bytesSeen += h.Length;
                        if (bytesSeen > MaxHeaderBytes || ++lines > 100) throw new IOException("Заголовки ответа слишком велики");
                        int c = h.IndexOf(':');
                        if (c <= 0) continue;
                        string name = h.Substring(0, c).Trim();
                        if (!head.H.ContainsKey(name)) head.H[name] = h.Substring(c + 1).Trim();
                    }
                    if (head.Code >= 100 && head.Code < 200) continue;   // 100 Continue and the like
                    return head;
                }
                throw new IOException("Слишком много промежуточных ответов");
            }
            finally { headerDeadline = 0; }
        }

        void OpenAt(long offset)
        {
            CloseBody();
            Uri u = url;
            for (int hop = 0; ; hop++)
            {
                ThrowIfDisposed();
                if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)
                    throw new NotSupportedException("Схема URL не поддерживается: " + u.Scheme);
                Head head;
                try { head = Request(u, offset); }
                catch (Exception) when (disposed) { throw new ObjectDisposedException(nameof(HttpMediaStream)); }
                catch (ObjectDisposedException) { throw; }
                catch (NotSupportedException) { throw; }
                catch (IOException) { CloseBody(); throw; }
                catch (Exception ex) { CloseBody(); throw new IOException(ex.Message, ex); }
                if (disposed) { CloseBody(); throw new ObjectDisposedException(nameof(HttpMediaStream)); }

                int code = head.Code;
                if (code >= 300 && code < 400 && code != 304)
                {
                    string loc = head.Get("Location");
                    CloseBody();
                    if (string.IsNullOrEmpty(loc) || hop >= MaxRedirects) throw new IOException("Слишком много перенаправлений");
                    if (!Uri.TryCreate(u, loc, out var next)) throw new IOException("Неверное перенаправление");
                    u = next;   // the next hop is checked and resolved from scratch
                    continue;
                }
                if (code == 416)
                {
                    total = ParseRangeTotal(head.Get("Content-Range"));
                    CloseBody();
                    position = offset;
                    mode = Mode.None;
                    ranges = true;
                    return;
                }
                if (code != 200 && code != 206)
                {
                    CloseBody();
                    throw new IOException("HTTP " + code);
                }
                contentType = head.Get("Content-Type") ?? "";
                string te = head.Get("Transfer-Encoding");
                long cl = -1;
                if (head.Get("Content-Length") != null && (!long.TryParse(head.Get("Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out cl))) cl = -1;
                bool chunked = te != null && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                if (chunked) { mode = Mode.Chunked; left = 0; chunksDone = false; cl = -1; }
                else if (cl >= 0) { mode = Mode.Length; left = cl; }
                else mode = Mode.ToEof;
                try { socket.ReceiveTimeout = policy.NoDataTimeoutMs; } catch (Exception) { }
                if (code == 206 && offset > 0)
                {
                    position = offset;
                    total = ParseRangeTotal(head.Get("Content-Range"));
                    ranges = true;
                }
                else
                {
                    position = 0;
                    total = cl >= 0 ? cl : -1;
                    string ar = head.Get("Accept-Ranges");
                    ranges = ar != null && ar.IndexOf("bytes", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (offset > 0) Discard(offset);
                }
                return;
            }
        }

        static long ParseRangeTotal(string contentRange)
        {
            if (string.IsNullOrEmpty(contentRange)) return -1;
            int slash = contentRange.LastIndexOf('/');
            if (slash < 0) return -1;
            return long.TryParse(contentRange.Substring(slash + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t >= 0 ? t : -1;
        }

        void CloseBody()
        {
            Socket s;
            Stream n;
            lock (sync) { s = socket; n = net; socket = null; net = null; }
            // the socket first: closing it wakes a thread blocked in Receive, and a TLS stream must not try to write on it
            if (s != null)
            {
                try { s.Shutdown(SocketShutdown.Both); } catch (Exception) { }
                try { s.Close(); } catch (Exception) { }
            }
            try { n?.Dispose(); } catch (Exception) { }
            mode = Mode.None;
            rpos = rlen = 0;
        }

        /// <summary>Called from another thread: makes every blocking call of this stream fail now.</summary>
        void Abort()
        {
            disposed = true;
            try { aborted.Set(); } catch (ObjectDisposedException) { }
            CloseBody();
        }

        void Discard(long count)
        {
            var tmp = new byte[8192];
            while (count > 0)
            {
                int n = Read(tmp, 0, (int)Math.Min(tmp.Length, count));
                if (n <= 0) break;
                count -= n;
            }
        }

        // ---- body --------------------------------------------------------------------------------------

        int ReadBody(byte[] buffer, int offset, int count)
        {
            switch (mode)
            {
                case Mode.None: return 0;
                case Mode.ToEof:
                    {
                        int n = RawRead(buffer, offset, count);
                        if (n <= 0) { mode = Mode.None; return 0; }
                        return n;
                    }
                case Mode.Length:
                    {
                        if (left <= 0) return 0;
                        int n = RawRead(buffer, offset, (int)Math.Min(count, left));
                        if (n <= 0) throw new IOException("Соединение закрыто до конца данных");
                        left -= n;
                        return n;
                    }
                default:
                    {
                        if (chunksDone) return 0;
                        if (left == 0)
                        {
                            string sizeLine = RawLine(256);
                            int semi = sizeLine.IndexOf(';');
                            if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                            if (!long.TryParse(sizeLine.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                                throw new IOException("Плохой размер блока");
                            if (size == 0)
                            {
                                for (int i = 0; i <= MaxTrailerLines; i++)
                                {
                                    if (RawLine(8192).Length == 0) { chunksDone = true; return 0; }
                                }
                                throw new IOException("Слишком много трейлеров");
                            }
                            left = size;
                        }
                        int n = RawRead(buffer, offset, (int)Math.Min(count, left));
                        if (n <= 0) throw new IOException("Соединение закрыто до конца данных");
                        left -= n;
                        if (left == 0 && RawLine(16).Length != 0) throw new IOException("Плохой разделитель блоков");
                        return n;
                    }
            }
        }

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count)
        {
            ThrowIfDisposed();
            if (count == 0) return 0;
            int n;
            try { n = ReadBody(buffer, offset, count); }
            catch (Exception) when (disposed) { throw new ObjectDisposedException(nameof(HttpMediaStream)); }
            position += n;
            return n;
        }

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin)
        {
            long target;
            switch (origin)
            {
                case SeekOrigin.Begin: target = offset; break;
                case SeekOrigin.Current: target = position + offset; break;
                default:
                    if (total < 0) throw new NotSupportedException();
                    target = total + offset;
                    break;
            }
            if (target < 0) throw new IOException("Отрицательная позиция");
            if (total >= 0 && target > total) target = total;
            if (target == position) return position;
            if (target > position && target - position <= 262144) Discard(target - position);
            else if (ranges) OpenAt(target);
            else if (target > position) Discard(target - position);
            else { OpenAt(0); Discard(target); }
            return position;
        }

        /// <inheritdoc/>
        public override bool CanRead => true;
        /// <inheritdoc/>
        public override bool CanSeek => true;
        /// <inheritdoc/>
        public override bool CanWrite => false;
        /// <summary>Total length; throws <see cref="NotSupportedException"/> when the server did not tell.</summary>
        public override long Length { get { if (total < 0) throw new NotSupportedException(); return total; } }
        /// <summary>Total length or −1.</summary>
        public long KnownLength => total;
        /// <inheritdoc/>
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        /// <inheritdoc/>
        public override void Flush() { }
        /// <inheritdoc/>
        public override void SetLength(long value) => throw new NotSupportedException();
        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            disposed = true;
            try { aborted.Set(); } catch (ObjectDisposedException) { }
            try { registration.Dispose(); } catch (Exception) { }
            CloseBody();
            base.Dispose(disposing);
        }
    }
}
