using System.Net;
using System.Security.Cryptography;
using System.Text;
using Sparkie.Core.Config;
using Sparkie.Core.Updates;
using Xunit;

namespace Sparkie.Core.Tests;

public class UpdateClientTests
{
    [Theory]
    [InlineData("v0.2.0", 0, 2, 0)]
    [InlineData("V1.4.2", 1, 4, 2)]
    [InlineData("1.2", 1, 2, 0)]
    [InlineData("v0.3.0-beta.1+abc", 0, 3, 0)]
    public void TryParseVersion_ParsesValidTags(string tag, int major, int minor, int build)
    {
        Assert.True(GitHubReleaseClient.TryParseVersion(tag, out var parsed));
        Assert.Equal(new Version(major, minor, build), parsed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("v-invalid")]
    public void TryParseVersion_RejectsInvalidTags(string? tag)
    {
        Assert.False(GitHubReleaseClient.TryParseVersion(tag, out _));
    }

    [Fact]
    public async Task CheckForUpdateAsync_DetectsNewerRelease_AndIgnoresSameOlderDraftPrereleaseOr404()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new FakeUpdateHandler();
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);

        // 404 (no releases published yet)
        handler.StatusCode = HttpStatusCode.NotFound;
        var none = await client.CheckForUpdateAsync(new Version(0, 1, 0), ct);
        Assert.False(none.IsUpdateAvailable);
        Assert.Null(none.Release);

        // Newer release with Sparkie.exe + sha256
        handler.StatusCode = HttpStatusCode.OK;
        handler.ReleaseJson = BuildReleaseJson("v0.2.0", draft: false, prerelease: false);
        var newer = await client.CheckForUpdateAsync(new Version(0, 1, 0), ct);
        Assert.True(newer.IsUpdateAvailable);
        Assert.NotNull(newer.Release);
        Assert.Equal(new Version(0, 2, 0), newer.Release!.Version);
        Assert.Equal("https://example.test/Sparkie.exe", newer.Release.DownloadUrl);
        Assert.Equal("https://example.test/Sparkie.exe.sha256", newer.Release.ChecksumUrl);

        // Same version -> up to date
        var same = await client.CheckForUpdateAsync(new Version(0, 2, 0), ct);
        Assert.False(same.IsUpdateAvailable);

        // Draft or prerelease -> ignored
        handler.ReleaseJson = BuildReleaseJson("v0.9.0", draft: true, prerelease: false);
        Assert.False((await client.CheckForUpdateAsync(new Version(0, 1, 0), ct)).IsUpdateAvailable);

        handler.ReleaseJson = BuildReleaseJson("v0.9.0-rc1", draft: false, prerelease: true);
        Assert.False((await client.CheckForUpdateAsync(new Version(0, 1, 0), ct)).IsUpdateAvailable);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_VerifiesPeHeaderAndSha256_AndRejectsTamperedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = new byte[4096];
        payload[0] = 0x4D; // 'M'
        payload[1] = 0x5A; // 'Z'
        for (var i = 2; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        var validHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var handler = new FakeUpdateHandler
        {
            ExeBytes = payload,
            ChecksumText = $"{validHash}  Sparkie.exe\n",
        };
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);

        var tempDir = Path.Combine(Path.GetTempPath(), "sparkie-update-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dest = Path.Combine(tempDir, "Sparkie-0.2.0.exe");
            var release = new UpdateRelease(
                new Version(0, 2, 0),
                "Sparkie v0.2.0",
                "https://example.test/release",
                "https://example.test/Sparkie.exe",
                payload.Length,
                "https://example.test/Sparkie.exe.sha256");

            double lastProgress = 0;
            var progress = new Progress<double>(p => lastProgress = p);
            await client.DownloadAndVerifyAsync(release, dest, progress, ct);
            Assert.True(File.Exists(dest));
            Assert.Equal(payload, await File.ReadAllBytesAsync(dest, ct));
            Assert.False(File.Exists(dest + ".tmp"));

            // Mismatched SHA-256 must throw and clean up .tmp
            handler.ChecksumText = new string('0', 64) + "  Sparkie.exe\n";
            var badDest = Path.Combine(tempDir, "bad-hash.exe");
            await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAndVerifyAsync(release, badDest, null, ct));
            Assert.False(File.Exists(badDest));
            Assert.False(File.Exists(badDest + ".tmp"));

