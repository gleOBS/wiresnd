using System;
using System.Globalization;
using System.Diagnostics;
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
                if (QueryRule(RuleName) && QueryRule(TcpRuleName)) return;
                string args = string.Format(CultureInfo.InvariantCulture,
                    "/c netsh advfirewall firewall delete rule name=\"{3}\"" +
                    " & netsh advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=UDP localport=47000-47002 remoteip=localsubnet profile=any" +
                    " & netsh advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" protocol=UDP remoteip=localsubnet profile=any" +
                    " & netsh advfirewall firewall add rule name=\"{2}\" dir=in action=allow program=\"{1}\" protocol=TCP localport=5000-5999,8200-8299 remoteip=localsubnet profile=any",
                    RuleName, Application.ExecutablePath, TcpRuleName, OldRuleName);
                var psi = new ProcessStartInfo("cmd.exe", args)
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

        public static bool RuleExists()
        {
            try { return QueryRule(RuleName) && QueryRule(TcpRuleName); }
            catch (Exception) { return false; }
        }

        static bool QueryRule(string name)
        {
            var psi = new ProcessStartInfo("netsh", "advfirewall firewall show rule name=\"" + name + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using (var p = Process.Start(psi))
            {
                p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return p.ExitCode == 0;
            }
        }
    }
}
