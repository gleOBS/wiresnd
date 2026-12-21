using System;
using System.Globalization;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WireSnd.Core.Inputs;
using WireSnd.Inputs.Dlna;
using Xunit;

namespace WireSnd.Tests
{
    /// <summary>Windows "Play To" and other controllers: SinkProtocolInfo, download headers, DAW WAV files, a controller on this PC.</summary>
    [Collection("network")]
    public class DlnaCompatTests
    {
        // ---- SinkProtocolInfo -------------------------------------------------------------------------------

        static readonly string[] MfMimes =
        {
            "audio/mpeg", "audio/mp3", "audio/x-mpeg", "audio/aac", "audio/aacp", "audio/x-aac", "audio/mp4", "audio/x-m4a", "audio/m4a",
            "audio/flac", "audio/x-flac", "audio/x-ms-wma",
        };

        [Fact]
        public void Sink_info_has_four_fields_per_entry_and_the_profiles_windows_looks_for()
        {
            var all = new ManagedMediaDecoderFactory().MimeTypes.Concat(MfMimes);
            var entries = SinkProtocols.Entries(all);
            foreach (var e in entries)
            {
                var p = e.Split(':');
                Assert.Equal(4, p.Length);
                Assert.Equal("http-get", p[0]);
                Assert.Equal("*", p[1]);
                Assert.StartsWith("audio/", p[2]);
                Assert.True(p[3] == "*" || p[3].StartsWith("DLNA.ORG_PN=", StringComparison.Ordinal), e);
            }
            Assert.Equal(entries.Count, entries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var want in new[]
            {
                "http-get:*:audio/mpeg:DLNA.ORG_PN=MP3", "http-get:*:audio/mpeg:*",
                "http-get:*:audio/L16;rate=44100;channels=2:DLNA.ORG_PN=LPCM", "http-get:*:audio/L16;rate=48000;channels=2:DLNA.ORG_PN=LPCM",
                "http-get:*:audio/x-ms-wma:DLNA.ORG_PN=WMABASE", "http-get:*:audio/x-ms-wma:DLNA.ORG_PN=WMAFULL",
                "http-get:*:audio/mp4:DLNA.ORG_PN=AAC_ISO_320", "http-get:*:audio/vnd.dlna.adts:DLNA.ORG_PN=AAC_ADTS",
                "http-get:*:audio/wav:*", "http-get:*:audio/x-wav:*", "http-get:*:audio/flac:*", "http-get:*:audio/x-flac:*",
            })
                Assert.Contains(want, entries);
        }

        [Fact]
        public void Sink_info_lists_only_what_the_decoders_can_do()
        {
            // the managed decoders alone: no mp3, aac, wma, flac and no profile for them
            var e = SinkProtocols.Entries(new ManagedMediaDecoderFactory().MimeTypes);
            Assert.DoesNotContain(e, x => x.Contains("mpeg") || x.Contains("wma") || x.Contains("mp4") || x.Contains("flac") || x.Contains("adts") || x.Contains("MP3"));
            Assert.Contains(e, x => x.Contains("audio/wav"));
            // a profile is never listed for a type that is not decodable; LPCM only within 1–2 channels and 8–48 kHz
            Assert.Empty(SinkProtocols.Entries(Array.Empty<string>()));
            var l = SinkProtocols.Entries(new[] { "audio/L16;rate=96000;channels=2", "audio/L16;rate=44100;channels=6" });
            Assert.DoesNotContain(l, x => x.Contains("LPCM"));
            Assert.Equal(2, l.Count);
        }

