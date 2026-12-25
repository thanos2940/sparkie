#if WINDOWS
using System.Diagnostics;
using Sparkie.Core.Capture;
using Sparkie.Platform.Windows.Capture;
using Xunit;

namespace Sparkie.App.Tests;

public sealed class WindowsEnumeratorTests
{
    private const uint SelfPid = 9999;
    private const long WsExToolWindow = 0x00000080L;

    [Fact]
    public void FindMatchingWindow_uses_direct_hwnd_fast_path_without_enumerating_desktop()
    {
        var desktop = new FakeWindowInterop();
        desktop.AddWindow(101, pid: 1001, title: "Zeta", processPath: @"C:\Apps\zeta.exe");
        desktop.AddWindow(102, pid: 1002, title: "Alpha", processPath: @"C:\Apps\alpha.exe");
        desktop.AddWindow(103, pid: 1003, title: "Target Window", processPath: @"C:\Games\game.exe", width: 1920, height: 1080);

        var matched = WindowsEnumerator.FindMatchingWindow(103, "game.exe", "Target Window", desktop, SelfPid);

        Assert.NotNull(matched);
        Assert.Equal(103, matched.Handle);
        Assert.Equal("Target Window", matched.Title);
        Assert.Equal("game.exe", matched.ProcessName);
        Assert.Equal(1920, matched.Width);
        Assert.Equal(1080, matched.Height);
        Assert.Equal(0, desktop.EnumWindowsCalls);
        Assert.Equal(1, desktop.OpenProcessCalls);
        Assert.Equal(1, desktop.CloseHandleCalls);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("child")]
    [InlineData("minimized")]
    [InlineData("invisible")]
    [InlineData("cloaked")]
    [InlineData("tool")]
    [InlineData("zero-size")]
    [InlineData("untitled")]
    [InlineData("self-pid")]
    public void FindMatchingWindow_rejects_non_capturable_handle_and_falls_back_or_short_circuits(string reason)
    {
        var desktop = new FakeWindowInterop();
        switch (reason)
        {
            case "invalid":
                // Handle 500 does not exist.
                break;
            case "child":
                desktop.AddWindow(500, pid: 2001, title: "Child", processPath: @"C:\App\app.exe", topLevel: false, rootAncestor: 100);
                break;
            case "minimized":
                desktop.AddWindow(500, pid: 2001, title: "Minimized", processPath: @"C:\App\app.exe", iconic: true);
                break;
            case "invisible":
                desktop.AddWindow(500, pid: 2001, title: "Hidden", processPath: @"C:\App\app.exe", visible: false);
                break;
            case "cloaked":
                desktop.AddWindow(500, pid: 2001, title: "Cloaked", processPath: @"C:\App\app.exe", cloaked: true);
                break;
            case "tool":
                desktop.AddWindow(500, pid: 2001, title: "Tool", processPath: @"C:\App\app.exe", exStyle: WsExToolWindow);
                break;
            case "zero-size":
                desktop.AddWindow(500, pid: 2001, title: "Zero", processPath: @"C:\App\app.exe", width: 0, height: 100);
                break;
            case "untitled":
                desktop.AddWindow(500, pid: 2001, title: "   ", processPath: @"C:\App\app.exe");
                break;
            case "self-pid":
                desktop.AddWindow(500, pid: SelfPid, title: "Sparkie", processPath: @"C:\App\Sparkie.exe");
                break;
        }

        desktop.AddWindow(600, pid: 2002, title: "Fallback Window", processPath: @"C:\App\fallback.exe");

        // Without fallback metadata, returns null without enumerating desktop.
        var noFallback = WindowsEnumerator.FindMatchingWindow(500, processName: null, title: "  ", desktop, SelfPid);
        Assert.Null(noFallback);
        Assert.Equal(0, desktop.EnumWindowsCalls);

        // With fallback metadata, enumerates desktop and matches fallback window.
        var withFallback = WindowsEnumerator.FindMatchingWindow(500, "fallback.exe", "Fallback Window", desktop, SelfPid);
        Assert.NotNull(withFallback);
        Assert.Equal(600, withFallback.Handle);
        Assert.Equal(1, desktop.EnumWindowsCalls);
    }

