using System;
using WireSnd.Core.Localization;
using System.Collections.Generic;
using System.Windows.Forms;
using WireSnd.Core.Session;

namespace WireSnd.App.WinForms
{
    /// <summary>How one sink (output) is doing; the values grow with the trouble, the worst of the outputs is shown.</summary>
    enum SinkPhase { Direct, Synced, Adjusting, Waiting, WaitSource, NoDevice, Bad }

    // The state in human words: one summary that the status bar, the tray tooltip, the tray icon and the mini-panel share.
    // The numbers (ms, ppm, loss) stay on the page "Журнал" and in the log file.
    sealed partial class MainForm
    {
        const long HealthWindowMs = 60_000, BadWindowMs = 10_000, SilentAfterMs = 10_000;
        const double SyncedErrorMs = 2.0;
        const int BadLossPermille = 20;   // 2 %

        struct HealthSample { public long Ms, Resyncs, Concealed; }

        sealed class SinkHealth
        {
            public readonly List<HealthSample> Samples = new List<HealthSample>();
            public long LastMs = long.MinValue / 2, PlayingSinceMs = -1;
        }

        readonly Dictionary<SinkNode, SinkHealth> health = new Dictionary<SinkNode, SinkHealth>();
        SourceNode healthSource;
        long lastLoudMs;
        RoomsAdapter roomsAdapter;

        /// <summary>One line for the bottom of the window ("     " between the parts).</summary>
        string statusBarText = "";
        /// <summary>The same in a form for the tray panel (" · " between the parts) and the tooltip of the icon.</summary>
        string panelStateText = "", trayTipText = "WireSnd";
        TrayState trayState = TrayState.Normal;

        static string RoomsText(int n) => L.Plural("plural.rooms", n);

        SinkPhase PhaseOf(OutputRow r, long now)
        {
            var s = r.Sink;
            if (r.Failing) return SinkPhase.NoDevice;
            if (!s.IsLocal && s.Source == null) return SinkPhase.WaitSource;
            var p = s.Playout;
            SinkHealth h;
            if (!health.TryGetValue(s, out h)) health[s] = h = new SinkHealth();
            if (!p.Playing) { h.PlayingSinceMs = -1; return SinkPhase.Waiting; }
            if (h.PlayingSinceMs < 0) h.PlayingSinceMs = now;
            if (s.IsLocal) return SinkPhase.Direct;

            if (now - h.LastMs >= 1000)
            {
                h.LastMs = now;
                h.Samples.Add(new HealthSample { Ms = now, Resyncs = p.Resyncs, Concealed = s.ConcealedFrames });
                while (h.Samples.Count > 0 && h.Samples[0].Ms < now - HealthWindowMs - 1500) h.Samples.RemoveAt(0);
            }
            bool grace = now - h.PlayingSinceMs < BadWindowMs;
            bool concealedGrows = false;
            foreach (var smp in h.Samples)
                if (smp.Ms >= now - BadWindowMs) { concealedGrows = s.ConcealedFrames > smp.Concealed; break; }
            if (!grace && (s.LossPermille > BadLossPermille || concealedGrows)) return SinkPhase.Bad;
            bool resynced = h.Samples.Count > 0 && p.Resyncs > h.Samples[0].Resyncs;
            return Math.Abs(p.ErrorMs) < SyncedErrorMs && !resynced ? SinkPhase.Synced : SinkPhase.Adjusting;
        }

        /// <summary>Four times a second, before the status bar and the tray are drawn.</summary>
        void UpdateStateSummary(long now)
        {
            var bar = new List<string>();
            var tip = new List<string>();
            bool playing = false, problem = false;

            if (source == null) healthSource = null;
            else
            {
                if (source != healthSource) { healthSource = source; lastLoudMs = now; }
                if (source.LevelDb > -90) lastLoudMs = now;
                int rooms = roomsAdapter != null ? roomsAdapter.GetRooms().Count : source.SinkCount;
                if (now - lastLoudMs > SilentAfterMs)
                {
                    bar.Add(L.T("st.nosound"));
                    tip.Add(L.T("tip.nosound"));
                    problem = true;
                }
                else if (rooms == 0) { bar.Add(L.T("st.waitSinks")); tip.Add(L.T("tip.waitSinks")); }
                else
                {
                    bar.Add(L.T("st.sendTo", RoomsText(rooms)));
                    tip.Add(L.T("tip.sendTo", RoomsText(rooms)));
                    playing = true;
                }
            }

            SinkPhase? worst = null;
            SinkNode net = null;
            var alive = new HashSet<SinkNode>();
            foreach (var r in outputs)
            {
                if (r.Sink == null) continue;
                alive.Add(r.Sink);
                if (net == null && !r.Sink.IsLocal) net = r.Sink;
                var ph = PhaseOf(r, now);
                if (worst == null || ph > worst.Value) worst = ph;
            }
            foreach (var k in new List<SinkNode>(health.Keys)) if (!alive.Contains(k)) health.Remove(k);

            if (worst != null)
            {
                string who = net != null && net.Source != null
                    ? L.T("st.recvFrom", string.IsNullOrEmpty(net.SourceName) ? net.Source.Address.ToString() : net.SourceName) : L.T("st.recv");
                string key = net != null ? KeyStateText(net.GroupKeyState) : "";
                switch (worst.Value)
                {
                    case SinkPhase.Direct: bar.Add(L.T("st.direct")); tip.Add(L.T("tip.direct")); playing = true; break;
                    case SinkPhase.Synced: bar.Add(L.T("st.synced", who)); tip.Add(L.T("tip.synced")); playing = true; break;
                    case SinkPhase.Adjusting: bar.Add(L.T("st.adjusting", who)); tip.Add(L.T("tip.adjusting")); playing = true; break;
                    case SinkPhase.Bad: bar.Add(L.T("st.bad", who)); tip.Add(L.T("tip.bad")); problem = true; break;
                    case SinkPhase.WaitSource: bar.Add(L.T("st.waitSource")); tip.Add(L.T("tip.waitSource")); break;
                    case SinkPhase.NoDevice: bar.Add(L.T("st.noDevice")); tip.Add(L.T("tip.noDevice")); problem = true; break;
                    default: bar.Add(L.T("st.waitSound", who)); tip.Add(L.T("tip.waitSound")); break;
                }
                if (key.Length > 0) bar[bar.Count - 1] += " · " + key;
            }

            if (bar.Count == 0)
            {
                statusBarText = chkSource.Checked || chkSink.Checked ? L.T("st.starting") : L.T("st.stoppedBar");
                panelStateText = chkSource.Checked || chkSink.Checked ? L.T("st.starting") : L.T("st.stopped");
                trayTipText = L.T("tip.stopped");
            }
            else
            {
                statusBarText = string.Join("     ", bar);
                panelStateText = string.Join(" · ", bar);
                string t = L.T("tip.prefix", string.Join(", ", tip));
                trayTipText = t.Length > 63 ? t.Substring(0, 62) + "…" : t;
            }
            trayState = problem ? TrayState.Problem : playing ? TrayState.Playing : TrayState.Normal;
        }
    }
}
