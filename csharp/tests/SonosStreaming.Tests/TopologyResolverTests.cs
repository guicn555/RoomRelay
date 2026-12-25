using SonosStreaming.Core.Network;
using FluentAssertions;
using Xunit;
using System.Net;

namespace SonosStreaming.Tests;

public class TopologyResolverTests
{
    [Fact]
    public void PartialDiscovery_UsesHouseholdRoomsAndFoldsNestedSatellitesIntoTheirCoordinator()
    {
        var devices = new List<SonosDevice>
        {
            new("Sub Mini", IPAddress.Parse("192.168.1.12"), 1400, "uuid:RINCON_SUB"),
            new("Right", IPAddress.Parse("192.168.1.13"), 1400, "uuid:RINCON_RIGHT"),
        };
        var xml = """
            <ZoneGroups>
              <ZoneGroup Coordinator="RINCON_ARC">
                <ZoneGroupMember UUID="RINCON_ARC" ZoneName="Media Room" Location="http://192.168.1.10:1400/xml/device_description.xml">
                  <Satellite UUID="RINCON_REAR" ZoneName="Surround"/>
                </ZoneGroupMember>
              </ZoneGroup>
              <ZoneGroup Coordinator="RINCON_BEAM">
                <ZoneGroupMember UUID="RINCON_BEAM" ZoneName="Living Room" Location="http://192.168.1.11:1400/xml/device_description.xml">
                  <Satellite UUID="RINCON_SUB" Invisible="1" ZoneName="Sub Mini"/>
                </ZoneGroupMember>
              </ZoneGroup>
              <ZoneGroup Coordinator="RINCON_LEFT">
                <ZoneGroupMember UUID="RINCON_LEFT" ZoneName="Office" Location="http://192.168.1.14:1400/xml/device_description.xml"/>
                <ZoneGroupMember UUID="RINCON_RIGHT" Invisible="1" ZoneName="Right"/>
              </ZoneGroup>
            </ZoneGroups>
            """;

        var escaped = System.Security.SecurityElement.Escape(xml)!;
        var rooms = TopologyResolver.ResolveDevicesFromTopologies(devices, [escaped, escaped]);
        rooms.Select(d => d.FriendlyName).Should().Equal("Living Room", "Office", "Media Room");
        rooms[0].Ip.Should().Be(IPAddress.Parse("192.168.1.11"));
        rooms[2].Udn.Should().Be("uuid:RINCON_ARC");

        // Adding the satellite manually must select its coordinator, even
        // when an unrelated room is first in the topology response.
        var manual = TopologyResolver.ResolveDevicesFromTopologies([devices[0]], [xml]);
        manual.First().Udn.Should().Be("uuid:RINCON_BEAM");
    }

    [Fact]
    public void AdditionalRooms_RequireMatchingHouseholdAndUsableCoordinatorLocation()
    {
        var device = new SonosDevice("Office", IPAddress.Loopback, 1400, "uuid:RINCON_A");
        var unrelated = """<ZoneGroup Coordinator="B"><ZoneGroupMember UUID="B" Location="http://192.168.1.5:1400/"/></ZoneGroup>""";
        var known = """<ZoneGroup Coordinator="RINCON_A"><ZoneGroupMember UUID="RINCON_A" ZoneName="Office"/></ZoneGroup>""";
        var incomplete = """<ZoneGroup Coordinator="C"><ZoneGroupMember UUID="C" ZoneName="Unknown"/></ZoneGroup>""";
        var room = TopologyResolver.ResolveDevicesFromTopologies([device], [unrelated, known + incomplete])
            .Should().ContainSingle().Which;
        (room.Udn, room.Ip, room.Port, room.FriendlyName).Should()
            .Be((device.Udn, device.Ip, device.Port, device.FriendlyName));
        room.MatchesPlaybackGroup(device).Should().BeFalse("a raw discovery result has no verified membership");
    }