    [Fact]
    public void FindMatchingWindow_preserves_four_tier_priority_and_z_order_tie_breaking()
    {
        var desktop = new FakeWindowInterop();
        // Z-order: 10 (topmost) -> 20 -> 30 -> 40 (bottom)
        desktop.AddWindow(10, pid: 1001, title: "Zeta Title", processPath: @"C:\Apps\browser.exe");
        desktop.AddWindow(20, pid: 1002, title: "Shared Title", processPath: @"C:\Apps\other.exe");
        desktop.AddWindow(30, pid: 1001, title: "Alpha Title", processPath: @"C:\Apps\browser.exe");
        desktop.AddWindow(40, pid: 1001, title: "Shared Title", processPath: @"C:\Apps\browser.exe");

        // Tier 1: direct handle beats everything else.
        var tier1 = WindowsEnumerator.FindMatchingWindow(30, "browser.exe", "Shared Title", desktop, SelfPid);
        Assert.NotNull(tier1);
        Assert.Equal(30, tier1.Handle);
        Assert.Equal(0, desktop.EnumWindowsCalls);

        // Tier 2: processName + title beats processName-only (10) and title-only (20).
        var tier2 = WindowsEnumerator.FindMatchingWindow(0, "BROWSER.EXE", "shared title", desktop, SelfPid);
        Assert.NotNull(tier2);
        Assert.Equal(40, tier2.Handle);

        // Tier 3: processName beats title-only (20), and picks topmost Z-order window (10, "Zeta Title")
        // rather than alphabetically first ("Alpha Title").
        var tier3 = WindowsEnumerator.FindMatchingWindow(0, "browser.exe", "Missing Title", desktop, SelfPid);
        Assert.NotNull(tier3);
        Assert.Equal(10, tier3.Handle);

        // Tier 4: title-only when processName does not match any window.
        var tier4 = WindowsEnumerator.FindMatchingWindow(0, "missing.exe", "Shared Title", desktop, SelfPid);
        Assert.NotNull(tier4);
        Assert.Equal(20, tier4.Handle);
    }

    [Fact]
    public void EnumerateUnsorted_deduplicates_process_queries_per_pass_including_inaccessible_pids()
    {
        var desktop = new FakeWindowInterop();
        // 3 windows on PID 1001, 2 windows on inaccessible PID 2002, 1 window on PID 3003.
        desktop.AddWindow(1, pid: 1001, title: "Chrome Tab 1", processPath: @"C:\Program Files\Google\Chrome\chrome.exe");
        desktop.AddWindow(2, pid: 1001, title: "Chrome Tab 2", processPath: @"C:\Program Files\Google\Chrome\chrome.exe");
        desktop.AddWindow(3, pid: 1001, title: "Chrome Tab 3", processPath: @"C:\Program Files\Google\Chrome\chrome.exe");
        desktop.AddWindow(4, pid: 2002, title: "Admin Tool 1", processPath: null, openProcessFails: true);
        desktop.AddWindow(5, pid: 2002, title: "Admin Tool 2", processPath: null, openProcessFails: true);
        desktop.AddWindow(6, pid: 3003, title: "Editor", processPath: @"C:\Tools\editor.exe");

        var firstPass = WindowsEnumerator.EnumerateUnsorted(desktop, SelfPid);

        Assert.Equal(6, firstPass.Count);
        Assert.Equal(["chrome.exe", "chrome.exe", "chrome.exe", "", "", "editor.exe"], firstPass.Select(w => w.ProcessName).ToArray());
        // Exactly 1 OpenProcess call per unique PID (3 PIDs total), and 2 CloseHandle calls (inaccessible PID returned 0).
        Assert.Equal(3, desktop.OpenProcessCalls);
        Assert.Equal(2, desktop.CloseHandleCalls);

        // Cache is strictly per-pass: if PID 1001 is reused by a different process on the next pass,
        // the new name is observed instead of a stale cached entry.
        desktop.SetProcessPath(1001, @"C:\Games\reused.exe");
        var secondPass = WindowsEnumerator.EnumerateUnsorted(desktop, SelfPid);

        Assert.Equal("reused.exe", secondPass[0].ProcessName);
        Assert.Equal(6, desktop.OpenProcessCalls);
    }

