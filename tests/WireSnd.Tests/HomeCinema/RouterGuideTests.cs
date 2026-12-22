using System.Collections.Generic;
using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    /// <summary>The examples of docs/home-cinema/FREQUENCY-ROUTER.md, checked against the real router.</summary>
    public class RouterGuideTests
    {
        static double Db(RouteGraph g, string i, string o, double hz) =>
            20 * System.Math.Log10(System.Math.Max(1e-9, g.Response(i, o, hz, 48000).Magnitude));

        static RouteGraph Build(HomeCinemaProfile p, List<RouteLink> links, BassManagementSettings bass)
        {
            var g = RouteEditing.Rebuild(p.Routing, links, bass, 48000, out var v);
            Assert.True(g != null, string.Join("; ", v.Errors));
            return g;
        }

        static RouteLink Link(string from, LinkAction a, string to, double lo, double hi, double gain, string filters)
        {
            var e = new List<string>();
            var l = new RouteLink { From = from, Action = a, To = to, BandLowHz = lo, BandHighHz = hi, GainDb = gain, Filters = FilterText.Parse(filters, e) };
            Assert.Empty(e);
            return l;
        }

        [Fact]
        public void Example1_CentreBassGoesToTheLogitechWhenTheCentreIsSmall()
        {
            var p = DefaultProfiles.OwnerSetup();
            var bass = p.Bass.Clone();
            bass.SmallChannels = new List<string> { "FC" };
            var g = Build(p, RouteEditing.UserLinks(p.Routing), bass);
            Assert.True(Db(g, "FC", "tv:0", 40) < -20);
            Assert.True(Db(g, "FC", "rl:0", 40) > -15);
            Assert.InRange(Db(g, "FC", "tv:0", 2000), -4, -2);
        }

        [Fact]
        public void Example2_SomeCentreInTheFrontsAboveTheTvBass()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            links.Add(Link("FC", LinkAction.Send, "rl:0", 0, 0, -9, "hp 200 lr4"));
            links.Add(Link("FC", LinkAction.Send, "rl:1", 0, 0, -9, "hp 200 lr4"));
            var g = Build(p, links, p.Bass);
            Assert.InRange(Db(g, "FC", "rl:0", 2000), -10, -8);
            Assert.True(Db(g, "FC", "rl:0", 50) < -30);
        }

        [Fact]
        public void Example3_SuppressCutsABandOfOneChannel()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            links.Add(Link("SL", LinkAction.Suppress, null, 0, 100, 0, ""));
            var g = Build(p, links, p.Bass);
            Assert.True(Db(g, "SL", "rl:2", 30) < -20);
            Assert.True(Db(g, "SL", "rl:2", 1000) > -1);
        }

        [Fact]
        public void Example4_EqOnTheTvLinks()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            foreach (var l in links.Where(l => l.From == "FC" && l.To.StartsWith("tv:", System.StringComparison.Ordinal)))
                l.Filters = FilterText.Parse("peq 3000 -3 1.4; hs 8000 -2", null);
            var g = Build(p, links, p.Bass);
            Assert.InRange(Db(g, "FC", "tv:0", 3000), -6.5, -5.5);
        }

        [Fact]
        public void Example5_RedirectMovesTheCentreLowMidsToTheLeftFront()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            links.Add(Link("FC", LinkAction.Redirect, "rl:0", 0, 250, -3, ""));
            var g = Build(p, links, p.Bass);
            Assert.True(Db(g, "FC", "tv:0", 60) < -20);
            Assert.InRange(Db(g, "FC", "rl:0", 60), -4.5, -1.5);
            Assert.InRange(Db(g, "FC", "tv:0", 3000), -4, -2);
        }
    }
}
