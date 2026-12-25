using System.Diagnostics;
using System.Net;

namespace Sparkie.Core.Lan;

/// <summary>
/// Sends datagrams to one light one at a time, at least <see cref="Spacing"/> apart. Govee firmware handles
/// one datagram at a time and silently drops one that arrives right behind another (a 0 ms gap loses the
/// second command, 5 ms is enough), so a status query or a re-arm sent next to a colour frame would
/// otherwise cost one of them.
/// </summary>
public sealed class DatagramPacer : IDisposable
{
    private static readonly TimeSpan OneMillisecond = TimeSpan.FromMilliseconds(1);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private long _lastSend;
    private bool _sent;
    private volatile bool _disposed;

    public DatagramPacer(TimeSpan spacing)
        : this(spacing, commandEndPoint: null, scanEndPoint: null)
    {
    }

    internal DatagramPacer(TimeSpan spacing, IPEndPoint? commandEndPoint, IPEndPoint? scanEndPoint = null)
    {
        Spacing = spacing < TimeSpan.Zero ? TimeSpan.Zero : spacing;
        CommandEndPoint = commandEndPoint;
        CommandSocketAddress = commandEndPoint?.Serialize();
        ScanEndPoint = scanEndPoint;
        ScanSocketAddress = scanEndPoint?.Serialize();
    }

    public TimeSpan Spacing { get; }

    /// <summary>Cached control-port endpoint for this light so steady-state sends don't allocate an <see cref="IPEndPoint"/> per packet.</summary>
    internal IPEndPoint? CommandEndPoint { get; }

    /// <summary>Pre-serialized socket address matching <see cref="CommandEndPoint"/> for zero-alloc <see cref="System.Net.Sockets.Socket.SendTo(ReadOnlySpan{byte}, System.Net.Sockets.SocketFlags, SocketAddress)"/>.</summary>
    internal SocketAddress? CommandSocketAddress { get; }

    /// <summary>Cached scan-port endpoint for direct probes to this light.</summary>
    internal IPEndPoint? ScanEndPoint { get; }

    /// <summary>Pre-serialized socket address matching <see cref="ScanEndPoint"/>.</summary>
    internal SocketAddress? ScanSocketAddress { get; }

    /// <summary>Runs <paramref name="send"/> once the previous send is at least <see cref="Spacing"/> ago. Sends run in call order.</summary>
    public ValueTask<T> SendAsync<T>(Func<T> send, CancellationToken ct = default) =>
        SendAsync(send, static callback => callback(), ct);

    /// <summary>
    /// Runs <paramref name="send"/> with <paramref name="state"/> once the previous send is at least <see cref="Spacing"/> ago.
    /// Completes synchronously with zero heap allocations when no wait is needed.
    /// </summary>
    internal ValueTask<TResult> SendAsync<TState, TResult>(TState state, Func<TState, TResult> send, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return ValueTask.FromException<TResult>(new ObjectDisposedException(nameof(DatagramPacer)));
        }

        if (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TResult>(ct);
        }

        bool acquired;
        try
        {
            acquired = _turn.Wait(0, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<TResult>(ct);
        }
        catch (ObjectDisposedException ex)
        {
            return ValueTask.FromException<TResult>(ex);
        }

        if (acquired && (!_sent || Spacing <= TimeSpan.Zero || Spacing - Stopwatch.GetElapsedTime(_lastSend) <= TimeSpan.Zero))
        {
            try
            {
                var result = send(state);
                _lastSend = Stopwatch.GetTimestamp();
                _sent = true;
                return ValueTask.FromResult(result);
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<TResult>(ex);
            }
            finally
            {
                ReleaseTurnSafe();
            }
        }

        return SendAsyncSlow(state, send, acquired, ct);
    }

    private async ValueTask<TResult> SendAsyncSlow<TState, TResult>(
        TState state,
        Func<TState, TResult> send,
        bool acquired,
        CancellationToken ct)
    {
        if (!acquired)
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            if (_sent)
            {
                // Checked against the stopwatch: a timer may wake a tick early or late, and only the real gap counts.
                TimeSpan wait;
                while ((wait = Spacing - Stopwatch.GetElapsedTime(_lastSend)) > TimeSpan.Zero)
                {
                    var rounded = TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds));
                    await Task.Delay(rounded < OneMillisecond ? OneMillisecond : rounded, ct).ConfigureAwait(false);
                }
            }

            var result = send(state);
            _lastSend = Stopwatch.GetTimestamp();
            _sent = true;
            return result;
        }
        finally
        {
            ReleaseTurnSafe();
        }
    }

    private void ReleaseTurnSafe()
    {
        try
        {
            _turn.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _turn.Dispose();
    }
}
