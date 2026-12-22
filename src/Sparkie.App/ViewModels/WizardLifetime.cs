namespace Sparkie.App.ViewModels;

/// <summary>
/// Manages closed/disposed state and cancellation teardown for interactive hardware wizard view models.
/// </summary>
internal sealed class WizardLifetime : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private bool _closed;
    private bool _disposed;

    public bool IsClosed => _closed || _disposed;

    public bool IsDisposed => _disposed;

    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// Marks the wizard closed and cancels its lifetime token on the first call.
    /// Returns <see langword="false"/> if the wizard was already closed or disposed.
    /// </summary>
    public bool TryClose()
    {
        if (_closed)
        {
            return false;
        }

        _closed = true;
        if (!_disposed)
        {
            _cts.Cancel();
        }

        return true;
    }

    /// <summary>
    /// Marks the wizard closed and asynchronously cancels its lifetime token on the first call.
    /// Returns <see langword="false"/> if the wizard was already closed or disposed.
    /// </summary>
    public async Task<bool> TryCloseAsync()
    {
        if (_closed)
        {
            return false;
        }

        _closed = true;
        if (!_disposed)
        {
            await _cts.CancelAsync();
        }

        return true;
    }

    public void Dispose() => Dispose(onDispose: null);

    /// <summary>
    /// Idempotently closes and disposes the lifetime, invoking an optional cleanup callback before cancelling
    /// and disposing the underlying <see cref="CancellationTokenSource"/>.
    /// </summary>
    public void Dispose(Action? onDispose)
    {
        if (_disposed)
        {
            return;
        }

        _closed = true;
        _disposed = true;
        try
        {
            onDispose?.Invoke();
        }
        finally
        {
            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