    [Fact]
    public void Enumerate_sorts_by_title_then_process_name_while_EnumerateUnsorted_keeps_z_order()
    {
        var desktop = new FakeWindowInterop();
        desktop.AddWindow(1, pid: 1001, title: "Zebra", processPath: @"C:\Apps\a.exe");
        desktop.AddWindow(2, pid: 1002, title: "Alpha", processPath: @"C:\Apps\zeta.exe");
        desktop.AddWindow(3, pid: 1003, title: "Alpha", processPath: @"C:\Apps\beta.exe");
        desktop.AddWindow(4, pid: 1004, title: "  Middle  ", processPath: @"C:\Apps\mid.exe");

        var unsorted = WindowsEnumerator.EnumerateUnsorted(desktop, SelfPid);
        Assert.Equal([1L, 2L, 3L, 4L], unsorted.Select(w => w.Handle).ToArray());

        var sorted = WindowsEnumerator.Enumerate(desktop, SelfPid);
        Assert.Equal([3L, 2L, 4L, 1L], sorted.Select(w => w.Handle).ToArray());
        Assert.Equal("Middle", sorted[2].Title);
    }

    [Fact]
    public void ReadWindowTitle_handles_long_titles_via_pooled_buffer()
    {
        var desktop = new FakeWindowInterop();
        var longTitle = "  " + new string('X', 400) + "  ";
        desktop.AddWindow(77, pid: 4001, title: longTitle, processPath: @"C:\Apps\long.exe");

        var matched = WindowsEnumerator.FindMatchingWindow(77, null, null, desktop, SelfPid);

        Assert.NotNull(matched);
        Assert.Equal(new string('X', 400), matched.Title);
        Assert.Equal(0, desktop.EnumWindowsCalls);
    }

