using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using WireSnd.Core.Inputs;

namespace WireSnd.Inputs.Dlna
{
    /// <summary>One thread that runs delayed jobs in order: event delivery, expiry, periodic announcements.</summary>
    internal sealed class WorkQueue : IDisposable
    {
        sealed class Item { public long Due; public long Order; public Action Run; }

        readonly List<Item> items = new List<Item>();
        readonly object sync = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Thread thread;
        readonly Action<string> log;
        volatile bool stopped;
        long order;

        public WorkQueue(Action<string> log)
        {
            this.log = log;
            thread = new Thread(Loop) { IsBackground = true, Name = "DLNA worker" };
        }

        public void Start() => thread.Start();

        static long Now() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        public void Post(Action a, int delayMs = 0)
        {
            lock (sync)
            {
                if (stopped) return;
                items.Add(new Item { Due = Now() + delayMs, Order = ++order, Run = a });
            }
            wake.Set();
        }

        void Loop()
        {
            while (!stopped)
            {
                Item next = null;
                int wait = 1000;
                lock (sync)
                {
                    foreach (var i in items)
                        if (next == null || i.Due < next.Due || (i.Due == next.Due && i.Order < next.Order)) next = i;
                    if (next != null)
                    {
                        long left = next.Due - Now();
                        if (left <= 0) items.Remove(next);
                        else { wait = (int)Math.Min(left, 1000); next = null; }
                    }
                }
                if (next == null) { wake.WaitOne(wait); continue; }
                try { next.Run(); }
                catch (Exception e) { log?.Invoke(L.T("dlna.workerErr", e.Message)); }
            }
        }

        public void Dispose()
        {
            stopped = true;
            lock (sync) items.Clear();
            wake.Set();
            if (thread.IsAlive && Thread.CurrentThread != thread) thread.Join(4000);
        }
    }

    /// <summary>
    /// GENA: subscriptions and events. All outgoing NOTIFY requests are sent by the single worker thread with a
    /// short timeout; a subscriber that does not answer three times in a row is dropped.
    /// </summary>
    internal sealed class EventHub : IDisposable
    {
        sealed class Subscription
        {
            public string Sid;
            public ServiceDef Svc;
            public Uri Callback;
            public InputDevice Device;
            public long ExpiresMs;
            public long Seq;
            public int Failures;
            public bool Ready;
        }

        const int MaxSubscriptions = 64;
        const int DeliverTimeoutMs = 3000;

        readonly object sync = new object();
        readonly List<Subscription> subs = new List<Subscription>();
        readonly WorkQueue work;
        readonly IInputGate gate;
        readonly Func<ServiceDef, List<KeyValuePair<string, string>>> snapshot;
        readonly string serverHeader;
        readonly Action<string> log;
        volatile bool stopped;
        volatile Socket active;

        public EventHub(WorkQueue work, IInputGate gate, string serverHeader,
            Func<ServiceDef, List<KeyValuePair<string, string>>> snapshot, Action<string> log)
        {
            this.work = work;
            this.gate = gate;
            this.serverHeader = serverHeader;
            this.snapshot = snapshot;
            this.log = log;
            work.Post(Sweep, 1000);
        }

        static long Now() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        /// <summary>
        /// Event callbacks go to ephemeral ports (BubbleUPnP, Windows, foobar2000 and the like all listen on ports
        /// above 1023); the well-known ports are refused so a controller cannot make the PC poke at system services
        /// of its own host, except 80 and 443 which some embedded controllers use.
        /// </summary>
        public static bool CallbackPortAllowed(int port) => port >= 1024 || port == 80 || port == 443;

        public int Count { get { lock (sync) return subs.Count; } }

        /// <summary>Creates a subscription. The caller sends the response and then calls <see cref="Activate"/>.</summary>
        public string Subscribe(ServiceDef svc, Uri callback, InputDevice device, int timeoutSec, out Action activate)
        {
            activate = null;
            Subscription s;
            lock (sync)
            {
                if (stopped || subs.Count >= MaxSubscriptions) return null;
                s = new Subscription
                {
                    Sid = "uuid:" + Guid.NewGuid().ToString(),
                    Svc = svc,
                    Callback = callback,
                    Device = device,
                    ExpiresMs = Now() + timeoutSec * 1000L,
                };
                subs.Add(s);
            }
            activate = () => Activate(s);
            return s.Sid;
        }

        void Activate(Subscription s)
        {
            lock (sync)
            {
                if (stopped || !subs.Contains(s)) return;
                s.Ready = true;
            }
            work.Post(() => Deliver(s, snapshot(s.Svc)));
        }

        /// <summary>Renews a subscription; the same device only. False when unknown.</summary>
        public bool Renew(string sid, InputDevice device, int timeoutSec, ServiceDef svc)
        {
            lock (sync)
            {
                var s = subs.FirstOrDefault(x => x.Sid == sid);
                if (s == null || s.Svc != svc || s.Device.Id != device.Id) return false;
                s.ExpiresMs = Now() + timeoutSec * 1000L;
                return true;
            }
        }

        public bool Unsubscribe(string sid, InputDevice device, ServiceDef svc)
        {
            lock (sync)
            {
                var s = subs.FirstOrDefault(x => x.Sid == sid);
                if (s == null || s.Svc != svc || s.Device.Id != device.Id) return false;
                subs.Remove(s);
                return true;
            }
        }

