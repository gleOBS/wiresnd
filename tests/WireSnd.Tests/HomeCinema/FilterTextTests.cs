using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class FilterTextTests
    {
        [Theory]
        [InlineData("peq 1000 -3 1.4")]
        [InlineData("ls 100 3 0.707")]
        [InlineData("hs 8000 -2 0.707")]
        [InlineData("ap 1000 0.707")]
        [InlineData("lp 120 lr4")]
        [InlineData("hp 80 bw2")]
        [InlineData("hp 30 be3")]
        [InlineData("lp 2000 q0.9")]
        [InlineData("bp 200 2000 lr4")]
        [InlineData("bs 200 2000 bw2")]
        [InlineData("notch 1000 4")]
        [InlineData("!peq 60 4 2")]
        public void EveryFormRoundTrips(string text)
        {
            var errors = new List<string>();
            var f = FilterText.Parse(text, errors);
            Assert.Empty(errors);
            Assert.Single(f);
            Assert.Equal(text, FilterText.Format(f));
            Assert.Empty(f[0].Validate(48000));
        }

        [Fact]
        public void DefaultsListsAndErrors()
        {
            var errors = new List<string>();
            var f = FilterText.Parse("hp 80; peq 1000 -3; foo 1; lp; peq 50 2 1 lr4 x", errors);
            Assert.Equal(2, f.Count);
            Assert.Equal(FilterFamily.LinkwitzRiley, f[0].Family);
            Assert.Equal(4, f[0].Order);
            Assert.Equal(1, f[1].Q);
            Assert.Equal(3, errors.Count);
            Assert.Empty(FilterText.Parse("  ", errors));
        }

        [Fact]
        public void HistoryUndoesAndRedoes()
        {
            var p = DefaultProfiles.OwnerSetup();
            var h = new RouteHistory(3);
            Assert.False(h.CanUndo);
            h.Push(p.Routing, p.Bass);
            var g2 = p.Routing.Clone(); g2.Links[0].GainDb = -5;
            h.Push(g2, p.Bass);
            var g3 = p.Routing.Clone(); g3.Links[0].GainDb = -9;
            h.Push(g3, p.Bass);
            Assert.Equal(-5, h.Undo().Graph.Links[0].GainDb);
            Assert.Equal(0, h.Undo().Graph.Links[0].GainDb);
            Assert.False(h.CanUndo);
            Assert.Equal(-5, h.Redo().Graph.Links[0].GainDb);
            var g4 = p.Routing.Clone(); g4.Links[0].GainDb = -1;
            h.Push(g4, p.Bass);
            Assert.False(h.CanRedo);
            h.Push(p.Routing, p.Bass);   // capacity 3 drops the oldest
            Assert.True(h.CanUndo);
            h.Undo(); h.Undo();
            Assert.False(h.CanUndo);
        }

        [Fact]
        public void ResponseCurveShowsTheCentreOnTheTvAndNothingElsewhere()
        {
            var p = DefaultProfiles.OwnerSetup();
            var (hz, db) = RouteEditing.ResponseCurve(p.Routing, "FC", "tv:0", 48000);
            Assert.Equal(200, hz.Length);
            int k1 = System.Array.FindIndex(hz, x => x > 1000);
            Assert.InRange(db[k1], -4, -2);   // −3 dB per TV side
            var (_, none) = RouteEditing.ResponseCurve(p.Routing, "FC", "rl:2", 48000);
            Assert.All(none, v => Assert.Equal(-120, v));
        }

        [Theory]
        [InlineData("!")]
        [InlineData("!   ")]
        [InlineData("hp 80 100")]
        [InlineData("peq 1000 -3 lr4")]
        [InlineData("bs 200 2000 q1")]
        [InlineData("bp 200 2000 q1")]
        [InlineData("ap NaN")]
        [InlineData("hp 80 q1e900")]
        public void IncompleteOrAmbiguousFilterIsReportedWithoutLosingAdjacentEntries(string bad)
        {
            var errors = new List<string>();
            var filters = FilterText.Parse("hp 30; " + bad + "; lp 200", errors);
            Assert.Single(errors);
            Assert.Equal(2, filters.Count);
        }

        [Theory]
        [InlineData("flat")]
        [InlineData("!flat")]
        [InlineData("peq 1200.123456 -3.0103 0.7071067811865476")]
        [InlineData("bp 810.01234 q1.00002")]
        public void FilterEditorPreservesFullRangeAndPreciseValues(string text)
        {
            var errors = new List<string>();
            var filters = FilterText.Parse(text, errors);
            Assert.Empty(errors);
            Assert.Equal(text, FilterText.Format(filters));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RejectedHistoryStepCanBeRetriedWithoutChangingTheSavedGraph(bool undo)
        {
            var p = DefaultProfiles.OwnerSetup();
            var history = new RouteHistory();
            p.Routing.Links[0].GainDb = -2;
            history.Push(p.Routing, p.Bass);
            p.Routing.Links[0].GainDb = -5;
            history.Push(p.Routing, p.Bass);
            if (!undo) history.Undo();
            Assert.Equal("rejected", history.ApplyStep(undo, (g, bass) =>
            {
                g.Links.Clear();
                bass.Destinations.Clear();
                return "rejected";
            }));
            Assert.Equal(undo, history.CanUndo);
            Assert.Equal(!undo, history.CanRedo);
            Assert.Null(history.ApplyStep(undo, (g, bass) =>
            {
                Assert.Equal(undo ? -2 : -5, g.Links[0].GainDb);
                Assert.NotEmpty(bass.Destinations);
                return null;
            }));
            Assert.Equal(!undo, history.CanUndo);
            Assert.Equal(undo, history.CanRedo);
        }
    }
}