        [Fact]
        public void The_live_renderer_answers_with_profiles_and_the_description_names_the_dlna_class()
        {
            var gate = new AllowAllGate();
            var opt = new DlnaOptions
            {
                HttpBind = IPAddress.Loopback, FirstHttpPort = 18700 + new Random().Next(0, 300), SsdpListen = new IPEndPoint(IPAddress.Loopback, FreeUdpPort()),
                NotifyTarget = new IPEndPoint(IPAddress.Loopback, FreeUdpPort()), JoinMulticast = false, Interfaces = new[] { IPAddress.Loopback }, AliveSeconds = 3600,
            };
            using (var rx = new DlnaReceiver("T", gate, new NullSink(), new ManagedMediaDecoderFactory(), opt))
            {
                rx.Start();
                string soap = "<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>" +
                              "<u:GetProtocolInfo xmlns:u=\"urn:schemas-upnp-org:service:ConnectionManager:1\"/></s:Body></s:Envelope>";
                string r = Http(rx.HttpPort, "POST", "/ConnectionManager/control", soap, "\"urn:schemas-upnp-org:service:ConnectionManager:1#GetProtocolInfo\"");
                Assert.Contains("http-get:*:audio/L16;rate=44100;channels=2:DLNA.ORG_PN=LPCM", r);
                Assert.Contains("http-get:*:audio/wav:*", r);
                string d = Http(rx.HttpPort, "GET", "/description.xml", null, null);
                Assert.Contains("DMR-1.50", d);
                Assert.Contains("urn:schemas-upnp-org:device:MediaRenderer:1", d);
                Assert.Contains("ConnectionManager", d);
            }
        }

        static string Http(int port, string method, string path, string body, string soapAction)
        {
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, port);
                var s = c.GetStream();
                var sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: Microsoft-Windows/10.0 UPnP/1.0\r\nConnection: close\r\n");
                if (soapAction != null) sb.Append("SOAPACTION: ").Append(soapAction).Append("\r\n");
                byte[] b = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
                if (body != null) sb.Append("Content-Type: text/xml; charset=\"utf-8\"\r\nContent-Length: ").Append(b.Length).Append("\r\n");
                sb.Append("\r\n");
                var h = Encoding.ASCII.GetBytes(sb.ToString());
                s.Write(h, 0, h.Length);
                s.Write(b, 0, b.Length);
                using (var ms = new MemoryStream())
                {
                    s.ReadTimeout = 5000;
                    s.CopyTo(ms);
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        static int FreeUdpPort()
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                return ((IPEndPoint)s.LocalEndPoint).Port;
            }
        }

        sealed class AllowAllGate : IInputGate
        {
            public event Action Changed { add { } remove { } }
            public bool IsAllowed(InputService service, InputDevice device) => service == InputService.Dlna;
        }

        sealed class NullSink : IInputAudioSink
        {
            public IInputSession Open(InputService service, InputDevice device) => null;
        }

        // ---- a small HTTP server that records what the renderer sends ---------------------------------------

        sealed class Srv : IDisposable
        {
            readonly TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            public readonly ConcurrentQueue<Dictionary<string, string>> Requests = new ConcurrentQueue<Dictionary<string, string>>();
            public byte[] Data = Array.Empty<byte>();
            public bool Chunked, NoLength;
            public string ContentType = "audio/wav";
            public int Port => ((IPEndPoint)l.LocalEndpoint).Port;
            volatile bool stop;

            public Srv()
            {
                l.Start();
                new Thread(() =>
                {
                    while (!stop)
                    {
                        TcpClient c;
                        try { c = l.AcceptTcpClient(); } catch (Exception) { return; }
                        ThreadPool.QueueUserWorkItem(_ => Serve(c));
                    }
                }) { IsBackground = true }.Start();
            }