        /// <summary>Drops subscriptions of devices that are no longer allowed.</summary>
        public void DropDisallowed()
        {
            Subscription[] all;
            lock (sync) all = subs.ToArray();
            foreach (var s in all)
            {
                if (gate.IsAllowed(InputService.Dlna, s.Device)) continue;
                lock (sync) subs.Remove(s);
            }
        }

        /// <summary>Sends a change to every ready subscriber of the service.</summary>
        public void Publish(ServiceDef svc, List<KeyValuePair<string, string>> changes)
        {
            if (changes.Count == 0) return;
            lock (sync)
            {
                if (stopped) return;
                foreach (var s in subs)
                {
                    if (s.Svc != svc || !s.Ready) continue;
                    var sub = s;
                    work.Post(() => Deliver(sub, changes));
                }
            }
        }

        void Sweep()
        {
            if (stopped) return;
            long now = Now();
            lock (sync) subs.RemoveAll(s => s.ExpiresMs <= now);
            work.Post(Sweep, 1000);
        }

        public static string BuildPropertySet(ServiceDef svc, List<KeyValuePair<string, string>> vars)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<e:propertyset xmlns:e=\"urn:schemas-upnp-org:event-1-0\">");
            if (svc == Upnp.ConnectionManager)
            {
                foreach (var kv in vars)
                    sb.Append("<e:property><").Append(kv.Key).Append('>').Append(Upnp.Esc(kv.Value)).Append("</").Append(kv.Key).Append("></e:property>");
            }
            else
            {
                bool rcs = svc == Upnp.RenderingControl;
                var inner = new StringBuilder();
                inner.Append("<Event xmlns=\"").Append(rcs ? Upnp.RcsNs : Upnp.AvtNs).Append("\"><InstanceID val=\"0\">");
                foreach (var kv in vars)
                {
                    inner.Append('<').Append(kv.Key);
                    if (rcs && (kv.Key == "Volume" || kv.Key == "Mute")) inner.Append(" channel=\"Master\"");
                    inner.Append(" val=\"").Append(Upnp.Esc(kv.Value)).Append("\"/>");
                }
                inner.Append("</InstanceID></Event>");
                sb.Append("<e:property><LastChange>").Append(Upnp.Esc(inner.ToString())).Append("</LastChange></e:property>");
            }
            sb.Append("</e:propertyset>");
            return sb.ToString();
        }

        /// <summary>Runs on the worker thread.</summary>
        void Deliver(Subscription s, List<KeyValuePair<string, string>> vars)
        {
            if (stopped) return;
            long seq;
            lock (sync)
            {
                if (!subs.Contains(s)) return;
                seq = s.Seq++;
            }
            if (!gate.IsAllowed(InputService.Dlna, s.Device))
            {
                lock (sync) subs.Remove(s);
                return;
            }
            bool ok = Post(s.Callback, s.Sid, seq, BuildPropertySet(s.Svc, vars));
            lock (sync)
            {
                if (ok) s.Failures = 0;
                else if (++s.Failures >= 3) { subs.Remove(s); log?.Invoke(L.T("dlna.subDropped", s.Device.Id)); }
            }
        }

        bool Post(Uri cb, string sid, long seq, string xml)
        {
            Socket sock = null;
            try
            {
                var body = Encoding.UTF8.GetBytes(xml);
                var head = new StringBuilder();
                string path = cb.PathAndQuery;
                head.Append("NOTIFY ").Append(path.Length == 0 ? "/" : path).Append(" HTTP/1.1\r\n");
                head.Append("HOST: ").Append(cb.Host).Append(':').Append(cb.Port.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                head.Append("CONTENT-TYPE: text/xml; charset=\"utf-8\"\r\nNT: upnp:event\r\nNTS: upnp:propchange\r\n");
                head.Append("SID: ").Append(sid).Append("\r\nSEQ: ").Append(seq.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                head.Append("USER-AGENT: ").Append(serverHeader).Append("\r\n");
                head.Append("CONTENT-LENGTH: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\nCONNECTION: close\r\n\r\n");
                var hb = Encoding.UTF8.GetBytes(head.ToString());

                IPAddress ip;
                if (!IPAddress.TryParse(cb.Host, out ip) || !CallbackPortAllowed(cb.Port)) return false;
                sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { SendTimeout = DeliverTimeoutMs, ReceiveTimeout = DeliverTimeoutMs };
                active = sock;
                if (stopped) return false;
                var ar = sock.BeginConnect(new IPEndPoint(ip, cb.Port), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(DeliverTimeoutMs)) return false;
                sock.EndConnect(ar);
                sock.Send(hb);
                sock.Send(body);
                var buf = new byte[256];
                int n = sock.Receive(buf);
                string status = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                return status.StartsWith("HTTP/1.", StringComparison.Ordinal) && status.Length > 9 && status[9] == '2';
            }
            catch (Exception) { return false; }
            finally
            {
                active = null;
                try { sock?.Close(); } catch (Exception) { }
            }
        }

        public void Dispose()
        {
            stopped = true;
            lock (sync) subs.Clear();
            try { active?.Close(); } catch (Exception) { }
        }
    }
}