    [Fact]
    public void MatchesPlaybackGroup_RejectsChangedMembersEvenWhenLabelIsUnchanged()
    {
        var device = new SonosDevice("Office", IPAddress.Loopback, 1400, "uuid:A");
        SonosDevice Resolve(string lastMember) => TopologyResolver.ResolveDevicesFromTopologies([device], [ $"""
            <ZoneGroup Coordinator="A">
              <ZoneGroupMember UUID="A" ZoneName="Office"/>
              <ZoneGroupMember UUID="B" ZoneName="Kitchen"/>
              <ZoneGroupMember UUID="C" ZoneName="Bedroom"/>
              <ZoneGroupMember UUID="{lastMember}" ZoneName="{lastMember}"/>
            </ZoneGroup>
            """ ]).Single();

        var original = Resolve("D");
        var changed = Resolve("E");
        changed.FriendlyName.Should().Be(original.FriendlyName);
        original.MatchesPlaybackGroup(Resolve("D")).Should().BeTrue();
        original.MatchesPlaybackGroup(changed).Should().BeFalse();
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("""<ZoneGroupMember UUID="B" ZoneName="Office" Invisible="1"/>""", true)]
    [InlineData("""<ZoneGroupMember UUID="B" ZoneName="Kitchen"/>""", false)]
    [InlineData("""<ZoneGroupMember UUID="B"/>""", false)]
    public void MatchesPlaybackGroup_RoomFoundWithoutTopology_AcceptsOnlyAnUngroupedRoom(string otherMember, bool expected)
    {
        var selected = new SonosDevice("Office", IPAddress.Loopback, 1400, "uuid:A");
        var current = TopologyResolver.ResolveDevicesFromTopologies([selected], [ $"""
            <ZoneGroup Coordinator="A"><ZoneGroupMember UUID="A" ZoneName="Office"/>{otherMember}</ZoneGroup>
            """ ]).Single();

        selected.MatchesPlaybackGroup(current).Should().Be(expected);
        selected.MatchesPlaybackGroup(selected).Should().BeFalse("topology did not confirm the room");
    }

    [Fact]
    public void MatchesPlaybackGroup_IgnoresLabelDifferencesFromUnnamedMembers()
    {
        const string topology = """
            <ZoneGroup Coordinator="A"><ZoneGroupMember UUID="A" ZoneName="Office"/><ZoneGroupMember UUID="B"/></ZoneGroup>
            """;
        var office = new SonosDevice("Office", IPAddress.Loopback, 1400, "uuid:A");
        var kitchen = new SonosDevice("Kitchen - Sonos One", IPAddress.Loopback, 1401, "uuid:B");

        var fromScan = TopologyResolver.ResolveDevicesFromTopologies([office, kitchen], [topology]).Single();
        var fromLookup = TopologyResolver.ResolveDevicesFromTopologies([office], [topology]).Single();

        fromScan.FriendlyName.Should().NotBe(fromLookup.FriendlyName);
        fromScan.MatchesPlaybackGroup(fromLookup).Should().BeTrue();
    }

