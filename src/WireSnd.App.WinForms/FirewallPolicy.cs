using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WireSnd.App.WinForms
{
    enum FirewallState { Current, Missing, OtherPath }

    /// <summary>The decisions about the firewall rules, apart from netsh and the UAC prompt.</summary>
    static class FirewallPolicy
    {
        /// <param name="udp">output of "show rule ... verbose"; null = there is no such rule</param>
        /// <param name="tcp">the same for the TCP rule</param>
        public static FirewallState State(string udp, string tcp, string exePath, Encoding outputEncoding)
        {
            // a path that the netsh code page cannot show is never found in its output: the names have to do
            if (CanRepresent(outputEncoding, exePath)
                && ((udp != null && !Mentions(udp, exePath)) || (tcp != null && !Mentions(tcp, exePath))))
                return FirewallState.OtherPath;
            return udp != null && tcp != null ? FirewallState.Current : FirewallState.Missing;
        }

        // the labels of netsh are localized, the path is not
        static bool Mentions(string output, string exePath) =>
            Regex.IsMatch(output, Regex.Escape(exePath), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static bool CanRepresent(Encoding encoding, string text) => encoding.GetString(encoding.GetBytes(text)) == text;

        /// <summary>Ask once ever; after that only once for each new path that the existing rules do not match.</summary>
        public static bool ShouldAsk(bool asked, string askedPath, string exePath, FirewallState state)
        {
            if (state == FirewallState.Current) return false;
            if (!asked) return true;
            return state == FirewallState.OtherPath && !string.Equals(askedPath, exePath, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Inside quotes cmd.exe keeps &amp; and ^ as they are, but still expands %name%, and nothing escapes that on a
        /// command line; a folder name cannot hold a quote.
        /// </summary>
        public static bool CanPassToCmd(string exePath) =>
            exePath.Count(c => c == '%') < 2 && !exePath.Any(c => c == '"' || char.IsControl(c));

        /// <summary>Arguments of cmd.exe: delete by name (no duplicates, no rules for an old path), then add.</summary>
        public static string RulesCommand(string exePath, string udpName, string tcpName, string oldName) =>
            string.Format(CultureInfo.InvariantCulture,
                "/d /v:off /c netsh advfirewall firewall delete rule name=\"{3}\"" +
                " & netsh advfirewall firewall delete rule name=\"{0}\"" +
                " & netsh advfirewall firewall delete rule name=\"{2}\"" +
                " & netsh advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=UDP localport=47000-47002 remoteip=localsubnet profile=any" +
                " & netsh advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" protocol=UDP remoteip=localsubnet profile=any" +
                " & netsh advfirewall firewall add rule name=\"{2}\" dir=in action=allow program=\"{1}\" protocol=TCP localport=5000-5999,8200-8299 remoteip=localsubnet profile=any",
                udpName, exePath, tcpName, oldName);
    }
}
