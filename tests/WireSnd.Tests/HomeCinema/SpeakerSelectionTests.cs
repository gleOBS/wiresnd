using System.Linq;
using WireSnd.Core.HomeCinema;
using Xunit;

namespace WireSnd.Tests.HomeCinema
{
    public class SpeakerSelectionTests
    {
        static OutputDevice Device(string key, int channels, int mask = 0) => new OutputDevice
        {
            Key = key, EndpointId = "endpoint-" + key, Name = "Output", Channels = channels, ReportedMask = mask
        };

        static HardwareProfile Hardware(params OutputDevice[] devices) =>
            new HardwareProfile { CaptureEndpointId = "source", Devices = devices.ToList() };

        [Theory]
        [InlineData("5.0", false)]
        [InlineData("5.0", true)]
        [InlineData("5.1", false)]
        [InlineData("5.1", true)]
        public void FourPlusTwoTargetsOnlyThePickedPhysicalChannel(string room, bool pairFirst)
        {
            var pair = Device("pair", 2);
            var quad = Device("quad", 4);
            var hardware = pairFirst ? Hardware(pair, quad) : Hardware(quad, pair);
            RoomLayout.Assign(hardware, room);
            var profile = Speakers.Build(hardware);
            string before = ProfileJson.Write(profile);
            var map = SpeakerSelection.Build(profile);
            bool split = room == "5.0";
            int device = pairFirst ? 0 : 1;
            int first = map.At(device, 0), second = map.At(device, 1);
            Assert.Equal(room, RoomLayout.Describe(profile));
            Assert.Equal(6, map.Positions.Count);
            Assert.Equal(first, map.Hit("FC", -1, 0, 10, second));
            Assert.Equal(split ? second : first, map.Hit("FC", 0, 0, 10, first));
            Assert.Equal(split ? second : first, map.Hit("FC", 1, 0, 10, first));
            Assert.Equal(split ? -1 : second, map.Hit("LFE", -1, 0, 10, first));
            Assert.Equal(second, map.Move(first, 1));
            Assert.Equal(first, map.Move(second, -1));

            for (int c = 0; c < 2; c++)
            {
                string role = c == 0 || split ? "FC" : "LFE";
                int index = map.Hit(role, c == 0 ? -5 : 5, 0, 10, -1);
                Assert.Equal(map.Find(pair.Key, c), index);
                var picked = map.Positions[index];
                Assert.Equal(role, picked.Role);
                Assert.Equal(split ? 2 : 1, picked.RoleCount);
                Assert.Equal(split ? c : 0, picked.OrdinalInRole);
                var solo = new ChannelTest(profile.Hardware, 48000, device: picked.DeviceIndex, channel: picked.Channel);
                Assert.Equal((device, c), solo.Current);
                var outputs = hardware.Devices.Select(d => new float[d.Channels * 512]).ToArray();
                solo.Fill(outputs, 512);
                Assert.All(outputs[1 - device], sample => Assert.Equal(0f, sample));
                Assert.All(outputs[device].Where((_, i) => i % 2 != c), sample => Assert.Equal(0f, sample));
                Assert.Contains(outputs[device], sample => sample != 0f);
            }
            Assert.Equal(before, ProfileJson.Write(profile));
        }

        [Fact]
        public void LegacyGraphGivesTwoCentersWithoutInferringSidesOrEditingTheProfile()
        {
            var original = DefaultProfiles.OwnerSetup();
            var json = System.Text.Json.Nodes.JsonNode.Parse(ProfileJson.Write(original));
            foreach (var device in json["hardware"]["devices"].AsArray()) device.AsObject().Remove("assignments");
            var profile = ProfileJson.Read(json.ToJsonString()).Profile;
            string before = ProfileJson.Write(profile);
            var map = SpeakerSelection.Build(profile);
            int left = map.Hit("FC", -3, 4, 5, -1);
            int right = map.Hit("FC", 3, -4, 5, left);
            Assert.Equal(4, left);
            Assert.Equal(5, right);
            Assert.Equal(right, map.Hit("FC", 0, -5, 5, left));
            Assert.Equal(-1, map.Hit("FC", 4, 4, 5, left));
            Assert.Equal(-1, map.Hit("FC", 0, 0, 0, left));
            Assert.Equal(-1, map.Hit("FC", int.MinValue, int.MinValue, 5, left));
            Assert.Equal(-1, map.Hit("LFE", 0, 0, 5, right));
            Assert.Equal(before, ProfileJson.Write(profile));
        }

        [Fact]
        public void SelectionFollowsTheProfileKeyAcrossReorderingAndReportsDisappearance()
        {
            var hardware = Hardware(Device("quad", 4), Device("pair", 2));
            RoomLayout.Assign(hardware, "5.0");
            var profile = Speakers.Build(hardware);
            var pair = profile.Hardware.Devices[1];
            pair.Trim(1).Muted = true;
            var old = SpeakerSelection.Build(profile);
            var selected = old.Positions[old.Hit("FC", 1, 0, 5, -1)];
            profile.Hardware.Devices.Reverse();
            pair.EndpointId = "replacement";
            var map = SpeakerSelection.Build(profile);
            int index = map.Find(selected.DeviceKey, selected.Channel);
            Assert.Equal(1, index);
            Assert.Equal(0, map.Positions[index].DeviceIndex);
            Assert.Equal(1, selected.DeviceIndex);
            Assert.Equal(-1, map.Find(pair.EndpointId, 1));
            Assert.Equal(-1, map.Find("PAIR", 1));
            Assert.Equal(-1, map.Find(pair.Key, 2));
            Assert.True(profile.Hardware.Devices[map.Positions[index].DeviceIndex].Trims[selected.Channel].Muted);
            profile.Hardware.Devices.Remove(pair);
            var remaining = SpeakerSelection.Build(profile);
            Assert.Equal(-1, remaining.Find(selected.DeviceKey, selected.Channel));
            Assert.Empty(profile.Hardware.Devices[0].Trims);
        }

