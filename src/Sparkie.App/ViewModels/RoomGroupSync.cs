using System.Collections.ObjectModel;

namespace Sparkie.App.ViewModels;

internal readonly record struct RoomGroupSpec(
    string Key,
    string Name,
    bool IsUngrouped,
    IReadOnlyList<DeviceViewModel> Devices);

/// <summary>Shared room group builder, diff matcher, and in-place state refresher for flat/grouped device projections.</summary>
internal static class RoomGroupSync
{
    internal static string NormalizeRoomKey(string? room) => (room ?? string.Empty).Trim();

    internal static List<RoomGroupSpec> BuildGroups(IEnumerable<DeviceViewModel> devices)
    {
        var byKey = new Dictionary<string, (string Name, List<DeviceViewModel> Devices)>(StringComparer.OrdinalIgnoreCase);
        var ungrouped = new List<DeviceViewModel>();
        foreach (var device in devices)
        {
            var trimmed = NormalizeRoomKey(device.Room);
            if (trimmed.Length == 0)
            {
                ungrouped.Add(device);
                continue;
            }

            if (!byKey.TryGetValue(trimmed, out var entry))
            {
                entry = (trimmed, []);
                byKey[trimmed] = entry;
            }

            entry.Devices.Add(device);
        }

        var result = byKey.Values
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RoomGroupSpec(g.Name, g.Name, IsUngrouped: false, g.Devices))
            .ToList();

        if (ungrouped.Count > 0)
        {
            result.Add(new RoomGroupSpec(string.Empty, DeviceRoomGroupViewModel.UngroupedName, IsUngrouped: true, ungrouped));
        }

        return result;
    }

    internal static bool Matches(IReadOnlyList<DeviceRoomGroupViewModel> current, IReadOnlyList<RoomGroupSpec> desired, bool isFiltered = false)
    {
        if (current.Count != desired.Count)
        {
            return false;
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var currentGroup = current[i];
            var targetGroup = desired[i];
            if (!string.Equals(currentGroup.Key, targetGroup.Key, StringComparison.Ordinal) ||
                !string.Equals(currentGroup.Name, targetGroup.Name, StringComparison.Ordinal) ||
                currentGroup.IsUngrouped != targetGroup.IsUngrouped ||
                currentGroup.IsFiltered != isFiltered ||
                currentGroup.Devices.Count != targetGroup.Devices.Count)
            {
                return false;
            }

            for (var j = 0; j < targetGroup.Devices.Count; j++)
            {
                if (!ReferenceEquals(currentGroup.Devices[j], targetGroup.Devices[j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal static void RefreshStates(IEnumerable<DeviceRoomGroupViewModel> groups)
    {
        foreach (var group in groups)
        {
            group.RefreshState();
        }
    }

    internal static void RefreshBrightness(IEnumerable<DeviceRoomGroupViewModel> groups, DeviceViewModel device)
    {
        foreach (var group in groups)
        {
            if (group.Devices.Contains(device))
            {
                group.RefreshBrightness();
            }
        }
    }

    /// <summary>
    /// Synchronizes <paramref name="target"/> to match <paramref name="desired"/>.
    /// Refreshes group states in place when the structure matches; otherwise clears and rebuilds <paramref name="target"/>.
    /// Returns <c>true</c> if <paramref name="target"/> was rebuilt, or <c>false</c> if refreshed in place.
    /// </summary>
    internal static bool Sync(
        ObservableCollection<DeviceRoomGroupViewModel> target,
        IReadOnlyList<RoomGroupSpec> desired,
        Action<DeviceRoomGroupViewModel, bool> setEnabled,
        Action<DeviceRoomGroupViewModel, double>? setBrightness = null,
        bool isFiltered = false,
        Func<DeviceRoomGroupViewModel, Task>? powerOff = null)
    {
        if (Matches(target, desired, isFiltered))
        {
            RefreshStates(target);
            return false;
        }

        target.Clear();
        foreach (var spec in desired)
        {
            target.Add(new DeviceRoomGroupViewModel(spec.Key, spec.Name, spec.IsUngrouped, spec.Devices, setEnabled, setBrightness, isFiltered, powerOff));
        }

        return true;
    }

    internal static bool Sync(
        ObservableCollection<DeviceRoomGroupViewModel> target,
        IEnumerable<DeviceViewModel> devices,
        Action<DeviceRoomGroupViewModel, bool> setEnabled,
        Action<DeviceRoomGroupViewModel, double>? setBrightness = null,
        bool isFiltered = false,
        Func<DeviceRoomGroupViewModel, Task>? powerOff = null)
        => Sync(target, BuildGroups(devices), setEnabled, setBrightness, isFiltered, powerOff);
}
