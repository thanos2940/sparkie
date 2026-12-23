using System.Net;
using System.Net.Sockets;
using Sparkie.Core.Lan;
using Sparkie.Core.Logging;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class GoveeLanSocketCleanupTests
{
    [Fact]
    public void Start_DisposesBothExclusiveAndSharedSockets_WhenBothBindsFail()
    {
        var callIndex = 0;
        var listenAttempts = new List<Socket>();
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            // First socket is the send socket in Start(); subsequent sockets are the exclusive and shared
            // listen attempts in TryBindListenLocked. An IPv6-only socket deterministically throws
            // SocketException when bound to IPAddress.Any (IPv4) across Windows and Linux.
            SocketFactory = () =>
            {
                if (callIndex++ == 0)
                {
                    return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                }

                var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                {
                    DualMode = false,
                };
                listenAttempts.Add(socket);
                return socket;
            },
        };

        client.Start();

        Assert.Equal(2, listenAttempts.Count);
        Assert.True(client.IsListenPortContested);
        Assert.False(client.ListeningForBroadcasts);
        Assert.False(string.IsNullOrWhiteSpace(client.ListenWarning));
        foreach (var socket in listenAttempts)
        {
            Assert.Throws<ObjectDisposedException>(() => socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress));
        }
    }

    [Fact]
    public void Scan_DisposesPerInterfaceSocket_WhenBindThrowsSocketException_AndContinues()
    {
        var created = new List<Socket>();
        var scanStarted = false;
        var scanSockets = new List<Socket>();

        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            ScanPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = true,
        })
        {
            SocketFactory = () =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                created.Add(socket);
                if (scanStarted)
                {
                    scanSockets.Add(socket);
                }

                return socket;
            },
            InterfaceProvider = () =>
            [
                // RFC 5737 TEST-NET-1 address is not assigned locally, so Bind throws SocketException (AddressNotAvailable).
                (IPAddress.Parse("192.0.2.1"), IPAddress.Parse("192.0.2.255")),
                (IPAddress.Loopback, null),
            ],
        };

        client.Start();
        scanStarted = true;
        client.Scan();

        Assert.Equal(1, client.ScanCount);
        Assert.Equal(2, scanSockets.Count);
        foreach (var socket in scanSockets)
        {
            Assert.Throws<ObjectDisposedException>(() => socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress));
        }
    }

    [Fact]
    public void Start_DisposesFallbackSharedSocketExactlyOnce_WhenBothBindsFail()
    {
        var callIndex = 0;
        var listenAttempts = new List<TrackingSocket>();
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            SocketFactory = () =>
            {
                if (callIndex++ == 0)
                {
                    return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                }

                var socket = new TrackingSocket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                {
                    DualMode = false,
                };
                listenAttempts.Add(socket);
                return socket;
            },
        };

        client.Start();

        Assert.Equal(2, listenAttempts.Count);
        Assert.All(listenAttempts, socket => Assert.Equal(1, socket.DisposeCount));
    }

    [Fact]
    public void Start_DoesNotLatchStarted_WhenCommandSocketCreationFails()
    {
        var attempts = 0;
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            SocketFactory = () =>
            {
                if (attempts++ == 0)
                {
                    throw new SocketException((int)SocketError.AccessDenied);
                }

                return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            },
        };

        Assert.Throws<SocketException>(() => client.Start());
        Assert.False(client.ListeningForBroadcasts);

        client.Start();

        Assert.True(client.ListeningForBroadcasts);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Start_DisposesCommandSocketAndRecovers_WhenCommandBindFails()
    {
        var attempts = 0;
        TrackingSocket? failedCommand = null;
        var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            SocketFactory = () =>
            {
                if (attempts++ == 0)
                {
                    // Already bound so EnableBroadcast succeeds and Bind(IPAddress.Any, 0) deterministically throws SocketException.
                    failedCommand = new TrackingSocket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    failedCommand.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                    return failedCommand;
                }

                return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            },
        };

        try
        {
            Assert.Throws<SocketException>(() => client.Start());
            Assert.NotNull(failedCommand);
            Assert.Equal(1, failedCommand.DisposeCount);
            Assert.False(client.ListeningForBroadcasts);

            client.Start();

            Assert.True(client.ListeningForBroadcasts);
            Assert.Equal(3, attempts);
        }
        finally
        {
            client.Dispose();
        }

        Assert.Equal(1, failedCommand!.DisposeCount);
    }

    [Fact]
    public void Start_DisposesCommandSocketAndRecovers_WhenCommandConfigurationFails()
    {
        var attempts = 0;
        TrackingSocket? failedCommand = null;
        using var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            SocketFactory = () =>
            {
                if (attempts++ == 0)
                {
                    failedCommand = new TrackingSocket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
                    {
                        DualMode = false,
                    };
                    return failedCommand;
                }

                return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            },
        };

        Assert.Throws<SocketException>(() => client.Start());
        Assert.NotNull(failedCommand);
        Assert.Equal(1, failedCommand.DisposeCount);
        Assert.False(client.ListeningForBroadcasts);

        client.Start();

        Assert.True(client.ListeningForBroadcasts);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void Start_ThrowsObjectDisposedException_BeforeCreatingSocket_WhenDisposed()
    {
        var factoryCalls = 0;
        var client = new GoveeLanClient(NullLog.Instance, new GoveeLanOptions
        {
            ListenPort = FreeUdpPort(),
            UseMulticast = false,
            UseBroadcast = false,
        })
        {
            SocketFactory = () =>
            {
                factoryCalls++;
                return new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            },
        };

        client.Dispose();

        Assert.Throws<ObjectDisposedException>(() => client.Start());
        Assert.Equal(0, factoryCalls);
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private sealed class TrackingSocket(AddressFamily addressFamily, SocketType socketType, ProtocolType protocolType)
        : Socket(addressFamily, socketType, protocolType)
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposeCount);
            }

            base.Dispose(disposing);
        }
    }
}
