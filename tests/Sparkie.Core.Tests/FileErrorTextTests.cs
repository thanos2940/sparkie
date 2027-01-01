using Sparkie.Core.Config;
using Xunit;

namespace Sparkie.Core.Tests;

public sealed class FileErrorTextTests
{
    private const string SecretPath = @"C:\Users\someone\AppData\Roaming\Sparkie\config.json";

    public static TheoryData<Exception, string> Errors => new()
    {
        { new UnauthorizedAccessException($"Access to the path '{SecretPath}' is denied."), "permission" },
        { new DirectoryNotFoundException($"Could not find a part of the path '{SecretPath}'."), "folder" },
        { new FileNotFoundException($"Could not find file '{SecretPath}'."), "wasn't found" },
        { new PathTooLongException(SecretPath), "too long" },
        { new IOException($"'{SecretPath}' is in use.", unchecked((int)0x80070020)), "another app" },
        { new IOException($"'{SecretPath}': disk full.", unchecked((int)0x80070070)), "disk is full" },
        { new IOException($"Something else about {SecretPath}"), "Open the log" },
    };

    [Theory]
    [MemberData(nameof(Errors), DisableDiscoveryEnumeration = true)]
    public void Describe_gives_a_reason_without_the_path(Exception exception, string expected)
    {
        var text = FileErrorText.Describe(exception);
        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("someone", text, StringComparison.Ordinal);
        Assert.EndsWith(".", text, StringComparison.Ordinal);
    }
}
