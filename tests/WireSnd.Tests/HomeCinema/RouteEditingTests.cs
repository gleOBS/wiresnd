using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class RouteEditingTests
    {
        [Fact]
        public void UserLinksLeaveOutBassManagementAndAreCopies()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            Assert.NotEmpty(links);
            Assert.DoesNotContain(links, RouteEditing.IsManaged);
            Assert.Contains(p.Routing.Links, RouteEditing.IsManaged);
            links[0].GainDb = -20;
            Assert.NotEqual(-20, p.Routing.Links.First(l => l.Id == links[0].Id).GainDb);
            Assert.Contains("FC", RouteEditing.Sources(p.Routing));
            Assert.DoesNotContain("tv:0", RouteEditing.Sources(p.Routing));
            Assert.Contains("tv:0", RouteEditing.Targets(p.Routing));
            Assert.DoesNotContain("FC", RouteEditing.Targets(p.Routing));
        }

        [Fact]
        public void RebuildKeepsBassManagementGivesIdsAndNeverTouchesTheOriginal()
        {
            var p = DefaultProfiles.OwnerSetup();
            int before = p.Routing.Links.Count;
            var links = RouteEditing.UserLinks(p.Routing);
            links.Add(new RouteLink { From = "FC", To = "rl:0", GainDb = -12 });
            links.Add(new RouteLink { Id = links[0].Id, From = "FC", To = "rl:1", GainDb = -12 });   // repeated id
            var g = RouteEditing.Rebuild(p.Routing, links, p.Bass, 48000, out var v);
            Assert.True(v.Ok, v.ToString());
            Assert.NotNull(g);
            Assert.Equal(before, p.Routing.Links.Count);
            Assert.Equal(g.Links.Count, g.Links.Select(l => l.Id).Distinct().Count());
            Assert.Contains(g.Links, RouteEditing.IsManaged);
            Assert.Equal(2, g.Links.Count(l => l.From == "FC" && l.To.StartsWith("rl:", System.StringComparison.Ordinal)));
        }

        [Fact]
        public void ACycleIsRefusedWithAnError()
        {
            var p = DefaultProfiles.OwnerSetup();
            var links = RouteEditing.UserLinks(p.Routing);
            links.Add(new RouteLink { From = "BASS", To = "BASS" });
            var g = RouteEditing.Rebuild(p.Routing, links, p.Bass, 48000, out var v);
            Assert.Null(g);
            Assert.NotEmpty(v.Errors);
        }
    }
}
