using System.Diagnostics;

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
    {
        Spacing = spacing < TimeSpan.Zero ? TimeSpan.Zero : spacing;
    }

    public TimeSpan Spacing { get; }

    /// <summary>Runs <paramref name="send"/> once the previous send is at least <see cref="Spacing"/> ago. Sends run in call order.</summary>
    public async ValueTask<T> SendAsync<T>(Func<T> send, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _turn.WaitAsync(ct).ConfigureAwait(false);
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

            var result = send();
            _lastSend = Stopwatch.GetTimestamp();
            _sent = true;
            return result;
        }
        finally
        {
            try
            {
                _turn.Release();
            }
            catch (ObjectDisposedException)
            {
            }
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
