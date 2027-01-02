using System.Collections.ObjectModel;
using Sparkie.App.ViewModels;
using Sparkie.Core.Devices;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class RoomGroupSyncTests
{
    private static DeviceViewModel MakeDevice(string id, string room = "", bool enabled = true, string address = "") =>
        new(
            new DeviceConfig
            {
                Id = id,
                Name = id,
                Room = room,
                Enabled = enabled,
                Address = address,
            },
            static _ => { });

    [Fact]
    public void BuildGroups_trims_groups_case_insensitively_sorts_named_rooms_and_appends_ungrouped()
    {
        var wallA = MakeDevice("wall-a", "  Wall  ");
        var wallB = MakeDevice("wall-b", "wall");
        var desk = MakeDevice("desk-a", "Desk");
        var untagged = MakeDevice("lamp", "   ");

        var groups = RoomGroupSync.BuildGroups([wallA, untagged, desk, wallB]);

        Assert.Equal(3, groups.Count);
        Assert.Equal("Desk", groups[0].Key);
        Assert.Equal("Desk", groups[0].Name);
        Assert.False(groups[0].IsUngrouped);
        Assert.Equal([desk], groups[0].Devices);

        Assert.Equal("Wall", groups[1].Key);
        Assert.Equal("Wall", groups[1].Name);
        Assert.False(groups[1].IsUngrouped);
        Assert.Equal([wallA, wallB], groups[1].Devices);

        Assert.Equal(string.Empty, groups[2].Key);
        Assert.Equal(DeviceRoomGroupViewModel.UngroupedName, groups[2].Name);
        Assert.True(groups[2].IsUngrouped);
        Assert.Equal([untagged], groups[2].Devices);
    }

    [Fact]
    public void Sync_with_matching_groups_preserves_instances_and_refreshes_states()
    {
        var deskA = MakeDevice("desk-a", "Desk", enabled: true);
        var deskB = MakeDevice("desk-b", "Desk", enabled: true);
        var target = new ObservableCollection<DeviceRoomGroupViewModel>();
        Action<DeviceRoomGroupViewModel, bool> setEnabled = static (_, _) => { };

        var initialRebuild = RoomGroupSync.Sync(target, [deskA, deskB], setEnabled);
        Assert.True(initialRebuild);
        var originalGroup = Assert.Single(target);
        Assert.True(originalGroup.IsAllEnabled);
        Assert.Equal("2 lights", originalGroup.CountSummary);
        Assert.Equal("2/2", originalGroup.CompactCount);

        var collectionChanged = false;
        target.CollectionChanged += (_, _) => collectionChanged = true;

        var changedProps = new List<string>();
        originalGroup.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProps.Add(e.PropertyName);
            }
        };

        // Change member enabled state without changing group membership.
        deskB.SetEnabledSilent(false);
        var rebuilt = RoomGroupSync.Sync(target, [deskA, deskB], setEnabled);

        Assert.False(rebuilt);
        Assert.False(collectionChanged);
        Assert.Same(originalGroup, Assert.Single(target));
        Assert.False(originalGroup.IsAllEnabled);
        Assert.Equal(1, originalGroup.EnabledCount);
        Assert.Equal("1 of 2 on", originalGroup.CountSummary);
        Assert.Equal("1/2", originalGroup.CompactCount);
        Assert.Contains(nameof(DeviceRoomGroupViewModel.IsAllEnabled), changedProps);
        Assert.Contains(nameof(DeviceRoomGroupViewModel.CountSummary), changedProps);
        Assert.Contains(nameof(DeviceRoomGroupViewModel.CompactCount), changedProps);
        Assert.Contains(nameof(DeviceRoomGroupViewModel.ToggleToolTip), changedProps);
    }

    [Fact]
    public void Sync_rebuilds_when_group_key_changes_even_if_name_and_members_match()
    {
        var desk = MakeDevice("desk-a", "Desk");
        var target = new ObservableCollection<DeviceRoomGroupViewModel>();
        Action<DeviceRoomGroupViewModel, bool> setEnabled = static (_, _) => { };

        RoomGroupSync.Sync(
            target,
            [new RoomGroupSpec("desk-v1", "Desk", IsUngrouped: false, [desk])],
            setEnabled);
        var first = Assert.Single(target);

        var desiredWithNewKey = new[]
        {
            new RoomGroupSpec("desk-v2", "Desk", IsUngrouped: false, [desk]),
        };

        Assert.False(RoomGroupSync.Matches(target, desiredWithNewKey));
        var rebuilt = RoomGroupSync.Sync(target, desiredWithNewKey, setEnabled);

        Assert.True(rebuilt);
        var second = Assert.Single(target);
        Assert.NotSame(first, second);
        Assert.Equal("desk-v2", second.Key);
        Assert.Equal("Desk", second.Name);
    }

    [Fact]
    public void Sync_rebuilds_when_members_are_reordered_or_replaced_by_reference()
    {
        var deskA = MakeDevice("desk-a", "Desk");
        var deskB = MakeDevice("desk-b", "Desk");
        var target = new ObservableCollection<DeviceRoomGroupViewModel>();
        Action<DeviceRoomGroupViewModel, bool> setEnabled = static (_, _) => { };

        RoomGroupSync.Sync(target, [deskA, deskB], setEnabled);
        var original = Assert.Single(target);

        // Reorder members within the same room.
        var reordered = RoomGroupSync.Sync(target, [deskB, deskA], setEnabled);
        Assert.True(reordered);
        var afterReorder = Assert.Single(target);
        Assert.NotSame(original, afterReorder);
        Assert.Equal([deskB, deskA], afterReorder.Devices);

        // Replace member with a distinct instance sharing the same Id and Room.
        var deskBClone = MakeDevice("desk-b", "Desk");
        var replaced = RoomGroupSync.Sync(target, [deskBClone, deskA], setEnabled);
        Assert.True(replaced);
        var afterReplace = Assert.Single(target);
        Assert.NotSame(afterReorder, afterReplace);
        Assert.Same(deskBClone, afterReplace.Devices[0]);
    }

    [Fact]
    public void Matches_detects_name_ungrouped_and_count_differences()
    {
        var a = MakeDevice("a", "Desk");
        var b = MakeDevice("b", "Desk");
        var target = new ObservableCollection<DeviceRoomGroupViewModel>
        {
            new("Desk", "Desk", isUngrouped: false, [a], static (_, _) => { }),
        };

        Assert.True(RoomGroupSync.Matches(target, [new RoomGroupSpec("Desk", "Desk", false, [a])]));
        Assert.False(RoomGroupSync.Matches(target, [new RoomGroupSpec("Desk", "desk", false, [a])]));
        Assert.False(RoomGroupSync.Matches(target, [new RoomGroupSpec("Desk", "Desk", true, [a])]));
        Assert.False(RoomGroupSync.Matches(target, [new RoomGroupSpec("Desk", "Desk", false, [a, b])]));
        Assert.False(RoomGroupSync.Matches(target, []));
    }

    [Fact]
    public void RefreshStates_notifies_all_groups_in_collection()
    {
        var desk = MakeDevice("desk", "Desk", enabled: true);
        var wall = MakeDevice("wall", "Wall", enabled: true);
        var groups = new ObservableCollection<DeviceRoomGroupViewModel>();
        RoomGroupSync.Sync(groups, [desk, wall], static (_, _) => { });

        var deskNotified = 0;
        var wallNotified = 0;
        groups[0].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceRoomGroupViewModel.IsAllEnabled))
            {
                deskNotified++;
            }
        };
        groups[1].PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DeviceRoomGroupViewModel.IsAllEnabled))
            {
                wallNotified++;
            }
        };

        desk.SetEnabledSilent(false);
        wall.SetEnabledSilent(false);
        RoomGroupSync.RefreshStates(groups);

        Assert.Equal(1, deskNotified);
        Assert.Equal(1, wallNotified);
        Assert.False(groups[0].IsAllEnabled);
        Assert.False(groups[1].IsAllEnabled);
    }

    [Fact]
    public async Task PowerOffRoomCommand_invokes_callback_and_exposes_tooltips()
    {
        var deskA = MakeDevice("desk-a", "Desk", enabled: true, address: "192.168.1.10");
        var deskB = MakeDevice("desk-b", "Desk", enabled: true, address: "192.168.1.11");
        var groups = new ObservableCollection<DeviceRoomGroupViewModel>();
        DeviceRoomGroupViewModel? poweredOffGroup = null;

        RoomGroupSync.Sync(
            groups,
            [deskA, deskB],
            static (_, _) => { },
            powerOff: group =>
            {
                poweredOffGroup = group;
                return Task.CompletedTask;
            });

        var deskGroup = Assert.Single(groups);
        Assert.True(deskGroup.PowerOffRoomCommand.CanExecute(null));
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffAutomationName);

        await deskGroup.PowerOffRoomCommand.ExecuteAsync(null);
        Assert.Same(deskGroup, poweredOffGroup);
        // Callback alone does not mutate Enabled unless the host disables lights during active sync.
        Assert.True(deskA.Enabled);
        Assert.True(deskB.Enabled);
    }

    [Fact]
    public void PowerOffRoomCommand_disables_when_unaddressed_or_powering_off_with_explanatory_tooltips()
    {
        var deskA = MakeDevice("desk-a", "Desk", enabled: true, address: "");
        var deskB = MakeDevice("desk-b", "Desk", enabled: true, address: "not-an-ip");
        var groups = new ObservableCollection<DeviceRoomGroupViewModel>();

        RoomGroupSync.Sync(groups, [deskA, deskB], static (_, _) => { });

        var deskGroup = Assert.Single(groups);
        Assert.False(deskGroup.HasAddressedDevice);
        Assert.False(deskGroup.CanPowerOffRoom);
        Assert.False(deskGroup.PowerOffRoomCommand.CanExecute(null));
        Assert.Equal("Add an address to power off all lights in Desk", deskGroup.PowerOffToolTip);

        // Adding a valid address to one device enables the room power-off command.
        deskA.Address = "192.168.1.42";
        deskGroup.RefreshState();
        Assert.True(deskGroup.HasAddressedDevice);
        Assert.True(deskGroup.CanPowerOffRoom);
        Assert.True(deskGroup.PowerOffRoomCommand.CanExecute(null));
        Assert.Equal("Power off all lights in Desk", deskGroup.PowerOffToolTip);

        // Marking a device in the room as powering off disables the room command with a pending tooltip.
        deskA.IsPoweringOff = true;
        deskGroup.RefreshState();
        Assert.True(deskGroup.IsPoweringOff);
        Assert.False(deskGroup.CanPowerOffRoom);
        Assert.False(deskGroup.PowerOffRoomCommand.CanExecute(null));
        Assert.Equal("Powering off all lights in Desk…", deskGroup.PowerOffToolTip);
    }

    [Fact]
    public void Sync_filtered_with_total_room_counts_formats_subset_summary_and_rebuilds_when_total_changes()
    {
        var deskA = MakeDevice("desk-a", "Desk", enabled: true);
        var deskB = MakeDevice("desk-b", "Desk", enabled: true);
        var ungroupedA = MakeDevice("lamp-a", "", enabled: true);
        var ungroupedB = MakeDevice("lamp-b", "", enabled: true);
        var target = new ObservableCollection<DeviceRoomGroupViewModel>();
        Action<DeviceRoomGroupViewModel, bool> setEnabled = static (_, _) => { };

        var allCounts = RoomGroupSync.CountByRoom([deskA, deskB, ungroupedA, ungroupedB]);
        Assert.Equal(2, allCounts["Desk"]);
        Assert.Equal(2, allCounts["desk"]);
        Assert.Equal(2, allCounts[string.Empty]);

        // Filtered subset: 1 of 2 lights in Desk and 1 of 2 lights in Ungrouped.
        var rebuilt = RoomGroupSync.Sync(target, [deskA, ungroupedA], setEnabled, isFiltered: true, totalRoomCounts: allCounts);
        Assert.True(rebuilt);
        Assert.Equal(2, target.Count);

        var deskGroup = target[0];
        var ungroupedGroup = target[1];
        Assert.True(deskGroup.IsFiltered);
        Assert.Equal(2, deskGroup.TotalRoomCount);
        Assert.Equal("1 of 2 lights", deskGroup.CountSummary);
        Assert.Equal("1/1", deskGroup.CompactCount);
        Assert.Equal(2, ungroupedGroup.TotalRoomCount);
        Assert.Equal("1 of 2 lights", ungroupedGroup.CountSummary);

        // Even when the single matched light is off, filtered subset summary stays "1 of 2 lights".
        deskA.SetEnabledSilent(false);
        Assert.False(RoomGroupSync.Sync(target, [deskA, ungroupedA], setEnabled, isFiltered: true, totalRoomCounts: allCounts));
        Assert.Equal("1 of 2 lights", deskGroup.CountSummary);

        // When unfiltered room total drops from 2 to 1 (e.g. deskB removed), Matches returns false and Sync rebuilds.
        var updatedCounts = RoomGroupSync.CountByRoom([deskA, ungroupedA, ungroupedB]);
        var desiredSpecs = RoomGroupSync.BuildGroups([deskA, ungroupedA], updatedCounts);
        Assert.False(RoomGroupSync.Matches(target, desiredSpecs, isFiltered: true));

        var rebuiltAfterTotalChange = RoomGroupSync.Sync(target, [deskA, ungroupedA], setEnabled, isFiltered: true, totalRoomCounts: updatedCounts);
        Assert.True(rebuiltAfterTotalChange);
        Assert.NotSame(deskGroup, target[0]);
        Assert.Equal(1, target[0].TotalRoomCount);
        Assert.Equal("0 of 1 on", target[0].CountSummary);

        // When all lights in a room match the filter, standard formatting is retained.
        deskA.SetEnabledSilent(true);
        RoomGroupSync.Sync(target, [deskA, deskB], setEnabled, isFiltered: true, totalRoomCounts: allCounts);
        var fullMatchGroup = Assert.Single(target);
        Assert.Equal(2, fullMatchGroup.TotalRoomCount);
        Assert.Equal("2 lights", fullMatchGroup.CountSummary);

        deskB.SetEnabledSilent(false);
        RoomGroupSync.RefreshStates(target);
        Assert.Equal("1 of 2 on", fullMatchGroup.CountSummary);

        // Unfiltered Sync without totalRoomCounts defaults TotalRoomCount to Devices.Count.
        RoomGroupSync.Sync(target, [deskA, deskB], setEnabled);
        var unfilteredGroup = Assert.Single(target);
        Assert.False(unfilteredGroup.IsFiltered);
        Assert.Equal(2, unfilteredGroup.TotalRoomCount);
        Assert.Equal("1 of 2 on", unfilteredGroup.CountSummary);
    }
}