    [Fact]
    public void Benchmark_before_vs_after_direct_hit_and_reattach_miss()
    {
        const int directIterations = 400;
        const int reattachIterations = 400;
        var desktop = CreateSyntheticDesktop(out var targetHandle, out var targetProcess, out var targetTitle);

        // Warm up JIT and shared pools before measuring.
        _ = LegacyFindMatchingWindow(targetHandle, targetProcess, targetTitle, desktop, SelfPid);
        _ = WindowsEnumerator.FindMatchingWindow(targetHandle, targetProcess, targetTitle, desktop, SelfPid);
        _ = LegacyFindMatchingWindow(0, "missing.exe", "Closed Window", desktop, SelfPid);
        _ = WindowsEnumerator.FindMatchingWindow(0, "missing.exe", "Closed Window", desktop, SelfPid);

        var directBefore = Measure(desktop, directIterations, () =>
            LegacyFindMatchingWindow(targetHandle, targetProcess, targetTitle, desktop, SelfPid));
        var directAfter = Measure(desktop, directIterations, () =>
            WindowsEnumerator.FindMatchingWindow(targetHandle, targetProcess, targetTitle, desktop, SelfPid));

        var missBefore = Measure(desktop, reattachIterations, () =>
            LegacyFindMatchingWindow(0, "missing.exe", "Closed Window", desktop, SelfPid));
        var missAfter = Measure(desktop, reattachIterations, () =>
            WindowsEnumerator.FindMatchingWindow(0, "missing.exe", "Closed Window", desktop, SelfPid));

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Direct HWND hit ({directIterations} calls): " +
            $"Before=[{directBefore.ElapsedMs:F2} ms, {directBefore.AllocatedBytes:N0} B, EnumWindows={directBefore.EnumWindowsCalls}, OpenProcess={directBefore.OpenProcessCalls}] | " +
            $"After=[{directAfter.ElapsedMs:F2} ms, {directAfter.AllocatedBytes:N0} B, EnumWindows={directAfter.EnumWindowsCalls}, OpenProcess={directAfter.OpenProcessCalls}]");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"1s Reattach miss ({reattachIterations} calls): " +
            $"Before=[{missBefore.ElapsedMs:F2} ms, {missBefore.AllocatedBytes:N0} B, EnumWindows={missBefore.EnumWindowsCalls}, OpenProcess={missBefore.OpenProcessCalls}] | " +
            $"After=[{missAfter.ElapsedMs:F2} ms, {missAfter.AllocatedBytes:N0} B, EnumWindows={missAfter.EnumWindowsCalls}, OpenProcess={missAfter.OpenProcessCalls}]");

        // Direct HWND hit: zero desktop enumerations, 1 OpenProcess per lookup, dramatically lower allocations.
        Assert.Equal(directIterations, directBefore.EnumWindowsCalls);
        Assert.Equal(0, directAfter.EnumWindowsCalls);
        Assert.Equal(directIterations, directAfter.OpenProcessCalls);
        Assert.True(directAfter.OpenProcessCalls < directBefore.OpenProcessCalls);
        Assert.True(directAfter.AllocatedBytes < directBefore.AllocatedBytes / 10);

        // 1-second reattach miss: per-pass PID cache cuts OpenProcess calls, and pooled/unsorted path cuts allocations.
        Assert.Equal(reattachIterations, missBefore.EnumWindowsCalls);
        Assert.Equal(reattachIterations, missAfter.EnumWindowsCalls);
        Assert.True(missAfter.OpenProcessCalls < missBefore.OpenProcessCalls);
        Assert.True(missAfter.AllocatedBytes < missBefore.AllocatedBytes);
    }

    private static FakeWindowInterop CreateSyntheticDesktop(
        out long targetHandle,
        out string targetProcess,
        out string targetTitle)
    {
        var desktop = new FakeWindowInterop();
        var nextHandle = 1000L;
        targetHandle = 0;
        targetProcess = string.Empty;
        targetTitle = string.Empty;

        // 10 multi-window applications (5 windows each = 50 capturable windows).
        for (var appIndex = 0; appIndex < 10; appIndex++)
        {
            var pid = (uint)(2000 + appIndex);
            var exe = $"app{appIndex}.exe";
            var path = $@"C:\Program Files\Suite\App{appIndex}\{exe}";
            for (var winIndex = 0; winIndex < 5; winIndex++)
            {
                var hwnd = nextHandle++;
                var title = $"App {appIndex} - Document {winIndex}";
                desktop.AddWindow(hwnd, pid, title, path);
                if (appIndex == 5 && winIndex == 2)
                {
                    targetHandle = hwnd;
                    targetProcess = exe;
                    targetTitle = title;
                }
            }
        }

        // 2 elevated/inaccessible processes with 3 windows each (6 capturable windows with empty processName).
        for (var elevIndex = 0; elevIndex < 2; elevIndex++)
        {
            var pid = (uint)(3000 + elevIndex);
            for (var winIndex = 0; winIndex < 3; winIndex++)
            {
                desktop.AddWindow(nextHandle++, pid, $"Elevated {elevIndex}-{winIndex}", processPath: null, openProcessFails: true);
            }
        }

        // 12 filtered windows (hidden, minimized, cloaked, tool).
        for (var i = 0; i < 3; i++)
        {
            desktop.AddWindow(nextHandle++, 4000, $"Hidden {i}", @"C:\Apps\bg.exe", visible: false);
            desktop.AddWindow(nextHandle++, 4001, $"Minimized {i}", @"C:\Apps\bg.exe", iconic: true);
            desktop.AddWindow(nextHandle++, 4002, $"Cloaked {i}", @"C:\Apps\bg.exe", cloaked: true);
            desktop.AddWindow(nextHandle++, 4003, $"Tool {i}", @"C:\Apps\bg.exe", exStyle: WsExToolWindow);
        }

        return desktop;
    }

    private static BenchmarkMetrics Measure(FakeWindowInterop desktop, int iterations, Func<WindowDescriptor?> action)
    {
        desktop.ResetCounters();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();

        for (var i = 0; i < iterations; i++)
        {
            _ = action();
        }

        sw.Stop();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        return new BenchmarkMetrics(
            sw.Elapsed.TotalMilliseconds,
            allocAfter - allocBefore,
            desktop.EnumWindowsCalls,
            desktop.OpenProcessCalls);
    }

    /// <summary>
    /// Baseline reproduction of the pre-optimization WindowsEnumerator.FindMatchingWindow:
    /// unconditionally enumerates all windows, allocates char[] per window with no PID cache,
    /// and culture-sorts every result before scanning.
    /// </summary>
    private static WindowDescriptor? LegacyFindMatchingWindow(
        long handle,
        string? processName,
        string? title,
        FakeWindowInterop interop,
        uint selfPid)
    {
        var results = new List<WindowDescriptor>();
        interop.EnumWindowsLegacy(hwnd =>
        {
            if (!interop.IsWindowVisible(hwnd) || interop.IsIconic(hwnd))
            {
                return;
            }

            var pid = interop.GetWindowProcessId(hwnd);
            if (pid == 0 || pid == selfPid)
            {
                return;
            }

            if ((interop.GetWindowExStyle(hwnd) & WsExToolWindow) != 0 || interop.IsCloaked(hwnd))
            {
                return;
            }

            if (!interop.TryGetWindowRect(hwnd, out var rect))
            {
                return;
            }

            var width = rect.Right - rect.Left;
            var height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            var textLength = interop.GetWindowTextLength(hwnd);
            if (textLength <= 0)
            {
                return;
            }

            var titleBuffer = new char[textLength + 1];
            var copied = interop.GetWindowText(hwnd, titleBuffer);
            var readTitle = copied > 0 ? new string(titleBuffer, 0, copied).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(readTitle))
            {
                return;
            }

            var readProcess = string.Empty;
            var process = interop.OpenProcessForQuery(pid);
            if (process != IntPtr.Zero)
            {
                try
                {
                    var pathBuffer = new char[512];
                    if (interop.QueryFullProcessImageName(process, pathBuffer, out var charsWritten) && charsWritten > 0)
                    {
                        var fullPath = new string(pathBuffer, 0, charsWritten);
                        var fileName = Path.GetFileName(fullPath);
                        if (!OperatingSystem.IsWindows())
                        {
                            var lastBackslash = fileName.LastIndexOf('\\');
                            if (lastBackslash >= 0)
                            {
                                fileName = fileName[(lastBackslash + 1)..];
                            }
                        }

                        readProcess = fileName;
                    }
                }
                finally
                {
                    interop.CloseHandle(process);
                }
            }

            results.Add(new WindowDescriptor(hwnd.ToInt64(), readTitle, readProcess, width, height));
        });

        var all = results
            .OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(w => w.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (handle != 0)
        {
            var byHandle = all.FirstOrDefault(w => w.Handle == handle);
            if (byHandle is not null)
            {
                return byHandle;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(title))
        {
            var exact = all.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            var byProcess = all.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
            if (byProcess is not null)
            {
                return byProcess;
            }
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            return all.FirstOrDefault(w => string.Equals(w.Title, title, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private sealed record BenchmarkMetrics(
        double ElapsedMs,
        long AllocatedBytes,
        int EnumWindowsCalls,
        int OpenProcessCalls);

    private sealed class FakeWindowInterop : WindowsEnumerator.IWindowInterop
    {
        private readonly List<IntPtr> _topLevelHandles = [];
        private readonly Dictionary<IntPtr, FakeWindow> _windows = [];
        private readonly Dictionary<uint, string?> _processPaths = [];
        private readonly HashSet<uint> _inaccessiblePids = [];

        public int EnumWindowsCalls { get; private set; }
        public int OpenProcessCalls { get; private set; }
        public int CloseHandleCalls { get; private set; }

        public void ResetCounters()
        {
            EnumWindowsCalls = 0;
            OpenProcessCalls = 0;
            CloseHandleCalls = 0;
        }

        public void AddWindow(
            long handle,
            uint pid,
            string title,
            string? processPath,
            bool topLevel = true,
            long? rootAncestor = null,
            bool visible = true,
            bool iconic = false,
            bool cloaked = false,
            long exStyle = 0,
            int width = 1280,
            int height = 720,
            bool openProcessFails = false)
        {
            var hwnd = new IntPtr(handle);
            var root = new IntPtr(rootAncestor ?? handle);
            _windows[hwnd] = new FakeWindow(hwnd, root, pid, title, visible, iconic, cloaked, exStyle, width, height);
            if (topLevel)
            {
                _topLevelHandles.Add(hwnd);
            }

            if (openProcessFails)
            {
                _inaccessiblePids.Add(pid);
            }
            else if (processPath is not null)
            {
                _processPaths[pid] = processPath;
            }
        }

        public void SetProcessPath(uint pid, string processPath)
        {
            _inaccessiblePids.Remove(pid);
            _processPaths[pid] = processPath;
        }

        public void EnumWindows(WindowsEnumerator.EnumState state)
        {
            EnumWindowsCalls++;
            foreach (var hwnd in _topLevelHandles)
            {
                state.Visit(hwnd);
            }
        }

        public void EnumWindowsLegacy(Action<IntPtr> callback)
        {
            EnumWindowsCalls++;
            foreach (var hwnd in _topLevelHandles)
            {
                callback(hwnd);
            }
        }

        public bool IsWindow(IntPtr hwnd) => _windows.ContainsKey(hwnd);

        public IntPtr GetRootAncestor(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) ? window.RootAncestor : IntPtr.Zero;

        public bool IsWindowVisible(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) && window.Visible;

        public bool IsIconic(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) && window.Iconic;

        public uint GetWindowProcessId(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) ? window.Pid : 0;

        public long GetWindowExStyle(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) ? window.ExStyle : 0;

        public bool IsCloaked(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) && window.Cloaked;

        public bool TryGetWindowRect(IntPtr hwnd, out NativeMethods.Rect rect)
        {
            if (_windows.TryGetValue(hwnd, out var window))
            {
                rect = new NativeMethods.Rect { Left = 0, Top = 0, Right = window.Width, Bottom = window.Height };
                return true;
            }

            rect = default;
            return false;
        }

        public int GetWindowTextLength(IntPtr hwnd) =>
            _windows.TryGetValue(hwnd, out var window) ? window.Title.Length : 0;

        public int GetWindowText(IntPtr hwnd, Span<char> buffer)
        {
            if (!_windows.TryGetValue(hwnd, out var window) || buffer.Length <= 1)
            {
                return 0;
            }

            var copyCount = Math.Min(window.Title.Length, buffer.Length - 1);
            window.Title.AsSpan(0, copyCount).CopyTo(buffer);
            buffer[copyCount] = '\0';
            return copyCount;
        }

        public IntPtr OpenProcessForQuery(uint pid)
        {
            OpenProcessCalls++;
            if (_inaccessiblePids.Contains(pid) || !_processPaths.ContainsKey(pid))
            {
                return IntPtr.Zero;
            }

            return new IntPtr(pid);
        }

        public bool QueryFullProcessImageName(IntPtr process, Span<char> buffer, out int charsWritten)
        {
            var pid = (uint)process.ToInt64();
            if (_processPaths.TryGetValue(pid, out var path) && path is not null)
            {
                var copyCount = Math.Min(path.Length, buffer.Length);
                path.AsSpan(0, copyCount).CopyTo(buffer);
                charsWritten = copyCount;
                return true;
            }

            charsWritten = 0;
            return false;
        }

        public void CloseHandle(IntPtr handle)
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandleCalls++;
            }
        }

        private sealed record FakeWindow(
            IntPtr Handle,
            IntPtr RootAncestor,
            uint Pid,
            string Title,
            bool Visible,
            bool Iconic,
            bool Cloaked,
            long ExStyle,
            int Width,
            int Height);
    }
}
#endif
