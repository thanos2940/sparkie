using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Sparkie.Core.Updates;

public sealed record UpdateRelease(
    Version Version,
    string Name,
    string ReleasePageUrl,
    string DownloadUrl,
    long AssetSizeBytes,
    string? ChecksumUrl);

public sealed record UpdateCheckResult(
    Version CurrentVersion,
    UpdateRelease? Release,
    bool IsUpdateAvailable);

/// <summary>
/// Checks GitHub Releases (<c>/repos/{owner}/{repo}/releases/latest</c>) for newer builds of Sparkie,
/// downloads the single-file executable, and verifies its PE header and optional SHA-256 checksum.
/// </summary>
public sealed class GitHubReleaseClient
{
    public const string DefaultOwner = "thanos2940";
    public const string DefaultRepo = "sparkie";
    public const string ExpectedAssetName = "Sparkie.exe";

    private const double ProgressStepDelta = 0.01;
    private const double ProgressTimedDelta = 0.001;
    private const long ProgressMinIntervalMs = 100;

    private readonly HttpClient _http;
    private readonly string _owner;
    private readonly string _repo;

    public GitHubReleaseClient(HttpClient http, string owner = DefaultOwner, string repo = DefaultRepo)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _owner = string.IsNullOrWhiteSpace(owner) ? DefaultOwner : owner.Trim();
        _repo = string.IsNullOrWhiteSpace(repo) ? DefaultRepo : repo.Trim();
    }

    public string LatestReleaseApiUrl => $"https://api.github.com/repos/{_owner}/{_repo}/releases/latest";

    public static Version CurrentAppVersion(Assembly assembly)
    {
        var raw = assembly.GetName().Version;
        return raw is null ? new Version(0, 0, 0) : NormalizeVersion(raw);
    }

    public static bool TryParseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var span = tag.AsSpan().Trim();
        if (span.Length > 0 && (span[0] == 'v' || span[0] == 'V'))
        {
            span = span[1..];
        }

        var suffixIdx = span.IndexOfAny('-', '+');
        if (suffixIdx >= 0)
        {
            span = span[..suffixIdx];
        }

        if (span.IsEmpty || !Version.TryParse(span, out var parsed) || parsed.Major < 0 || parsed.Minor < 0)
        {
            return false;
        }

        version = NormalizeVersion(parsed);
        return true;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(Version currentVersion, CancellationToken ct = default)
    {
        var normalizedCurrent = NormalizeVersion(currentVersion);
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new UpdateCheckResult(normalizedCurrent, null, false);
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = doc.RootElement;

        if (GetBool(root, "draft") || GetBool(root, "prerelease"))
        {
            return new UpdateCheckResult(normalizedCurrent, null, false);
        }

        var tag = GetString(root, "tag_name");
        if (!TryParseVersion(tag, out var latestVersion))
        {
            return new UpdateCheckResult(normalizedCurrent, null, false);
        }

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return new UpdateCheckResult(normalizedCurrent, null, false);
        }

        string? exeUrl = null;
        long exeSize = 0;
        string? fallbackExeUrl = null;
        long fallbackExeSize = 0;
        string? checksumUrl = null;

        foreach (var asset in assets.EnumerateArray())
        {
            var name = GetString(asset, "name");
            var url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0L;
            if (string.Equals(name, ExpectedAssetName, StringComparison.OrdinalIgnoreCase))
            {
                exeUrl = url;
                exeSize = size;
            }
            else if (fallbackExeUrl is null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                fallbackExeUrl = url;
                fallbackExeSize = size;
            }
            else if (string.Equals(name, ExpectedAssetName + ".sha256", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "sha256sums.txt", StringComparison.OrdinalIgnoreCase))
            {
                checksumUrl ??= url;
            }
        }

        exeUrl ??= fallbackExeUrl;
        if (exeUrl == fallbackExeUrl)
        {
            exeSize = fallbackExeSize;
        }

        if (string.IsNullOrWhiteSpace(exeUrl))
        {
            return new UpdateCheckResult(normalizedCurrent, null, false);
        }

        var release = new UpdateRelease(
            Version: latestVersion,
            Name: string.IsNullOrWhiteSpace(GetString(root, "name")) ? tag : GetString(root, "name"),
            ReleasePageUrl: GetString(root, "html_url"),
            DownloadUrl: exeUrl,
            AssetSizeBytes: exeSize,
            ChecksumUrl: checksumUrl);

        return new UpdateCheckResult(normalizedCurrent, release, latestVersion > normalizedCurrent);
    }

    public async Task DownloadAndVerifyAsync(
        UpdateRelease release,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = destinationPath + ".tmp";
        try
        {
            using (var response = await _http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? release.AssetSizeBytes;

                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long received = 0;
                var lastReportedFraction = 0.0;
                var lastReportTick = Environment.TickCount64;
                if (totalBytes > 0)
                {
                    progress?.Report(0.0);
                }

                while (true)
                {
                    var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (totalBytes > 0 && progress is not null)
                    {
                        var fraction = Math.Clamp((double)received / totalBytes, 0.0, 1.0);
                        if (fraction < 1.0)
                        {
                            var delta = fraction - lastReportedFraction;
                            if (delta >= ProgressStepDelta)
                            {
                                lastReportedFraction = fraction;
                                lastReportTick = Environment.TickCount64;
                                progress.Report(fraction);
                            }
                            else if (delta >= ProgressTimedDelta)
                            {
                                var now = Environment.TickCount64;
                                if (now - lastReportTick >= ProgressMinIntervalMs)
                                {
                                    lastReportedFraction = fraction;
                                    lastReportTick = now;
                                    progress.Report(fraction);
                                }
                            }
                        }
                    }
                }
            }

            await VerifyExecutableAsync(tempPath, release.ChecksumUrl, ct).ConfigureAwait(false);
            progress?.Report(1.0);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private async Task VerifyExecutableAsync(string filePath, string? checksumUrl, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        if (stream.Length < 2)
        {
            throw new InvalidDataException("Downloaded update file is empty or truncated.");
        }

        var header = new byte[2];
        var read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
        if (read < 2 || header[0] != 0x4D || header[1] != 0x5A) // "MZ"
        {
            throw new InvalidDataException("Downloaded update is not a valid Windows executable.");
        }

        if (string.IsNullOrWhiteSpace(checksumUrl))
        {
            return;
        }

        var checksumText = await _http.GetStringAsync(checksumUrl, ct).ConfigureAwait(false);
        var expectedHash = ExtractSha256(checksumText, ExpectedAssetName);
        if (expectedHash is null)
        {
            throw new InvalidDataException("Release checksum file did not contain a valid SHA-256 hash.");
        }

        stream.Position = 0;
        var actualBytes = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var actualHash = Convert.ToHexString(actualBytes);
        if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Update checksum mismatch (expected {expectedHash}, got {actualHash}).");
        }
    }

    internal static string? ExtractSha256(string text, string assetName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string? firstValid = null;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = rawLine.Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                if (IsHexSha256(token))
                {
                    firstValid ??= token;
                    if (rawLine.Contains(assetName, StringComparison.OrdinalIgnoreCase))
                    {
                        return token;
                    }
                }
            }
        }

        return firstValid;
    }

    private static bool IsHexSha256(string s)
    {
        if (s.Length != 64)
        {
            return false;
        }

        foreach (var ch in s)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    private static string GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() ?? string.Empty : string.Empty;

    private static bool GetBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.True;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
