using System.Text;
using WireSnd.App.WinForms;
using Xunit;

namespace WireSnd.Tests
{
    public class FirewallPolicyTests
    {
        const string Exe = @"C:\Users\Иван\Apps\WireSnd.exe";
        const string Moved = @"D:\WireSnd\WireSnd.exe";

        static string English(string program) =>
            "\r\nRule Name:                            WireSnd UDP (local subnet)\r\n" +
            "----------------------------------------------------------------------\r\n" +
            "Enabled:                              Yes\r\nDirection:                            In\r\n" +
            "Program:                              " + program + "\r\nProtocol:                             UDP\r\nOk.\r\n";

        static string Russian(string program) =>
            "\r\nИмя правила:                          WireSnd UDP (local subnet)\r\n" +
            "----------------------------------------------------------------------\r\n" +
            "Включено:                             Да\r\nНаправление:                          Входящие\r\n" +
            "Программа:                            " + program + "\r\nПротокол:                             UDP\r\nОК.\r\n";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RulesAreCurrentOnlyWhenTheyNameThisPath(bool russian)
        {
            string here = russian ? Russian(Exe.ToUpperInvariant()) : English(Exe);
            string there = russian ? Russian(Moved) : English(Moved);
            Assert.Equal(FirewallState.Current, FirewallPolicy.State(here, here, Exe, Encoding.UTF8));
            Assert.Equal(FirewallState.OtherPath, FirewallPolicy.State(there, there, Exe, Encoding.UTF8));
            Assert.Equal(FirewallState.OtherPath, FirewallPolicy.State(here, there, Exe, Encoding.UTF8));
            Assert.Equal(FirewallState.Missing, FirewallPolicy.State(here, null, Exe, Encoding.UTF8));
            Assert.Equal(FirewallState.Missing, FirewallPolicy.State(null, null, Exe, Encoding.UTF8));
        }

        [Fact]
        public void PathOutsideTheCodePageFallsBackToTheNames()
        {
            var garbled = English(@"C:\Users\????\Apps\WireSnd.exe");
            Assert.Equal(FirewallState.Current, FirewallPolicy.State(garbled, garbled, Exe, Encoding.ASCII));
            Assert.Equal(FirewallState.Missing, FirewallPolicy.State(garbled, null, Exe, Encoding.ASCII));
        }

        [Theory]
        [InlineData(false, "", FirewallState.Missing, true)]
        [InlineData(false, "", FirewallState.OtherPath, true)]
        [InlineData(false, "", FirewallState.Current, false)]
        [InlineData(true, "", FirewallState.Missing, false)]
        [InlineData(true, "", FirewallState.OtherPath, true)]
        [InlineData(true, Moved, FirewallState.OtherPath, true)]
        [InlineData(true, Exe, FirewallState.OtherPath, false)]
        [InlineData(true, Moved, FirewallState.Missing, false)]
        public void PromptComesOnceForEachNewPath(bool asked, string askedPath, object state, bool expected) =>
            Assert.Equal(expected, FirewallPolicy.ShouldAsk(asked, askedPath, Exe, (FirewallState)state));

        [Theory]
        [InlineData(@"C:\A & B ^ (x)\WireSnd.exe", true)]
        [InlineData(@"C:\100%\WireSnd.exe", true)]
        [InlineData(@"C:\%TEMP%\WireSnd.exe", false)]
        [InlineData("C:\\a\" & calc\\WireSnd.exe", false)]
        public void OnlyPathsThatCmdKeepsAreUsed(string path, bool expected) =>
            Assert.Equal(expected, FirewallPolicy.CanPassToCmd(path));

        [Fact]
        public void CommandDeletesBeforeItAddsAndQuotesThePath()
        {
            const string path = @"C:\A & B\WireSnd.exe";
            string command = FirewallPolicy.RulesCommand(path, "udp", "tcp", "old");
            Assert.Contains("program=\"" + path + "\"", command);
            Assert.True(command.LastIndexOf("delete rule", System.StringComparison.Ordinal)
                < command.IndexOf("add rule", System.StringComparison.Ordinal));
            foreach (var name in new[] { "udp", "tcp", "old" }) Assert.Contains("delete rule name=\"" + name + "\"", command);
        }
    }
}
