#if WINDOWS
using System.Reflection;
using System.Runtime.InteropServices;
using Sparkie.Core.Capture;
using Sparkie.Platform.Windows.Capture;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;

namespace Sparkie.App.Tests;

/// <summary>Runs the capture's GPU work on WARP, Direct3D's software renderer, so it needs no graphics card.</summary>
public sealed class MipDownscalerReadbackTests
{
    private const uint Red = 0xFFFF0000;
    private const uint Blue = 0xFF0000FF;

    [Fact]
    public void The_newest_picture_is_read_and_the_one_before_is_dropped()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Direct3D.");
        D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0],
                out ID3D11Device device,
                out ID3D11DeviceContext context)
            .CheckError();
        using var ownedDevice = device;
        using var ownedContext = context;
        using var downscaler = new D3D11MipDownscaler(device, context, maxWidth: 16, static () => null, initialHdrOutput: false);
        using var red = CreatePicture(device, context, Red);
        using var blue = CreatePicture(device, context, Blue);

        // More than once, because the staging textures take turns.
        for (var round = 0; round < 3; round++)
        {
            Assert.True(downscaler.QueueFrame(red, protectedContent: true, out _));
            Assert.True(downscaler.QueueFrame(blue, protectedContent: false, out _));
            Assert.False(downscaler.HasFreeSlot);

            Assert.Equal((Blue, false), Read(downscaler, newest: true));
            Assert.False(downscaler.HasInFlight);
            Assert.Null(downscaler.TryReadback(newest: true, out _, out _));

            Assert.True(downscaler.QueueFrame(blue, protectedContent: false, out _));
            Assert.True(downscaler.QueueFrame(red, protectedContent: true, out _));
            Assert.Equal((Blue, false), Read(downscaler, newest: false));
            Assert.Equal((Red, true), Read(downscaler, newest: false));
            Assert.False(downscaler.HasInFlight);
        }
    }

    [Fact]
    public void ResetStaging_ClearsInFlightSlotsAndAllowsNonBlockingReadbackAcrossBothSlots()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Needs Direct3D.");
        D3D11.D3D11CreateDevice(
                null,
                DriverType.Warp,
                DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0],
                out ID3D11Device device,
                out ID3D11DeviceContext context)
            .CheckError();
        using var ownedDevice = device;
        using var ownedContext = context;
        using var downscaler = new D3D11MipDownscaler(device, context, maxWidth: 16, static () => null, initialHdrOutput: false);
        using var red = CreatePicture(device, context, Red);
        using var blue = CreatePicture(device, context, Blue);

        Assert.True(downscaler.QueueFrame(red, protectedContent: false, out _));
        Assert.True(downscaler.HasInFlight);

        // Session stop resets pending slots so the stale red frame is not delivered.
        downscaler.ResetStaging();
        Assert.False(downscaler.HasInFlight);
        Assert.True(downscaler.HasFreeSlot);
        Assert.Null(downscaler.TryReadback(newest: true, out _, out _));
        Assert.Null(downscaler.TryReadback(newest: false, out _, out _));

        // After reset, both staging slots operate cleanly in non-blocking mode.
        Assert.True(downscaler.QueueFrame(blue, protectedContent: false, out _));
        Assert.True(downscaler.QueueFrame(red, protectedContent: true, out _));
        Assert.False(downscaler.HasFreeSlot);
        Assert.Equal((Blue, false), Read(downscaler, newest: false));
        Assert.Equal((Red, true), Read(downscaler, newest: false));
        Assert.False(downscaler.HasInFlight);
    }

    [Fact]
    public void DownscalerAndWgc_DoNotExposeSynchronousQueueAndReadback()
    {
        const BindingFlags AllMethods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        Assert.Null(typeof(D3D11MipDownscaler).GetMethod("QueueAndReadback", AllMethods));
        Assert.Null(typeof(WgcScreenCapture).GetMethod("QueueAndReadback", AllMethods));
    }

    private static ID3D11Texture2D CreatePicture(ID3D11Device device, ID3D11DeviceContext context, uint color)
    {
        const uint Size = 64;
        var texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = Size,
            Height = Size,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
        });
        var pixels = new uint[Size * Size];
        Array.Fill(pixels, color);
        context.UpdateSubresource(pixels, texture, 0, Size * sizeof(uint));
        return texture;
    }

    /// <summary>Waits for a picture and returns its colour, which must be the same everywhere, and whether it was marked as protected.</summary>
    private static (uint Color, bool ProtectedContent) Read(D3D11MipDownscaler downscaler, bool newest)
    {
        ScreenFrame? frame = null;
        DxgiStagingSlot slot = default;
        Assert.True(SpinWait.SpinUntil(() => (frame = downscaler.TryReadback(newest, out slot, out _)) is not null, TimeSpan.FromSeconds(10)));
        Assert.Equal((16, 16), (frame!.Width, frame.Height));
        return (Assert.Single(MemoryMarshal.Cast<byte, uint>(frame.Bgra).ToArray().Distinct()), slot.ProtectedContent);
    }
}
#endif
