using System;
using WireSnd.Core;
using Xunit;

namespace WireSnd.Tests
{
    public class JournalTests
    {
        [Fact]
        public void SearchDoesNotDestroyHistoryAndDiagnosticsExcludePrivateText()
        {
            var history = new JournalHistory();
            history.Add("private name");
            history.Add("! private failure");
            Assert.Single(history.Filter("PRIVATE", true));
            Assert.Equal(2, System.Linq.Enumerable.Count(history.Filter("", false)));
            string report = history.Diagnostics(new Version(1, 2), true, 3, null, null);
            Assert.DoesNotContain("private", report);
            Assert.Contains("Errors=1", report);
            Assert.True(history.Add(new string('x', 200000)));
            Assert.Equal(0, history.Errors);
            history.Clear();
            Assert.Empty(history.Filter("", false));
        }
    }
}
