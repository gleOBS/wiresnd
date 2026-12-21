using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace WireSnd.App.WinForms
{
    /// <summary>
    /// Adds inbound rules once (one UAC prompt). Profile "any": Windows often marks a WDS network as public; every rule
    /// is limited to the local subnet instead.
    /// </summary>
    static class Firewall
    {
        const string RuleName = "WireSnd UDP (local subnet)";
        const string OldRuleName = "WireSnd UDP 47000-47002";   // earlier versions: any remote address; replaced
        // phone players: AirPlay RTSP (TCP 5000-5999) and DLNA HTTP (TCP 8200-8299); their UDP (mDNS 5353, SSDP 1900,
        // RTP 6000-6999) is covered by the program rule above
        const string TcpRuleName = "WireSnd players TCP (local subnet)";

        public static void EnsureRules()
        {
            try
            {
                if (State() == FirewallState.Current || !FirewallPolicy.CanPassToCmd(Application.ExecutablePath)) return;
                var psi = new ProcessStartInfo("cmd.exe",
                    FirewallPolicy.RulesCommand(Application.ExecutablePath, RuleName, TcpRuleName, OldRuleName))
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                using (var p = Process.Start(psi)) p.WaitForExit(15000);
            }
            catch (System.ComponentModel.Win32Exception) { }   // UAC declined: Windows may still ask on its own
            catch (Exception) { }
        }

        /// <summary>Whether both rules exist and are for the program where it is now.</summary>
        public static FirewallState State()
        {
            try
            {
                var encoding = OutputEncoding();
                return FirewallPolicy.State(QueryRule(RuleName, encoding), QueryRule(TcpRuleName, encoding),
                    Application.ExecutablePath, encoding);
            }
            catch (Exception) { return FirewallState.Missing; }
        }

        [DllImport("kernel32.dll")]
        static extern uint GetOEMCP();

        // netsh writes to a pipe in the OEM code page; a Cyrillic path compares only when it is read as that
        static Encoding OutputEncoding() => Encoding.GetEncoding((int)GetOEMCP());

        /// <returns>the text of the rules with this name, or null when there is none</returns>
        static string QueryRule(string name, Encoding encoding)
        {
            var psi = new ProcessStartInfo("netsh", "advfirewall firewall show rule name=\"" + name + "\" verbose")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = encoding,
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode == 0 ? output : null;
            }
        }
    }
}
