using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace WireSnd.Inputs.Dlna
{
    internal sealed class HttpRequest
    {
        public string Method = "", Path = "", Query = "", Version = "HTTP/1.1";
        public readonly Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public IPEndPoint Remote;
        /// <summary>One slot per TCP connection, owned by the handler.</summary>
        public ConnectionState Conn;
        public object Tag;
        public string Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
    }

    internal sealed class ConnectionState
    {
        public object Tag;
    }

    internal sealed class HttpResponse
    {
        public int Status = 200;
        public string Reason = "OK";
        public readonly List<KeyValuePair<string, string>> Headers = new List<KeyValuePair<string, string>>();
        public byte[] Body = new byte[0];
        public bool Close;
        /// <summary>Runs after the response was written to the socket.</summary>
        public Action AfterSent;

        public HttpResponse Add(string name, string value) { Headers.Add(new KeyValuePair<string, string>(name, value)); return this; }

        public static HttpResponse Make(int status, string reason, string contentType = null, string body = null)
        {
            var r = new HttpResponse { Status = status, Reason = reason };
            if (body != null) r.Body = Encoding.UTF8.GetBytes(body);
            if (contentType != null) r.Add("Content-Type", contentType);
            return r;
        }
    }

    /// <summary>
    /// A small HTTP/1.1 server on a TcpListener: keep-alive, Content-Length and chunked request bodies, size
    /// limits and deadlines. One thread per connection, at most <see cref="MaxConnections"/>.
    /// </summary>
    internal sealed class MiniHttpServer : IDisposable
    {
        public const int MaxConnections = 48;
        public const int MaxBody = 256 * 1024;
        const int MaxHeaderBytes = 32 * 1024;
        const int MaxTrailerLines = 16, MaxTrailerBytes = 4096;
        const int IdleMs = 30000, HeaderMs = 10000, BodyMs = 20000;

        readonly object sync = new object();
        readonly HashSet<Socket> conns = new HashSet<Socket>();
        readonly List<Thread> threads = new List<Thread>();
        TcpListener listener;
        Thread acceptThread;
        volatile bool stopped;
        readonly string serverHeader;

        /// <summary>Called as soon as the headers are read (before any body): returns a response to refuse, or null.</summary>
        public Func<HttpRequest, HttpResponse> Preflight;
        /// <summary>Handles the complete request.</summary>
        public Func<HttpRequest, HttpResponse> Handler;
        public Action<string> Log;
        /// <summary>Tests only: runs right after a connection was accepted, before it is registered.</summary>
        public Action AfterAccept;

        /// <summary>Connections that are open now.</summary>
        public int ConnectionCount { get { lock (sync) return conns.Count; } }

        public int Port { get; private set; }

        public MiniHttpServer(string serverHeader) { this.serverHeader = serverHeader; }

        public void Start(IPAddress bind, int firstPort)
        {
            Exception last = null;
            for (int port = firstPort; port < firstPort + 100 && port <= 65535; port++)
            {
                var l = new TcpListener(bind, port);
                try
                {
                    l.ExclusiveAddressUse = true;
                    l.Start(32);
                }
                catch (SocketException e)
                {
                    last = e;
                    try { l.Stop(); } catch (Exception) { }
                    continue;
                }
                listener = l;
                Port = port;
                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "DLNA http accept" };
                acceptThread.Start();
                return;
            }
            throw new IOException("Нет свободного порта HTTP начиная с " + firstPort, last);
        }

        void AcceptLoop()
        {
            while (!stopped)
            {
                Socket s;
                try { s = listener.AcceptSocket(); }
                catch (Exception) { if (stopped) return; Thread.Sleep(50); continue; }
                try { AfterAccept?.Invoke(); } catch (Exception) { }
                var t = new Thread(() => Serve(s)) { IsBackground = true, Name = "DLNA http conn" };
                // the connection is registered under the very lock Dispose uses to set "stopped" and to take the
                // list: it is either in the list Dispose closes, or it is closed here
                bool take;
                lock (sync)
                {
                    take = !stopped && conns.Count < MaxConnections;
                    if (take)
                    {
                        conns.Add(s);
                        threads.RemoveAll(x => !x.IsAlive && x.ThreadState != System.Threading.ThreadState.Unstarted);
                        threads.Add(t);
                    }
                }
                if (!take) { Close(s); continue; }
                try { t.Start(); }
                catch (Exception) { lock (sync) conns.Remove(s); Close(s); }
            }
        }

        static void Close(Socket s)
        {
            try { s.Shutdown(SocketShutdown.Both); } catch (Exception) { }
            try { s.Close(); } catch (Exception) { }
        }

        sealed class HttpProtocolException : Exception
        {
            public readonly int Status;
            public HttpProtocolException(int status, string msg) : base(msg) { Status = status; }
        }

        /// <summary>Buffered reader over the socket with an absolute deadline.</summary>
        sealed class Reader
        {
            readonly Socket socket;
            readonly byte[] buf = new byte[8192];
            int pos, len;
            long deadline;

            public Reader(Socket s) { socket = s; }

            public void SetDeadline(int ms) { deadline = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000; }

            int Fill()
            {
                long left = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (left <= 0) throw new TimeoutException();
                socket.ReceiveTimeout = (int)Math.Min(left, int.MaxValue);
                int n;
                try { n = socket.Receive(buf, 0, buf.Length, SocketFlags.None); }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.TimedOut) { throw new TimeoutException(); }
                if (n <= 0) throw new EndOfStreamException();
                pos = 0;
                len = n;
                return n;
            }

            public int ReadByte()
            {
                if (pos >= len) Fill();
                return buf[pos++];
            }

            public string ReadLine(int max)
            {
                var sb = new StringBuilder();
                while (true)
                {
                    int b = ReadByte();
                    if (b == '\n') break;
                    if (b == '\r') continue;
                    if (sb.Length >= max) throw new HttpProtocolException(431, "строка слишком длинная");
                    sb.Append((char)b);
                }
                return sb.ToString();
            }

            public void ReadExact(byte[] dst, int offset, int count)
            {
                while (count > 0)
                {
                    if (pos >= len) Fill();
                    int n = Math.Min(count, len - pos);
                    Buffer.BlockCopy(buf, pos, dst, offset, n);
                    pos += n;
                    offset += n;
                    count -= n;
                }
            }
        }

        void Serve(Socket s)
        {
            try
            {
                s.NoDelay = true;
                s.SendTimeout = 10000;
                var remote = s.RemoteEndPoint as IPEndPoint;
                var state = new ConnectionState();
                var rd = new Reader(s);
                while (!stopped)
                {
                    HttpRequest req;
                    try
                    {
                        rd.SetDeadline(IdleMs);
                        string line = rd.ReadLine(8192);
                        while (line.Length == 0) line = rd.ReadLine(8192);   // tolerate stray CRLF between requests
                        rd.SetDeadline(HeaderMs);
                        req = ParseHead(rd, line);
                        req.Remote = remote;
                        req.Conn = state;
                    }
                    catch (HttpProtocolException e)
                    {
                        Send(s, HttpResponse.Make(e.Status, "Bad Request", "text/plain", e.Message), false, true);
                        return;
                    }

                    HttpResponse resp;
                    bool close = string.Equals(req.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase)
                                 || (req.Version == "HTTP/1.0" && !string.Equals(req.Header("Connection"), "keep-alive", StringComparison.OrdinalIgnoreCase));
                    try
                    {
                        resp = Preflight?.Invoke(req);
                        if (resp == null)
                        {
                            rd.SetDeadline(BodyMs);
                            ReadBody(s, rd, req);
                            resp = Handler(req);
                        }
                        else resp.Close = true;   // refused: the body (if any) is never read
                    }
                    catch (HttpProtocolException e)
                    {
                        resp = HttpResponse.Make(e.Status, e.Status == 413 ? "Payload Too Large" : "Bad Request", "text/plain", e.Message);
                        resp.Close = true;
                    }
                    catch (TimeoutException) { return; }
                    catch (EndOfStreamException) { return; }
                    catch (Exception e)
                    {
                        if (stopped) return;
                        Log?.Invoke("Ошибка обработки HTTP: " + e.Message);
                        resp = HttpResponse.Make(500, "Internal Server Error", "text/plain", "error");
                        resp.Close = true;
                    }

                    if (close) resp.Close = true;
                    Send(s, resp, req.Method == "HEAD", resp.Close);
                    try { resp.AfterSent?.Invoke(); } catch (Exception) { }
                    if (resp.Close) return;
                }
            }
            catch (Exception) { }
            finally
            {
                lock (sync) conns.Remove(s);
                Close(s);
            }
        }

        static HttpRequest ParseHead(Reader rd, string requestLine)
        {
            var parts = requestLine.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/", StringComparison.Ordinal))
                throw new HttpProtocolException(400, "плохая строка запроса");
            var req = new HttpRequest { Method = parts[0].ToUpperInvariant(), Version = parts[2] };
            string target = parts[1];
            int q = target.IndexOf('?');
            req.Path = q >= 0 ? target.Substring(0, q) : target;
            req.Query = q >= 0 ? target.Substring(q + 1) : "";
            if (req.Path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(req.Path, UriKind.Absolute, out var abs))
                req.Path = abs.AbsolutePath;
            int total = 0, count = 0;
            while (true)
            {
                string h = rd.ReadLine(8192);
                if (h.Length == 0) break;
                total += h.Length;
                if (total > MaxHeaderBytes || ++count > 100) throw new HttpProtocolException(431, "заголовки слишком велики");
                int c = h.IndexOf(':');
                if (c <= 0) throw new HttpProtocolException(400, "плохой заголовок");
                string name = h.Substring(0, c).Trim();
                if (!req.Headers.ContainsKey(name)) req.Headers[name] = h.Substring(c + 1).Trim();
            }
            return req;
        }

        static void ReadBody(Socket s, Reader rd, HttpRequest req)
        {
            string te = req.Header("Transfer-Encoding");
            string cl = req.Header("Content-Length");
            bool needsContinue = string.Equals(req.Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase);
            if (te != null && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (needsContinue) s.Send(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
                var ms = new MemoryStream();
                while (true)
                {
                    string sizeLine = rd.ReadLine(256);
                    int semi = sizeLine.IndexOf(';');
                    if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                    if (!long.TryParse(sizeLine.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                        throw new HttpProtocolException(400, "плохой размер блока");
                    if (size == 0) break;
                    if (ms.Length + size > MaxBody) throw new HttpProtocolException(413, "тело слишком велико");
                    var chunk = new byte[size];
                    rd.ReadExact(chunk, 0, (int)size);
                    ms.Write(chunk, 0, chunk.Length);
                    rd.ReadLine(16);   // CRLF after the data
                }
                int trailerLines = 0, trailerBytes = 0;
                while (true)   // trailers: few and small, or the request is refused
                {
                    string tl = rd.ReadLine(1024);
                    if (tl.Length == 0) break;
                    trailerBytes += tl.Length;
                    if (++trailerLines > MaxTrailerLines || trailerBytes > MaxTrailerBytes) throw new HttpProtocolException(431, "слишком много трейлеров");
                }
                req.Body = ms.ToArray();
                return;
            }
            if (cl == null) return;
            if (!long.TryParse(cl, NumberStyles.None, CultureInfo.InvariantCulture, out long n)) throw new HttpProtocolException(400, "плохой Content-Length");
            if (n > MaxBody) throw new HttpProtocolException(413, "тело слишком велико");
            if (n == 0) return;
            if (needsContinue) s.Send(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
            req.Body = new byte[n];
            rd.ReadExact(req.Body, 0, (int)n);
        }

        void Send(Socket s, HttpResponse r, bool headOnly, bool close)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append(r.Status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(r.Reason).Append("\r\n");
                sb.Append("SERVER: ").Append(serverHeader).Append("\r\n");
                sb.Append("DATE: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
                foreach (var h in r.Headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
                sb.Append("Content-Length: ").Append(r.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("Connection: ").Append(close ? "close" : "keep-alive").Append("\r\n\r\n");
                byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
                int bodyLen = headOnly ? 0 : r.Body.Length;
                var all = new byte[head.Length + bodyLen];
                Buffer.BlockCopy(head, 0, all, 0, head.Length);
                if (bodyLen > 0) Buffer.BlockCopy(r.Body, 0, all, head.Length, bodyLen);
                int sent = 0;
                while (sent < all.Length) sent += s.Send(all, sent, all.Length - sent, SocketFlags.None);
            }
            catch (Exception) { close = true; }
        }

        public void Dispose()
        {
            Socket[] open;
            Thread[] ts;
            lock (sync)
            {
                stopped = true;
                open = new Socket[conns.Count];
                conns.CopyTo(open);
                ts = threads.ToArray();
            }
            try { listener?.Stop(); } catch (Exception) { }
            foreach (var c in open) Close(c);
            var sw = Stopwatch.StartNew();
            try { acceptThread?.Join(1000); } catch (Exception) { }
            foreach (var t in ts)
            {
                int left = (int)Math.Max(50, 1500 - sw.ElapsedMilliseconds);
                try { t.Join(left); } catch (Exception) { }
            }
        }
    }
}