            // Non-PE payload must throw
            handler.ExeBytes = Encoding.UTF8.GetBytes("not an exe");
            handler.ChecksumText = null;
            var noChecksumRelease = release with { ChecksumUrl = null };
            var nonPeDest = Path.Combine(tempDir, "non-pe.exe");
            await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAndVerifyAsync(noChecksumRelease, nonPeDest, null, ct));
            Assert.False(File.Exists(nonPeDest));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConfigStore_PersistsCheckForUpdatesOnLaunch_AndDefaultsTrueForLegacyJson()
    {
        var legacy = ConfigStore.Deserialize("{\"schemaVersion\":1}");
        Assert.True(legacy.CheckForUpdatesOnLaunch);

        var cfg = new AppConfig { CheckForUpdatesOnLaunch = false };
        var roundTripped = ConfigStore.Deserialize(ConfigStore.Serialize(cfg));
        Assert.False(roundTripped.CheckForUpdatesOnLaunch);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(16384)]
    public async Task DownloadAndVerifyAsync_ThrottlesProgressReportsAcrossSmallReads(int chunkSize)
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = CreatePePayload(4 * 1024 * 1024);
        var validHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var checksumRequested = false;

        var handler = new FakeUpdateHandler
        {
            ExeBytes = payload,
            ExeChunkSize = chunkSize,
            ChecksumText = $"{validHash}  Sparkie.exe\n",
            OnChecksumRequested = () => checksumRequested = true,
        };
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);

        var tempDir = Path.Combine(Path.GetTempPath(), "sparkie-throttle-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dest = Path.Combine(tempDir, "Sparkie-0.2.0.exe");
            var release = new UpdateRelease(
                new Version(0, 2, 0),
                "Sparkie v0.2.0",
                "https://example.test/release",
                "https://example.test/Sparkie.exe",
                payload.Length,
                "https://example.test/Sparkie.exe.sha256");

            var reports = new List<double>();
            var checksumRequestedBeforeCompletion = false;
            var progress = new SyncProgress<double>(value =>
            {
                if (value == 1.0)
                {
                    checksumRequestedBeforeCompletion = checksumRequested;
                }

                reports.Add(value);
            });

            await client.DownloadAndVerifyAsync(release, dest, progress, ct);

            Assert.True(File.Exists(dest));
            Assert.False(File.Exists(dest + ".tmp"));
            Assert.InRange(reports.Count, 3, 102);
            Assert.Equal(0.0, reports[0]);
            Assert.Equal(1.0, reports[^1]);
            Assert.Equal(1, reports.Count(r => r == 1.0));
            Assert.True(checksumRequestedBeforeCompletion);
            for (var i = 1; i < reports.Count; i++)
            {
                Assert.True(reports[i] >= reports[i - 1], $"Progress went backwards at index {i}: {reports[i - 1]} -> {reports[i]}");
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_UnknownLengthAndVerificationFailure_HandleProgressEdgeCases()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = CreatePePayload(256 * 1024);
        var validHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var handler = new FakeUpdateHandler
        {
            ExeBytes = payload,
            ExeChunkSize = 4096,
            OmitContentLength = true,
            ChecksumText = $"{validHash}  Sparkie.exe\n",
        };
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);

        var tempDir = Path.Combine(Path.GetTempPath(), "sparkie-edge-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dest = Path.Combine(tempDir, "Sparkie-unknown-len.exe");
            var unknownLengthRelease = new UpdateRelease(
                new Version(0, 2, 0),
                "Sparkie v0.2.0",
                "https://example.test/release",
                "https://example.test/Sparkie.exe",
                AssetSizeBytes: 0,
                "https://example.test/Sparkie.exe.sha256");

            var unknownLenReports = new List<double>();
            await client.DownloadAndVerifyAsync(unknownLengthRelease, dest, new SyncProgress<double>(unknownLenReports.Add), ct);
            Assert.Equal([1.0], unknownLenReports);

            // Verification failure must not emit 1.0 and must remove .tmp.
            handler.OmitContentLength = false;
            handler.ChecksumText = new string('0', 64) + "  Sparkie.exe\n";
            var badDest = Path.Combine(tempDir, "Sparkie-bad-hash.exe");
            var knownLengthRelease = unknownLengthRelease with { AssetSizeBytes = payload.Length };
            var failedReports = new List<double>();
            await Assert.ThrowsAsync<InvalidDataException>(
                () => client.DownloadAndVerifyAsync(knownLengthRelease, badDest, new SyncProgress<double>(failedReports.Add), ct));
            Assert.DoesNotContain(1.0, failedReports);
            Assert.False(File.Exists(badDest));
            Assert.False(File.Exists(badDest + ".tmp"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] CreatePePayload(int length)
    {
        var payload = new byte[length];
        payload[0] = 0x4D; // 'M'
        payload[1] = 0x5A; // 'Z'
        for (var i = 2; i < payload.Length; i++)
        {
            payload[i] = (byte)(i & 0xFF);
        }

        return payload;
    }

    private static string BuildReleaseJson(string tag, bool draft, bool prerelease) => $$"""
        {
          "tag_name": "{{tag}}",
          "name": "Sparkie {{tag}}",
          "body": "Release notes",
          "html_url": "https://example.test/releases/{{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "published_at": "2026-12-13T10:00:00Z",
          "assets": [
            {
              "name": "Sparkie.exe",
              "size": 4096,
              "browser_download_url": "https://example.test/Sparkie.exe"
            },
            {
              "name": "Sparkie.exe.sha256",
              "size": 77,
              "browser_download_url": "https://example.test/Sparkie.exe.sha256"
            }
          ]
        }
        """;

    private sealed class FakeUpdateHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        public string ReleaseJson { get; set; } = "{}";

        public byte[] ExeBytes { get; set; } = [];

        public int? ExeChunkSize { get; set; }

        public bool OmitContentLength { get; set; }

        public string? ChecksumText { get; set; }

        public Action? OnChecksumRequested { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (url.EndsWith("/releases/latest", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(StatusCode)
                {
                    Content = new StringContent(ReleaseJson, Encoding.UTF8, "application/json"),
                });
            }

            if (url.EndsWith("Sparkie.exe", StringComparison.OrdinalIgnoreCase))
            {
                HttpContent content;
                if (ExeChunkSize is { } chunkSize)
                {
                    content = new StreamContent(new ChunkedReadStream(ExeBytes, chunkSize, canSeek: !OmitContentLength));
                    if (!OmitContentLength)
                    {
                        content.Headers.ContentLength = ExeBytes.Length;
                    }
                }
                else
                {
                    content = new ByteArrayContent(ExeBytes);
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = content,
                });
            }

            if (url.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && ChecksumText is not null)
            {
                OnChecksumRequested?.Invoke();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ChecksumText, Encoding.UTF8, "text/plain"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunkSize, bool canSeek) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => canSeek;

        public override bool CanWrite => false;

        public override long Length => canSeek ? data.Length : throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => _position = checked((int)value);
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadCore(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadCore(buffer.Span));
        }

        private int ReadCore(Span<byte> destination)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(Math.Min(destination.Length, maxChunkSize), remaining);
            data.AsSpan(_position, toCopy).CopyTo(destination);
            _position += toCopy;
            return toCopy;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
