namespace Sparkie.Core.Capture;

/// <summary>Windows refuses to capture the selected window, although it is open. Waiting for it to appear won't help.</summary>
public sealed class WindowCaptureRejectedException(string message, Exception innerException)
    : InvalidOperationException(message, innerException)
{
    private const int AccessDenied = unchecked((int)0x80070005);

    /// <summary>
    /// Tells a window that can't be captured from one that merely went away. Returns null when the window is closed or
    /// minimised, which is normal and solved by waiting for it.
    /// </summary>
    internal static WindowCaptureRejectedException? TryCreate(Exception failure, string windowLabel, bool isWindowAlive, bool isWindowMinimized)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (!isWindowAlive)
        {
            return null;
        }

        if (IsAccessDenied(failure))
        {
            return new WindowCaptureRejectedException(
                $"Windows doesn't let Sparkie see \"{windowLabel}\", because it runs as administrator or is protected. Run Sparkie as administrator too, or choose another target in Settings.",
                failure);
        }

        return isWindowMinimized
            ? null
            : new WindowCaptureRejectedException(
                $"Windows couldn't capture \"{windowLabel}\" ({failure.Message.Trim()}). Try capturing the whole display instead, in Settings.",
                failure);
    }

    private static bool IsAccessDenied(Exception? failure)
    {
        for (; failure is not null; failure = failure.InnerException)
        {
            if (failure is UnauthorizedAccessException || failure.HResult == AccessDenied)
            {
                return true;
            }
        }

        return false;
    }
}
