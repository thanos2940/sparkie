using Sparkie.Core.Ble;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>Base test double providing virtual defaults for <see cref="IBleLink"/> and <see cref="IBleLinkFactory"/>.</summary>
public abstract class BleLinkStubBase : IBleLink, IBleLinkFactory
{
    public virtual string Address { get; protected set; } = string.Empty;

    public virtual int MaxWriteLength => 20;

    public virtual double? ConnectionIntervalMs { get; init; }

    public virtual bool IsRadioConnecting => false;

    public event Action<byte[]>? Notification;

    public event Action? Disconnected;

    public virtual IBleLink Create(string address, bool highThroughput)
    {
        Address = address;
        return this;
    }

    public virtual Task PrepareAsync(CancellationToken ct) => Task.CompletedTask;

    public virtual Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

    public virtual void InvalidateCachedServices()
    {
    }

    public virtual void MarkIntentionalClose()
    {
    }

    public virtual Task<byte[]?> ReadVersionAsync(CancellationToken ct) => Task.FromResult<byte[]?>(null);

    public virtual Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => Task.CompletedTask;

    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    protected void RaiseNotification(byte[] data) => Notification?.Invoke(data);

    protected void RaiseDisconnected() => Disconnected?.Invoke();
}