        [Fact]
        public void SharedRoleCyclesAcrossDevicesAndSkipsUnassignedSlots()
        {
            var hardware = Hardware(Device("one", 4), Device("two", 1));
            hardware.Devices[0].Assignments.AddRange("FC - FL FC".Split(' '));
            hardware.Devices[1].Assignments.Add("FC");
            var map = SpeakerSelection.Build(Speakers.Build(hardware));
            Assert.Equal(-1, map.At(0, 1));
            Assert.Equal(-1, map.At(-1, -1));
            Assert.Equal(-1, map.Hit("-", 0, 0, 10, 0));
            Assert.Equal(0, map.Hit("FC", 0, 0, 10, 1));
            Assert.Equal(2, map.Hit("FC", 0, 0, 10, 0));
            Assert.Equal(3, map.Hit("FC", 0, 0, 10, 2));
            Assert.Equal(0, map.Hit("FC", 0, 0, 10, 3));
            Assert.Equal(3, map.Positions[2].Channel);
            Assert.Equal(2, map.Positions[3].OrdinalInRole);
            Assert.Equal(3, map.Positions[3].RoleCount);
            Assert.Equal(0, map.Move(-1, 1));
            Assert.Equal(3, map.Move(-1, -1));
            Assert.Equal(0, map.Move(3, 1));
            Assert.Equal(3, map.Move(0, -1));
        }

        [Fact]
        public void RebuildingAfterLegacyRouteEditKeepsPhysicalTargetButChangesRole()
        {
            var profile = DefaultProfiles.OwnerSetup();
            var old = SpeakerSelection.Build(profile);
            var picked = old.Positions[old.At(1, 1)];
            var output = profile.Hardware.Devices[1].OutputId(1);
            profile.Routing.Links.Single(link => link.To == output && link.From == "FC").From = "FR";
            var current = SpeakerSelection.Build(profile);
            var updated = current.Positions[current.Find(picked.DeviceKey, picked.Channel)];
            Assert.Equal("FC", picked.Role);
            Assert.Equal("FR", updated.Role);
            Assert.Equal(1, current.Positions[current.At(1, 0)].RoleCount);
            Assert.Equal(2, updated.RoleCount);
        }

        [Fact]
        public void EmptyProfileHasNoSelection()
        {
            var map = SpeakerSelection.Build(new HomeCinemaProfile());
            Assert.Empty(map.Positions);
            Assert.Equal(-1, map.Find("missing", 0));
            Assert.Equal(-1, map.At(0, 0));
            Assert.Equal(-1, map.Move(-1, 1));
            Assert.Equal(-1, map.Hit("FC", 0, 0, 10, -1));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(12)]
        public void SavedAssignmentsOverrideUnknownOrConflictingMasks(int mask)
        {
            var box = Device("box", 2, mask);
            box.Assignments.Add("FC");
            box.Assignments.Add("FC");
            var profile = Speakers.Build(Hardware(box));
            var original = SpeakerSelection.Build(profile);
            Assert.Equal(1, original.Hit("FC", 1, 0, 5, 0));
            Assert.Equal(-1, original.Hit("LFE", 0, 0, 5, 0));
            profile.Hardware.Devices[0].Assignments[1] = "-";
            var changed = SpeakerSelection.Build(profile);
            Assert.Equal(-1, changed.Find(box.Key, 1));
            Assert.Equal(0, changed.Hit("FC", 1, 0, 5, -1));
            Assert.Equal(1, original.Hit("FC", 1, 0, 5, 0));
        }

        [Theory]
        [InlineData(0x3f, "FL FR FC LFE BL BR")]
        [InlineData(0x60f, "FL FR FC LFE SL SR")]
        public void BothFiveOneMasksKeepTheirPhysicalChannelOrder(int mask, string expected)
        {
            var hardware = Hardware(Device("box", 6, mask));
            RoomLayout.Assign(hardware, "5.1");
            var map = SpeakerSelection.Build(Speakers.Build(hardware));
            Assert.Equal(expected.Split(' '), map.Positions.Select(p => p.Role));
        }

        [Fact]
        public void EveryRoomPreservesPhysicalIndicesAndSingleRoleTargets()
        {
            foreach (string room in RoomLayout.Names)
            {
                var box = Device("box", 8);
                var hardware = Hardware(box);
                RoomLayout.Assign(hardware, room);
                var map = SpeakerSelection.Build(Speakers.Build(hardware));
                int next = 0;
                for (int c = 0; c < box.Channels; c++)
                {
                    string role = box.Assignments[c];
                    int index = role == "-" ? -1 : next++;
                    Assert.Equal(index, map.At(0, c));
                    Assert.Equal(index, map.Find(box.Key, c));
                    Assert.Equal(index, map.Hit(role, 1, 0, 5, -1));
                }
                Assert.Equal(next, map.Positions.Count);
                if (room == "7.1") Assert.Equal(8, next);
            }
        }
    }
}
