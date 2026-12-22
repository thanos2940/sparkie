using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sparkie.Platform.Windows.Capture;

/// <summary>Reads the "SDR content brightness" Windows uses for a monitor in HDR mode (Settings, Display, HDR).</summary>
internal static partial class DisplayConfig
{
    private const uint QdcOnlyActivePaths = 0x2;
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const int GetSourceName = 1;
    private const int GetSdrWhiteLevel = 11;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevel
    {
        public Header Header;
        public uint Level;
    }
}