    [Fact]
    public void ExtractZoneNames_EmptyInput_ReturnsEmpty()
    {
        var result = TopologyResolver.ExtractZoneNames("");
        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractZoneNames_SingleMember_ExtractsName()
    {
        var xml = "<root><device><ZoneGroupMember UUID=\"RINCON_ABC\" ZoneName=\"Kitchen\"></ZoneGroupMember></device></root>";
        var result = TopologyResolver.ExtractZoneNames(xml);
        result.Should().ContainKey("RINCON_ABC").WhoseValue.Should().Be("Kitchen");
    }

    [Fact]
    public void ExtractZoneNames_EscapedEntities_DecodesCorrectly()
    {
        var xml = "&lt;ZoneGroupMember UUID=\"RINCON_XYZ\" ZoneName=\"Living Room\"&gt;";
        var result = TopologyResolver.ExtractZoneNames(xml);
        result.Should().ContainKey("RINCON_XYZ").WhoseValue.Should().Be("Living Room");
    }

    [Fact]
    public void ExtractCoordinatorUuids_Empty_ReturnsEmpty()
    {
        var result = TopologyResolver.ExtractCoordinatorUuids("");
        result.Should().BeEmpty();
    }

    [Fact]
    public void ExtractCoordinatorUuids_MultipleGroups_ReturnsOnlyCoordinators()
    {
        var xml = """<ZoneGroup Coordinator="RINCON_AAA" ID="RINCON_AAA:1"><ZoneGroupMember UUID="RINCON_AAA"/><ZoneGroupMember UUID="RINCON_BBB"/></ZoneGroup><ZoneGroup Coordinator="RINCON_CCC" ID="RINCON_CCC:2"><ZoneGroupMember UUID="RINCON_CCC"/></ZoneGroup>""";
        var result = TopologyResolver.ExtractCoordinatorUuids(xml);
        result.Should().Contain("RINCON_AAA");
        result.Should().Contain("RINCON_CCC");
        result.Should().NotContain("RINCON_BBB");
    }

    [Fact]
    public void ExtractZoneGroups_MultipleGroups_ExtractsMembersAndNames()
    {
        var xml = """<ZoneGroups><ZoneGroup Coordinator="RINCON_A" ID="RINCON_A:1"><ZoneGroupMember UUID="RINCON_A" ZoneName="Living Room" Location="http://192.168.1.10:1400/xml/device_description.xml"/><ZoneGroupMember UUID="RINCON_B" ZoneName="Kitchen" Location="http://192.168.1.11:1400/xml/device_description.xml"/></ZoneGroup><ZoneGroup Coordinator="RINCON_C" ID="RINCON_C:2"><ZoneGroupMember UUID="RINCON_C" ZoneName="Office"/></ZoneGroup></ZoneGroups>""";

        var groups = TopologyResolver.ExtractZoneGroups(xml);

        groups.Should().HaveCount(2);
        groups[0].CoordinatorUuid.Should().Be("RINCON_A");
        groups[0].Members.Select(m => m.ZoneName).Should().Equal("Living Room", "Kitchen");
    }

    [Fact]
    public void ResolveDevicesFromTopologies_UnionsMixedHouseholds()
    {
        var devices = new List<SonosDevice>
        {
            new("S1 Living Room", IPAddress.Parse("192.168.1.10"), 1400, "uuid:RINCON_S1A"),
            new("S2 Office", IPAddress.Parse("192.168.1.20"), 1400, "uuid:RINCON_S2A"),
        };
        var s1 = """<ZoneGroups><ZoneGroup Coordinator="RINCON_S1A"><ZoneGroupMember UUID="RINCON_S1A" ZoneName="Living Room"/></ZoneGroup></ZoneGroups>""";
        var s2 = """<ZoneGroups><ZoneGroup Coordinator="RINCON_S2A"><ZoneGroupMember UUID="RINCON_S2A" ZoneName="Office"/></ZoneGroup></ZoneGroups>""";

        var resolved = TopologyResolver.ResolveDevicesFromTopologies(devices, [s1, s2]);

        resolved.Should().HaveCount(2);
        resolved.Select(d => d.FriendlyName).Should().BeEquivalentTo("Living Room", "Office");
    }

    [Fact]
    public void ResolveDevicesFromTopologies_CollapsesGroupToCoordinatorLabel()
    {
        var devices = new List<SonosDevice>
        {
            new("Living Room raw", IPAddress.Parse("192.168.1.10"), 1400, "uuid:RINCON_A"),
            new("Kitchen raw", IPAddress.Parse("192.168.1.11"), 1400, "uuid:RINCON_B"),
        };
        var xml = """<ZoneGroups><ZoneGroup Coordinator="RINCON_A"><ZoneGroupMember UUID="RINCON_A" ZoneName="Living Room"/><ZoneGroupMember UUID="RINCON_B" ZoneName="Kitchen"/></ZoneGroup></ZoneGroups>""";

        var resolved = TopologyResolver.ResolveDevicesFromTopologies(devices, [xml]);

        resolved.Should().ContainSingle();
        resolved[0].Udn.Should().Be("uuid:RINCON_A");
        resolved[0].Ip.Should().Be(IPAddress.Parse("192.168.1.10"));
        resolved[0].FriendlyName.Should().Be("Living Room + Kitchen");
    }

    [Fact]
    public void ResolveDevicesFromTopologies_PreservesUnknownDevice()
    {
        var devices = new List<SonosDevice>
        {
            new("Known", IPAddress.Parse("192.168.1.10"), 1400, "uuid:RINCON_A"),
            new("Manual", IPAddress.Parse("192.168.1.99"), 1400, "uuid:RINCON_MANUAL"),
        };
        var xml = """<ZoneGroups><ZoneGroup Coordinator="RINCON_A"><ZoneGroupMember UUID="RINCON_A" ZoneName="Known"/></ZoneGroup></ZoneGroups>""";

        var resolved = TopologyResolver.ResolveDevicesFromTopologies(devices, [xml]);

        resolved.Select(d => d.Udn).Should().Contain(["uuid:RINCON_A", "uuid:RINCON_MANUAL"]);
    }

    [Fact]
    public void StripUuidPrefix_WithPrefix_RemovesIt()
    {
        TopologyResolver.StripUuidPrefix("uuid:RINCON_ABC").Should().Be("RINCON_ABC");
    }

    [Fact]
    public void StripUuidPrefix_WithoutPrefix_ReturnsAsIs()
    {
        TopologyResolver.StripUuidPrefix("RINCON_ABC").Should().Be("RINCON_ABC");
    }

    [Fact]
    public void BuildZoneGroupTopologyControlUrl_WithIPv6_BracketsHost()
    {
        var device = new SonosDevice("Office", IPAddress.Parse("fe80::1"), 1400, "uuid:RINCON_ABC");

        TopologyResolver.BuildZoneGroupTopologyControlUrl(device)
            .Should().Be("http://[fe80::1]:1400/ZoneGroupTopology/Control");
    }
}
