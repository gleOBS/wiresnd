using WireSnd.App.WinForms;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class CinemaRefreshTests
    {
        [Fact]
        public void ReopeningSetupCannotExtendPairedEditsToANewSpeaker()
        {
            var profile = DefaultProfiles.OwnerSetup();
            var tv = profile.Hardware.Devices[1];
            tv.Channels = 3;
            tv.Assignments = ["FC", "FC", "-"];
            var original = SpeakerSelection.Build(profile);
            var primary = original.Positions[original.Find(tv.Key, 0)];
            var choice = new CinemaChannelChoice();
            profile.Hardware.Devices.Reverse();
            choice.Restore(SpeakerSelection.Build(profile), primary, 1);
            Assert.Equal(0, choice.Index);
            Assert.True(choice.Both);

            tv.Assignments = ["FC", "-", "FC"];
            choice.Restore(SpeakerSelection.Build(profile), primary, 1);
            Assert.Equal(0, choice.Index);
            Assert.False(choice.Both);
            tv.Assignments = ["-", "FC", "FC"];
            choice.Restore(SpeakerSelection.Build(profile), primary, 1);
            Assert.Equal(-1, choice.Index);
            Assert.False(choice.Both);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BrowsingChannelsKeepsThePairUntilCommit(bool commit)
        {
            var choice = new CinemaChannelChoice();
            Assert.True(choice.Select(4, true));
            for (int tick = 0; tick < 40; tick++)
            {
                Assert.False(choice.Select(tick % 6, false, preview: true));
                Assert.Equal(4, choice.Index);
                Assert.True(choice.Both);
            }
            if (commit) Assert.True(choice.Select(5, false));
            Assert.Equal(commit ? 5 : 4, choice.Index);
            Assert.Equal(!commit, choice.Both);
            Assert.False(choice.Select(choice.Index, choice.Both));
            Assert.True(choice.Select(4, false)); // closed-list keyboard or a single half on the map
            Assert.False(choice.Both);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CancelOrCommitOnlyShowsLatestHintAfterReopening(bool commit)
        {
            var state = new CinemaRefresh();
            int poll = state.Revision;
            for (int tick = 0; tick < 40; tick++)
            {
                if (tick % 6 == 0) state.Publish(poll, tick.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Assert.Null(state.Take(true));
            }
            // A committed preset restarts the session. Escape leaves the existing poll valid.
            if (commit) state.Reset();
            Assert.Null(state.Take(true));
            Assert.Equal(commit ? null : "36", state.Take(false));
            Assert.Null(state.Take(false));
            state.Publish(state.Revision, "current");
            state.Reset();
            state.Publish(state.Revision, "new page");
            state.Publish(poll, "late");
            Assert.Equal("new page", state.Take(false));
            Assert.Null(state.Take(false));
        }

        [Theory]
        [InlineData(614)]
        [InlineData(615)]
        [InlineData(616)]
        public void ScrollbarCannotSwitchTheMapBetweenRows(int width)
        {
            Assert.Equal(width, CinemaRefresh.AvailableWidth(width + 17, false, 17));
            Assert.Equal(width, CinemaRefresh.AvailableWidth(width, true, 17));
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, false)]
        [InlineData(true, true, false)]
        public void OnlyForegroundStartLocksControls(bool starting, bool waiting, bool busy)
        {
            Assert.Equal(busy, CinemaRefresh.Busy(starting, waiting));
        }
    }
}
