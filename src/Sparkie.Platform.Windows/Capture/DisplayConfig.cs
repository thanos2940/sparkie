using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>
/// Queries Windows DisplayConfig (<c>user32.dll</c>) for per-monitor HDR state and the "SDR content brightness"
/// white level used in HDR mode (Settings, Display, HDR).
/// </summary>
internal static partial class DisplayConfig
{
    private const uint QdcOnlyActivePaths = 0x2;
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int GetSourceName = 1;
    private const int GetAdvancedColorInfo = 9;
    private const int GetSdrWhiteLevel = 11;
    private const int GetAdvancedColorInfo2 = 15;

    internal const uint AdvancedColorEnabledMask = 0x2u;
    internal const uint WideColorEnforcedMask = 0x4u;
    internal const uint AdvancedColorModeSdr = 0u;
    internal const uint AdvancedColorModeWcg = 1u;
    internal const uint AdvancedColorModeHdr = 2u;

    /// <summary>
    /// Whether the monitor with GDI name <paramref name="gdiDeviceName"/> (such as <c>\\.\DISPLAY1</c>) is currently
    /// in active HDR mode (excluding Windows 11 Auto Color Management / WCG SDR mode), or <see langword="null"/> on
    /// lookup failure so callers can retain their last confirmed state.
    /// </summary>
    public static bool? TryIsMonitorHdr(string? gdiDeviceName)
    {
        if (string.IsNullOrEmpty(gdiDeviceName))
        {
            return null;
        }

        try
        {
            return TryResolveHdrState(
                gdiDeviceName,
                ActivePaths(),
                TryGetSourceDeviceName,
                TryGetTargetHdrState);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// SDR white for the monitor with GDI name <paramref name="gdiDeviceName"/> (such as \\.\DISPLAY1), in scRGB units
    /// (1.0 is 80 nits), or null when Windows doesn't say (older Windows, or the monitor isn't found).
    /// </summary>
    public static float? TryGetSdrWhiteLevel(string gdiDeviceName)
    {
        try
        {
            return TryResolveSdrWhiteLevel(
                gdiDeviceName,
                ActivePaths(),
                TryGetSourceDeviceName,
                TryGetTargetSdrWhiteLevel);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static bool? TryResolveHdrState(
        string gdiDeviceName,
        ReadOnlySpan<PathInfo> paths,
        Func<Luid, uint, string?> tryGetSourceName,
        Func<Luid, uint, bool?> tryGetTargetHdrState)
    {
        if (string.IsNullOrEmpty(gdiDeviceName))
        {
            return null;
        }

        bool? resolved = null;
        foreach (var path in paths)
        {
            var sourceName = tryGetSourceName(path.SourceAdapter, path.SourceId);
            if (sourceName is null ||
                !string.Equals(sourceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (tryGetTargetHdrState(path.TargetAdapter, path.TargetId) is not bool isHdr)
            {
                continue;
            }

            if (isHdr)
            {
                return true;
            }

            resolved = false;
        }

        return resolved;
    }

    internal static bool? TryResolveTargetHdrState(
        Luid adapterId,
        uint targetId,
        Func<Luid, uint, AdvancedColorInfo2?> tryGetAdvancedColorInfo2,
        Func<Luid, uint, AdvancedColorInfo?> tryGetAdvancedColorInfo)
    {
        if (tryGetAdvancedColorInfo2(adapterId, targetId) is AdvancedColorInfo2 info2)
        {
            return info2.IsHdrActive;
        }

        if (tryGetAdvancedColorInfo(adapterId, targetId) is AdvancedColorInfo info1)
        {
            return info1.IsHdrActive;
        }

        return null;
    }

    internal static float? TryResolveSdrWhiteLevel(
        string gdiDeviceName,
        ReadOnlySpan<PathInfo> paths,
        Func<Luid, uint, string?> tryGetSourceName,
        Func<Luid, uint, uint?> tryGetTargetWhiteLevel)
    {
        foreach (var path in paths)
        {
            var sourceName = tryGetSourceName(path.SourceAdapter, path.SourceId);
            if (sourceName is null ||
                !string.Equals(sourceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (tryGetTargetWhiteLevel(path.TargetAdapter, path.TargetId) is not uint level || level == 0)
            {
                continue;
            }

            // Windows reports it in thousandths of 80 nits; its slider spans 80 to 480 nits.
            return Math.Clamp(level / 1000f, 0.5f, 12.5f);
        }

        return null;
    }

    private static string? TryGetSourceDeviceName(Luid adapterId, uint sourceId)
    {
        var source = new SourceDeviceName
        {
            Header = new Header
            {
                Type = GetSourceName,
                Size = (uint)Unsafe.SizeOf<SourceDeviceName>(),
                AdapterId = adapterId,
                Id = sourceId,
            },
        };
        return DisplayConfigGetDeviceInfo(ref source) == ErrorSuccess
            ? source.GetViewGdiDeviceName()
            : null;
    }

    private static bool? TryGetTargetHdrState(Luid adapterId, uint targetId) =>
        TryResolveTargetHdrState(
            adapterId,
            targetId,
            TryGetTargetAdvancedColorInfo2,
            TryGetTargetAdvancedColorInfo);

    private static AdvancedColorInfo2? TryGetTargetAdvancedColorInfo2(Luid adapterId, uint targetId)
    {
        var info = new AdvancedColorInfo2
        {
            Header = new Header
            {
                Type = GetAdvancedColorInfo2,
                Size = (uint)Unsafe.SizeOf<AdvancedColorInfo2>(),
                AdapterId = adapterId,
                Id = targetId,
            },
        };
        return DisplayConfigGetDeviceInfo(ref info) == ErrorSuccess ? info : null;
    }

    private static AdvancedColorInfo? TryGetTargetAdvancedColorInfo(Luid adapterId, uint targetId)
    {
        var info = new AdvancedColorInfo
        {
            Header = new Header
            {
                Type = GetAdvancedColorInfo,
                Size = (uint)Unsafe.SizeOf<AdvancedColorInfo>(),
                AdapterId = adapterId,
                Id = targetId,
            },
        };
        return DisplayConfigGetDeviceInfo(ref info) == ErrorSuccess ? info : null;
    }

    private static uint? TryGetTargetSdrWhiteLevel(Luid adapterId, uint targetId)
    {
        var white = new SdrWhiteLevel
        {
            Header = new Header
            {
                Type = GetSdrWhiteLevel,
                Size = (uint)Unsafe.SizeOf<SdrWhiteLevel>(),
                AdapterId = adapterId,
                Id = targetId,
            },
        };
        return DisplayConfigGetDeviceInfo(ref white) == ErrorSuccess
            ? white.Level
            : null;
    }

    private static PathInfo[] ActivePaths()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var pathCount, out var modeCount) != ErrorSuccess)
            {
                return [];
            }

            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            var status = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status == ErrorSuccess)
            {
                return paths[..(int)Math.Min(pathCount, (uint)paths.Length)];
            }

            if (status != ErrorInsufficientBuffer)
            {
                return [];
            }
        }

        return [];
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr currentTopologyId);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo request);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DisplayConfigGetDeviceInfo(ref AdvancedColorInfo2 request);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DisplayConfigGetDeviceInfo(ref SdrWhiteLevel request);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    /// <summary>DISPLAYCONFIG_PATH_INFO: only the ids are read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    internal struct PathInfo
    {
        [FieldOffset(0)]
        public Luid SourceAdapter;

        [FieldOffset(8)]
        public uint SourceId;

        [FieldOffset(20)]
        public Luid TargetAdapter;

        [FieldOffset(28)]
        public uint TargetId;
    }

    /// <summary>DISPLAYCONFIG_MODE_INFO: room for Windows to write into; not read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)]
        public uint InfoType;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Header
    {
        public int Type;
        public uint Size;
        public Luid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct SourceDeviceName
    {
        public const int DeviceNameLength = 32;

        public Header Header;
        public fixed ushort ViewGdiDeviceName[DeviceNameLength];

        public readonly string GetViewGdiDeviceName()
        {
            fixed (ushort* ptr = ViewGdiDeviceName)
            {
                var span = new ReadOnlySpan<char>(ptr, DeviceNameLength);
                var nullIndex = span.IndexOf('\0');
                return new string(nullIndex >= 0 ? span[..nullIndex] : span);
            }
        }
    }

    /// <summary>DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO (Windows 10 1709+).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AdvancedColorInfo
    {
        public Header Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;

        public readonly bool IsHdrActive =>
            (Value & AdvancedColorEnabledMask) != 0 &&
            (Value & WideColorEnforcedMask) == 0;
    }

    /// <summary>DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 (Windows 11 24H2+).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct AdvancedColorInfo2
    {
        public Header Header;
        public uint Value;
        public uint ColorEncoding;
        public uint BitsPerColorChannel;
        public uint ActiveColorMode;

        public readonly bool IsHdrActive => ActiveColorMode == AdvancedColorModeHdr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevel
    {
        public Header Header;
        public uint Level;
    }
}
