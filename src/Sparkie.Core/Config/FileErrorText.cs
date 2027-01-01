namespace Sparkie.Core.Config;

/// <summary>Plain-language reasons for file errors. Exception messages name full paths, which belong in the log only.</summary>
public static class FileErrorText
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int HandleDiskFull = unchecked((int)0x80070027);
    private const int DiskFull = unchecked((int)0x80070070);

    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            UnauthorizedAccessException => "Sparkie doesn't have permission to use that file or folder.",
            DirectoryNotFoundException => "the folder wasn't found.",
            FileNotFoundException => "the file wasn't found.",
            PathTooLongException => "the file's path is too long.",
            IOException { HResult: SharingViolation or LockViolation } => "another app is using the file.",
            IOException { HResult: DiskFull or HandleDiskFull } => "the disk is full.",
            _ => "the file couldn't be read or written. Open the log for details.",
        };
    }
}