            void Serve(TcpClient c)
            {
                try
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var sr = new StreamReader(s, Encoding.ASCII);
                        string line = sr.ReadLine(), h;
                        var hd = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "_line", line ?? "" } };
                        while (!string.IsNullOrEmpty(h = sr.ReadLine()))
                        {
                            int i = h.IndexOf(':');
                            if (i > 0) hd[h.Substring(0, i).Trim()] = h.Substring(i + 1).Trim();
                        }
                        Requests.Enqueue(hd);
                        var head = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: " + ContentType + "\r\ncontentFeatures.dlna.org: DLNA.ORG_OP=00\r\nConnection: close\r\n");
                        if (Chunked) head.Append("Transfer-Encoding: chunked\r\n");
                        else if (!NoLength) head.Append("Content-Length: " + Data.Length + "\r\n");
                        head.Append("\r\n");
                        var hb = Encoding.ASCII.GetBytes(head.ToString());
                        s.Write(hb, 0, hb.Length);
                        if (Chunked)
                        {
                            for (int pos = 0; pos < Data.Length; pos += 1000)
                            {
                                int n = Math.Min(1000, Data.Length - pos);
                                var cb = Encoding.ASCII.GetBytes(n.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
                                s.Write(cb, 0, cb.Length);
                                s.Write(Data, pos, n);
                                s.Write(new byte[] { 13, 10 }, 0, 2);
                            }
                            var end = Encoding.ASCII.GetBytes("0\r\n\r\n");
                            s.Write(end, 0, end.Length);
                        }
                        else s.Write(Data, 0, Data.Length);
                    }
                }
                catch (Exception) { }
            }

            public string Url(string path) => "http://127.0.0.1:" + Port + path;
            public void Dispose() { stop = true; try { l.Stop(); } catch (Exception) { } }
        }

        static IDisposable Loopback() => MediaOpenContext.Begin(new MediaNetPolicy { AllowLoopback = true }, CancellationToken.None);

        [Fact]
        public void Download_sends_the_headers_dlna_servers_expect()
        {
            using (var srv = new Srv { Data = Wav(1, 2, 16, 44100, Frames(100, 16, false)) })
            using (Loopback())
            {
                using (var d = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/a.wav?token=abc")), "audio/wav", 0)) Assert.Equal(44100, d.SampleRate);
                Assert.True(srv.Requests.TryDequeue(out var h));
                Assert.Equal("Streaming", h["transferMode.dlna.org"]);
                Assert.Equal("1", h["getcontentFeatures.dlna.org"]);
                Assert.Contains("UPnP/1.0", h["User-Agent"]);
                Assert.Contains("DLNADOC/1.50", h["User-Agent"]);
                Assert.Contains("/a.wav?token=abc", h["_line"]);
            }
        }

        [Fact]
        public void Chunked_and_length_less_answers_without_ranges_play_to_the_end()
        {
            // what the Windows media server may do after it re-encodes a file: no length, chunked, no Range
            var frames = Frames(3000, 16, false);
            foreach (var mode in new[] { "chunked", "nolength" })
            {
                using (var srv = new Srv { Data = Wav(1, 2, 16, 44100, frames), Chunked = mode == "chunked", NoLength = mode == "nolength" })
                using (Loopback())
                using (var d = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/x")), "audio/wav", 0))
                {
                    var buf = new float[8192];
                    long total = 0;
                    int n;
                    while ((n = d.Read(buf, 4096)) > 0) total += n;
                    Assert.Equal(3000, total);
                }
            }
        }

        [Fact]
        public void Windows_server_sending_raw_l16_after_reencoding_is_decoded_big_endian()
        {
            var pcm = new byte[400];
            for (int i = 0; i < 100; i++) { short v = (short)(i * 300 - 15000); pcm[4 * i] = (byte)(v >> 8); pcm[4 * i + 1] = (byte)v; pcm[4 * i + 2] = (byte)(-v >> 8); pcm[4 * i + 3] = (byte)(-v); }
            using (var srv = new Srv { Data = pcm, Chunked = true, ContentType = "audio/L16;rate=48000;channels=2" })
            using (Loopback())
            using (var d = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/x")), "", 0))
            {
                Assert.Equal(48000, d.SampleRate);
                var buf = new float[512];
                Assert.Equal(100, d.Read(buf, 256));
                Assert.Equal((0 * 300 - 15000) / 32768f, buf[0], 5);
                Assert.Equal((99 * 300 - 15000) / 32768f, buf[198], 5);
                Assert.Equal(-(99 * 300 - 15000) / 32768f, buf[199], 5);
            }
        }

        // ---- WAV from a DAW ---------------------------------------------------------------------------------

        /// <summary>Samples in -1…1 for each channel, deterministic.</summary>
        static double[] Frames(int frames, int bits, bool isFloat, int channels = 2)
        {
            var r = new double[frames * channels];
            for (int i = 0; i < frames; i++)
                for (int c = 0; c < channels; c++)
                    r[i * channels + c] = Math.Sin(i * 0.05 * (c + 1)) * 0.8 + (i % 7 == 0 ? 0.1 : 0);
            return r;
        }

        static byte[] Wav(int tag, int channels, int bits, int rate, double[] samples, bool extensible = false, int container = 0, int fmtExtraBytesFirst = 0)
        {
            int cont = container == 0 ? bits : container;      // bits of the container (BitsPerSample of the header)
            int bps = cont / 8;
            var data = new MemoryStream();
            var dw = new BinaryWriter(data);
            foreach (double v in samples)
            {
                switch (tag == 3 ? 100 + bits : bits)
                {
                    case 8: dw.Write((byte)Math.Round(v * 127 + 128)); break;
                    case 16: dw.Write((short)Math.Round(v * 32767)); break;
                    case 24:
                        {
                            int x = (int)Math.Round(v * 8388607);
                            if (cont == 24) { dw.Write((byte)x); dw.Write((byte)(x >> 8)); dw.Write((byte)(x >> 16)); }
                            else dw.Write(x << 8);   // 24 valid bits in a 32-bit container, left aligned
                            break;
                        }
                    case 32: dw.Write((int)Math.Round(v * 2147483647.0)); break;
                    case 132: dw.Write((float)v); break;
                    case 164: dw.Write(v); break;
                }
            }
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(0); w.Write(Encoding.ASCII.GetBytes("WAVE"));
            // chunks that DAWs add in front of the data
            w.Write(Encoding.ASCII.GetBytes("JUNK")); w.Write(28); w.Write(new byte[28]);
            w.Write(Encoding.ASCII.GetBytes("fmt "));
            if (extensible)
            {
                w.Write(40); w.Write((short)-2); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * bps); w.Write((short)(channels * bps)); w.Write((short)cont);
                w.Write((short)22); w.Write((short)bits); w.Write(channels == 2 ? 3 : 4);
                w.Write((short)tag); w.Write(new byte[] { 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xAA, 0, 0x38, 0x9B, 0x71 });
            }
            else
            {
                w.Write(16); w.Write((short)tag); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * bps); w.Write((short)(channels * bps)); w.Write((short)cont);
            }
            if (tag == 3 && !extensible) { w.Write(Encoding.ASCII.GetBytes("fact")); w.Write(4); w.Write(samples.Length / channels); }
            w.Write(Encoding.ASCII.GetBytes("LIST")); w.Write(9); w.Write(Encoding.ASCII.GetBytes("INFOabcde")); w.Write((byte)0);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write((int)data.Length); w.Write(data.ToArray());
            var all = ms.ToArray();
            BitConverter.GetBytes(all.Length - 8).CopyTo(all, 4);
            return all;
        }

        public static IEnumerable<object[]> DawFormats()
        {
            // tag, bits, container (0 = same), extensible, rate, channels
            foreach (int rate in new[] { 44100, 48000, 88200, 96000 })
            {
                yield return new object[] { 1, 16, 0, false, rate, 2 };
                yield return new object[] { 1, 24, 0, false, rate, 2 };
                yield return new object[] { 1, 32, 0, false, rate, 2 };
                yield return new object[] { 3, 32, 0, false, rate, 2 };
            }
            yield return new object[] { 1, 24, 0, true, 44100, 2 };    // WAVE_FORMAT_EXTENSIBLE, 24 bits packed
            yield return new object[] { 1, 24, 32, true, 48000, 2 };   // 24 valid bits in a 32-bit container
            yield return new object[] { 1, 32, 0, true, 44100, 2 };
            yield return new object[] { 3, 32, 0, true, 96000, 2 };    // float extensible (FL Studio / Reaper style)
            yield return new object[] { 3, 64, 0, false, 48000, 2 };
            yield return new object[] { 1, 8, 0, false, 44100, 2 };
            yield return new object[] { 1, 24, 0, false, 44100, 1 };   // mono is played on both sides
        }

        [Theory]
        [MemberData(nameof(DawFormats))]
        public void Daw_wav_is_decoded_to_the_expected_float_samples(int tag, int bits, int container, bool extensible, int rate, int channels)
        {
            const int frames = 5000;
            var src = Frames(frames, bits, tag == 3, channels);
            using (var srv = new Srv { Data = Wav(tag, channels, bits, rate, src, extensible, container) })
            using (Loopback())
            using (var d = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/d.wav")), "audio/x-wav", 0))
            {
                Assert.Equal(rate, d.SampleRate);
                Assert.InRange(d.DurationMs - frames * 1000L / rate, -1L, 1L);
                var got = new List<float>();
                var buf = new float[8192];
                int n;
                while ((n = d.Read(buf, 4096)) > 0) for (int i = 0; i < n * 2; i++) got.Add(buf[i]);
                Assert.Equal(frames * 2, got.Count);
                // 8-bit has 1/128 steps, 16-bit 1/32768, the rest is practically exact
                double tol = bits == 8 ? 0.02 : bits == 16 ? 1e-4 : 1e-6;   // the test encoder scales by 2^(n-1)-1, the decoder divides by 2^(n-1)
                for (int i = 0; i < frames; i++)
                {
                    Assert.InRange(got[2 * i] - src[i * channels], -tol, tol);
                    double rightExpected = channels >= 2 ? src[i * channels + 1] : src[i * channels];
                    Assert.InRange(got[2 * i + 1] - rightExpected, -tol, tol);
                }
            }
        }

        [Fact]
        public void Daw_wav_seek_lands_on_the_right_frame_in_every_depth()
        {
            foreach (var f in new[] { (1, 24, false), (1, 32, false), (3, 32, true) })
            {
                var src = Frames(48000, f.Item2, f.Item1 == 3);
                using (var srv = new Srv { Data = Wav(f.Item1, 2, f.Item2, 48000, src, f.Item3) })
                using (Loopback())
                using (var d = new ManagedMediaDecoderFactory().Open(new Uri(srv.Url("/d.wav")), "audio/wav", 500))
                {
                    var buf = new float[16];
                    Assert.Equal(8, d.Read(buf, 8));
                    Assert.Equal((float)src[24000 * 2], buf[0], 5);
                    Assert.Equal((float)src[24000 * 2 + 1], buf[1], 5);
                }
            }
        }

        // ---- a controller on this PC ------------------------------------------------------------------------

        [Fact]
        public void Own_addresses_are_refused_as_a_source_unless_the_controller_is_this_pc()
        {
            var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && a.GetAddressBytes()[0] != 169);
            if (own != null)
            {
                Assert.True(NetGuard.IsForbidden(own, false));
                Assert.False(NetGuard.IsForbidden(own, false, true));
            }
            Assert.True(NetGuard.IsForbidden(IPAddress.Loopback, false));
            Assert.False(NetGuard.IsForbidden(IPAddress.Loopback, false, true));
            // never: unspecified, multicast, broadcast, somebody else's link-local, metadata address
            foreach (var bad in new[] { "0.0.0.0", "239.255.255.250", "255.255.255.255", "169.254.169.254", "224.0.0.1" })
                Assert.True(NetGuard.IsForbidden(IPAddress.Parse(bad), false, true), bad);
        }

        [Fact]
        public void A_local_controller_may_serve_from_loopback_and_a_remote_one_may_not()
        {
            using (var srv = new Srv { Data = Wav(1, 2, 16, 44100, Frames(50, 16, false)) })
            {
                var strict = new MediaNetPolicy();   // nothing special: loopback refused
                using (MediaOpenContext.Begin(strict, CancellationToken.None))
                    Assert.Throws<IOException>(() => HttpMediaStream.Open(new Uri(srv.Url("/a.wav"))));
                using (MediaOpenContext.Begin(strict.WithOwn(), CancellationToken.None))
                using (var s = HttpMediaStream.Open(new Uri(srv.Url("/a.wav")))) Assert.True(s.KnownLength > 44);
            }
        }

        [Fact]
        public void SetAVTransportURI_of_a_local_controller_accepts_its_own_address_and_the_log_has_no_query()
        {
            var log = new List<string>();
            var gate = new AllowAllGate();
            using (var r = new DlnaRenderer(gate, new NullSink(), new ManagedMediaDecoderFactory(), "", m => { lock (log) log.Add(m); }))
            {
                string didl = "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\"><item id=\"1\"><res protocolInfo=\"http-get:*:audio/mpeg:DLNA.ORG_PN=MP3;DLNA.ORG_OP=01\">x</res></item></DIDL-Lite>";
                var args = new Dictionary<string, string> { { "InstanceID", "0" }, { "CurrentURI", "http://127.0.0.1:10243/WMPNSSv4/123/1.mp3?secret=TOPSECRET&x=1" }, { "CurrentURIMetaData", didl } };
                var remote = new InputDevice { Id = "ip:192.168.1.50", Name = "Android 11 · BubbleUPnP", UserAgent = "Android/11 UPnP/1.0 BubbleUPnP/3.8" };
                var ex = Assert.Throws<UpnpException>(() => r.Invoke(Upnp.AvTransport, "SetAVTransportURI", args, remote));
                Assert.Equal(716, ex.Code);

                var local = new InputDevice { Id = LocalHost.Id, Name = LocalHost.Name, IsLocal = true, UserAgent = "Microsoft-Windows/10.0 UPnP/1.0" };
                r.Invoke(Upnp.AvTransport, "SetAVTransportURI", args, local);
                string line;
                lock (log) line = log.Single(m => m.Contains("SetAVTransportURI"));
                Assert.DoesNotContain("TOPSECRET", line);
                Assert.Contains("/WMPNSSv4/123/1.mp3", line);
                Assert.Contains("audio/mpeg", line);
                Assert.Contains("DLNA.ORG_PN=MP3", line);
                Assert.Contains("Microsoft-Windows/10.0", line);
                Assert.True(line.Length < 400);
            }
        }

        [Fact]
        public void Long_urls_are_cut_to_eighty_characters_in_the_log()
        {
            var u = new Uri("http://192.168.1.50:8080/" + new string('a', 300) + ".mp3?k=v");
            string s = DlnaRenderer.Shorten(u);
            Assert.True(s.Length <= 80);
            Assert.DoesNotContain("k=v", s);
        }

        [Fact]
        public void Didl_protocolinfo_of_the_resource_that_is_being_played_is_taken()
        {
            string didl = "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\"><item id=\"1\">" +
                          "<res protocolInfo=\"http-get:*:audio/L16;rate=44100;channels=2:DLNA.ORG_PN=LPCM\">http://h/transcoded</res>" +
                          "<res protocolInfo=\"http-get:*:audio/mpeg:DLNA.ORG_PN=MP3\">http://h/original.mp3</res></item></DIDL-Lite>";
            Assert.Equal("audio/mpeg", Upnp.ParseDidl(didl, "http://h/original.mp3").Mime);
            Assert.Equal("audio/L16;rate=44100;channels=2", Upnp.ParseDidl(didl, "http://h/transcoded").Mime);
            Assert.Equal("audio/L16;rate=44100;channels=2", Upnp.ParseDidl(didl).Mime);
        }
    }
}
