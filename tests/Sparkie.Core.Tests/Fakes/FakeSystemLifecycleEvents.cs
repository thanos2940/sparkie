using Sparkie.Core.Engine;

namespace Sparkie.Core.Tests.Fakes;

/// <summary>Wakes the PC or changes its displays on demand.</summary>
public sealed class FakeSystemLifecycleEvents : ISystemLifecycleEvents
{
    public event Action? RecoverySuggested;

    public event Action? DisplaysChanged;

    public bool Disposed { get; private set; }

    public int SubscriberCount =>
        (RecoverySuggested?.GetInvocationList().Length ?? 0) + (DisplaysChanged?.GetInvocationList().Length ?? 0);

    public void Recover() => RecoverySuggested?.Invoke();

    public void ChangeDisplays() => DisplaysChanged?.Invoke();

    public void Dispose() => Disposed = true;
}
