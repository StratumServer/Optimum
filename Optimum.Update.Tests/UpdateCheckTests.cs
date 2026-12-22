using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using Optimum.Update;
using Xunit;

namespace Optimum.Update.Tests;

public sealed class UpdateCheckTests
{
    private const string ApiUrl = ReleaseFixture.Base + "api/releases/latest";
    private const string PageBaseUrl = "https://github.com/StratumServer/Optimum";

    private static HttpClient ClientFor(ReleaseFixture release, string? releaseJsonOverride = null, Func<string, HttpResponseMessage?>? intercept = null)
    {
        release.Served["api/releases/latest"] = Encoding.UTF8.GetBytes(releaseJsonOverride ?? release.ReleaseJson);
        return release.Client(intercept);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), "timed out waiting for the updater");
    }

    [Theory]
    [InlineData("1.22.8", "1.22.8", true)]
    [InlineData("1.22.8", "v1.22.8", true)]
    [InlineData("1.22.8", " 1.22.8 ", true)]
    [InlineData("1.22.8", "1.22.7", false)]
    [InlineData("1.23.0-rc.1", "1.23.0-rc.1", true)]
    [InlineData("1.23.0-rc.1", "1.23.0", false)]
    [InlineData("1.23.0-rc.1", "1.23.0-pre.4", false)]
    [InlineData("1.23.0", "1.23.0-rc.1", false)]
    [InlineData("1.23.0-pre.4", "1.23.0-pre.4", true)]
    [InlineData("1.23.0-pre.4", "1.23.0-pre.5", false)]
    public void ChecksGameVersionCompatibilityStrictlyAcrossStableAndPrerelease(string supportedGameVersion, string runningGameVersion, bool expectedAvailable)
    {
        using var release = new ReleaseFixture
        {
            Version = "0.4.13",
            Rid = "linux-x64",
            GameVersions = new[] { supportedGameVersion },
        }.Build();

        var logs = new List<string>();
        using HttpClient http = ClientFor(release);

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: runningGameVersion,
            hostRid: "linux-x64",
            environment: _ => null,
            log: logs.Add,
            cancellationToken: CancellationToken.None);

        if (expectedAvailable)
        {
            Assert.NotNull(result);
            Assert.Equal("0.4.13", result!.Version);
            Assert.Equal(PageBaseUrl + "/releases/tag/v0.4.13", result.ReleaseUrl);
            Assert.Equal(release.ManifestSha256, result.ManifestSha256);
            Assert.Equal(release.ManifestSize, result.ManifestSize);
            Assert.Equal(release.ArchiveSha256, result.ArchiveSha256);
            Assert.Equal(release.ArchiveSize, result.ArchiveSize);
            Assert.Equal(release.ManifestBytes, result.VerifiedManifestBytes);
            Assert.Empty(logs);
        }
        else
        {
            Assert.Null(result);
            string log = Assert.Single(logs);
            Assert.Contains("0.4.13", log);
            Assert.Contains(supportedGameVersion, log);
        }
    }

    [Fact]
    public void ManagedByEnvironmentShortCircuitsWithZeroNetworkRequests()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        int requests = 0;
        using HttpClient http = ClientFor(release, intercept: _ => { requests++; return null; });

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: name => name == OptimumUpdater.ManagedByEnvironmentVariable ? "RiftLauncher" : null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, requests);
    }

    [Fact]
    public void UpToDateInstallMakesZeroManifestRequests()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        int apiRequests = 0;
        int manifestRequests = 0;
        using HttpClient http = ClientFor(release, intercept: path =>
        {
            if (path == "api/releases/latest") apiRequests++;
            if (path.Contains("optimum-manifest-")) manifestRequests++;
            return null;
        });

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.13",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(1, apiRequests);
        Assert.Equal(0, manifestRequests);
    }

    [Fact]
    public void MissingAssetDigestsFailsClosedWithoutDownloadingManifest()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        string noDigestJson = release.ReleaseJson.Replace("\"sha256:" + release.ManifestSha256 + "\"", "null", StringComparison.Ordinal);
        int manifestRequests = 0;
        var logs = new List<string>();
        using HttpClient http = ClientFor(release, noDigestJson, path =>
        {
            if (path.Contains("optimum-manifest-")) manifestRequests++;
            return null;
        });

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: logs.Add,
            cancellationToken: CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, manifestRequests);
        Assert.Single(logs);
    }

    [Fact]
    public void TamperedManifestBytesFailClosed()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        byte[] tampered = (byte[])release.ManifestBytes.Clone();
        tampered[tampered.Length / 2] ^= 0x01;
        release.Served["v0.4.13/optimum-manifest-linux-x64.json"] = tampered;
        var logs = new List<string>();
        using HttpClient http = ClientFor(release);

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: logs.Add,
            cancellationToken: CancellationToken.None);

        Assert.Null(result);
        Assert.Single(logs);
    }

    [Fact]
    public void OversizedManifestBodyFailsClosed()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        release.Served["v0.4.13/optimum-manifest-linux-x64.json"] = release.ManifestBytes.Concat(new byte[64]).ToArray();
        var logs = new List<string>();
        using HttpClient http = ClientFor(release);

        UpdateCheckResult? result = OverlayStager.CheckForUpdate(
            http,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: logs.Add,
            cancellationToken: CancellationToken.None);

        Assert.Null(result);
        Assert.Single(logs);
    }

    [Fact]
    public void HttpApiOrReleaseBaseDowngradeFailsClosedWithZeroRequests()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        int requests = 0;
        using HttpClient http = ClientFor(release, intercept: _ => { requests++; return null; });

        UpdateCheckResult? httpApiResult = OverlayStager.CheckForUpdate(
            http,
            "http://releases.test/api/releases/latest",
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(httpApiResult);
        Assert.Equal(0, requests);

        int baseRequests = 0;
        using HttpClient http2 = ClientFor(release, intercept: _ =>
        {
            baseRequests++;
            return null;
        });

        UpdateCheckResult? httpBaseResult = OverlayStager.CheckForUpdate(
            http2,
            ApiUrl,
            "http://releases.test/",
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(httpBaseResult);
        Assert.Equal(0, baseRequests);

        UpdateCheckResult? httpPageResult = OverlayStager.CheckForUpdate(
            http2,
            ApiUrl,
            ReleaseFixture.Base,
            "http://github.com/StratumServer/Optimum",
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(httpPageResult);
        Assert.Equal(0, baseRequests);

        UpdateCheckResult? quotedPageResult = OverlayStager.CheckForUpdate(
            http2,
            ApiUrl,
            ReleaseFixture.Base,
            "https://github.com/StratumServer/Optimum\"onclick=\"x",
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(quotedPageResult);
        Assert.Equal(0, baseRequests);
    }

    [Fact]
    public void StalledHttpBodyUnblocksOnCancellationAndMidBodyIoErrorFailsClosedAsNetwork()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        var logs = new List<string>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using HttpClient stalledHttp = ClientFor(release, intercept: path =>
        {
            if (!path.Contains("optimum-manifest-")) return null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingReadStream()),
            };
        });

        UpdateCheckResult? stalled = OverlayStager.CheckForUpdate(
            stalledHttp,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: logs.Add,
            cancellationToken: cts.Token);

        Assert.Null(stalled);
        Assert.Single(logs);

        var ioLogs = new List<string>();
        using HttpClient ioFailHttp = ClientFor(release, intercept: path =>
        {
            if (!path.Contains("optimum-manifest-")) return null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingReadStream()),
            };
        });

        var stager = new OverlayStager(ioFailHttp, ReleaseFixture.Base);
        bool fetched = stager.TryFetchVerifiedManifest(
            release.Version,
            release.Rid,
            release.ManifestSha256,
            release.ManifestSize,
            release.ArchiveSha256,
            release.ArchiveSize,
            CancellationToken.None,
            out _,
            out _,
            out int failure,
            out _);

        Assert.False(fetched);
        Assert.Equal(UpdateFailure.Network, failure);

        using HttpClient ioFailCheckHttp = ClientFor(release, intercept: path =>
        {
            if (!path.Contains("optimum-manifest-")) return null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FailingReadStream()),
            };
        });

        UpdateCheckResult? ioResult = OverlayStager.CheckForUpdate(
            ioFailCheckHttp,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: ioLogs.Add,
            cancellationToken: CancellationToken.None);

        Assert.Null(ioResult);
        Assert.Single(ioLogs);
    }

    [Fact]
    public void RejectsTrailingNewlinesAndNonAsciiDigitsInVersionsAndPreservesSpanTryParse()
    {
        Assert.False(OverlayManifest.IsValidVersion("0.4.13\n"));
        Assert.False(OverlayManifest.IsValidVersion("0.4.\u0663"));
        Assert.True(OverlayManifest.IsValidVersion("0.4.13"));

        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        ReadOnlySpan<byte> span = release.ManifestBytes;
        Assert.True(OverlayManifest.TryParse(span, out OverlayManifest? parsed, out string error), error);
        Assert.NotNull(parsed);
        Assert.True(parsed!.SupportsGameVersion("v1.22.8"));
        Assert.True(parsed.SupportsGameVersion(" 1.22.8 "));
        Assert.False(parsed.SupportsGameVersion("1.22.7"));

        // Manifest with trailing newline in sha256 must fail parsing.
        string badHashJson = Encoding.UTF8.GetString(release.ManifestBytes)
            .Replace("\"sha256:" + release.ArchiveSha256 + "\"", "\"sha256:" + release.ArchiveSha256 + "\\n\"", StringComparison.Ordinal);
        Assert.False(OverlayManifest.TryParse(Encoding.UTF8.GetBytes(badHashJson), out _, out _));
    }

    [Fact]
    public void HttpsToHttpRedirectDowngradeFailsClosed()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        using HttpClient httpFollowedDowngrade = ClientFor(release, intercept: path =>
        {
            if (!path.Contains("optimum-manifest-")) return null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(release.ManifestBytes),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, "http://downgraded.test/optimum-manifest-linux-x64.json"),
            };
        });

        var stager = new OverlayStager(httpFollowedDowngrade, ReleaseFixture.Base);
        bool fetched = stager.TryFetchVerifiedManifest(
            release.Version,
            release.Rid,
            release.ManifestSha256,
            release.ManifestSize,
            release.ArchiveSha256,
            release.ArchiveSize,
            CancellationToken.None,
            out OverlayManifest? manifest,
            out byte[]? bytes,
            out int failure,
            out string error);

        Assert.False(fetched);
        Assert.Null(manifest);
        Assert.Null(bytes);
        Assert.Equal(UpdateFailure.Network, failure);
        Assert.Contains("HTTPS", error);

        using HttpClient httpRedirect302 = ClientFor(release, intercept: path =>
        {
            if (!path.Contains("optimum-manifest-")) return null;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://downgraded.test/optimum-manifest-linux-x64.json");
            return redirect;
        });

        UpdateCheckResult? checkResult = OverlayStager.CheckForUpdate(
            httpRedirect302,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: "linux-x64",
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(checkResult);
    }

    [Theory]
    [InlineData(true, false, Architecture.X64, "win-x64")]
    [InlineData(false, true, Architecture.X64, "linux-x64")]
    [InlineData(false, false, Architecture.X64, null)]
    [InlineData(false, false, Architecture.Arm64, null)]
    [InlineData(false, true, Architecture.Arm64, null)]
    [InlineData(true, false, Architecture.Arm64, null)]
    public void HostRidResolutionCoversWindowsLinuxMacOsAndArm64(bool isWindows, bool isLinux, Architecture arch, string? expected)
    {
        Assert.Equal(expected, OverlayManifest.ResolveHostRid(isWindows, isLinux, arch));
    }

    [Fact]
    public void UnsupportedHostRidVerifiesGameVersionPassivelyWithoutOfferingOneClickStaging()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        using HttpClient httpCompatible = ClientFor(release);

        UpdateCheckResult? compatible = OverlayStager.CheckForUpdate(
            httpCompatible,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.8",
            hostRid: null,
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.NotNull(compatible);
        Assert.Equal("0.4.13", compatible!.Version);
        Assert.Equal("", compatible.ManifestSha256);
        Assert.Equal(0, compatible.ManifestSize);
        Assert.Equal("", compatible.ArchiveSha256);
        Assert.Equal(0, compatible.ArchiveSize);
        Assert.Null(compatible.VerifiedManifestBytes);

        // Feeding passive result into updater keeps IsSupported false and Phase Idle while still notifying UI.
        using var dir = new TempDir();
        var updater = new OptimumUpdater(dir.PatchedInstall(), "0.4.11", "1.22.8", "", () => release.Client(), ReleaseFixture.Base, _ => null);
        int notifications = 0;
        updater.StateChanged += () => notifications++;
        updater.OfferRelease(compatible.Version, compatible.ManifestSha256, compatible.ManifestSize, compatible.ArchiveSha256, compatible.ArchiveSize, compatible.VerifiedManifestBytes);
        Assert.False(updater.IsSupported(out string reason));
        Assert.Contains("platform", reason);
        Assert.Equal(UpdatePhase.Idle, updater.Phase);
        Assert.Equal(1, notifications);

        // On an incompatible game version, macOS / ARM64 also fails closed and hides the badge.
        using HttpClient httpIncompatible = ClientFor(release);
        UpdateCheckResult? incompatible = OverlayStager.CheckForUpdate(
            httpIncompatible,
            ApiUrl,
            ReleaseFixture.Base,
            PageBaseUrl,
            installedVersion: "0.4.11",
            runningGameVersion: "1.22.7",
            hostRid: null,
            environment: _ => null,
            log: null,
            cancellationToken: CancellationToken.None);

        Assert.Null(incompatible);
    }

    [Fact]
    public async Task PreStagedOverlayForAnotherGameVersionIsNotOfferedAsStagedAndTerminalFailureBlocksRetry()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        using var dir = new TempDir();
        string game = dir.PatchedInstall();

        // Stage while running 1.22.8.
        StageResult stagedOn1228 = new OverlayStager(release.Client(), ReleaseFixture.Base).Stage(
            game, "0.4.11", "1.22.8", release.Rid, release.Version,
            release.ManifestSha256, release.ManifestSize, release.ArchiveSha256, release.ArchiveSize,
            null, CancellationToken.None);
        Assert.True(stagedOn1228.Ok, stagedOn1228.Message);

        // Now run on 1.22.7: OfferRelease must NOT transition to UpdatePhase.Staged.
        int httpRequests = 0;
        var updater = new OptimumUpdater(game, "0.4.11", "1.22.7", release.Rid,
            () => release.Client(_ => { Interlocked.Increment(ref httpRequests); return null; }),
            ReleaseFixture.Base, _ => null);

        updater.OfferRelease(release.Version, release.ManifestSha256, release.ManifestSize, release.ArchiveSha256, release.ArchiveSize);
        Assert.NotEqual(UpdatePhase.Staged, updater.Phase);
        Assert.Null(updater.StagedDirectory);
        Assert.Equal(UpdatePhase.Available, updater.Phase);

        // Staging fails with terminal UnsupportedGameVersion.
        updater.BeginStaging();
        await WaitFor(() => updater.Phase == UpdatePhase.Failed);
        Assert.Equal(UpdateFailure.UnsupportedGameVersion, updater.LastFailure);
        Assert.True(UpdateFailure.IsTerminal(updater.LastFailure));
        int requestsAfterFirstAttempt = Volatile.Read(ref httpRequests);
        Assert.True(requestsAfterFirstAttempt >= 1);

        // Retrying BeginStaging on a terminal failure is refused with zero extra network calls.
        updater.BeginStaging();
        await Task.Delay(50);
        Assert.Equal(UpdatePhase.Failed, updater.Phase);
        Assert.Equal(UpdateFailure.UnsupportedGameVersion, updater.LastFailure);
        Assert.Equal(requestsAfterFirstAttempt, Volatile.Read(ref httpRequests));

        // Re-offering the same version does not clear the terminal failure back to Available.
        updater.OfferRelease(release.Version, release.ManifestSha256, release.ManifestSize, release.ArchiveSha256, release.ArchiveSize);
        Assert.Equal(UpdatePhase.Failed, updater.Phase);
        Assert.Equal(UpdateFailure.UnsupportedGameVersion, updater.LastFailure);

        // Coherent UI snapshot reports the exact terminal failure state.
        updater.GetUiState(out int phase, out string target, out _, out int lastFailure);
        Assert.Equal(UpdatePhase.Failed, phase);
        Assert.Equal("0.4.13", target);
        Assert.Equal(UpdateFailure.UnsupportedGameVersion, lastFailure);
    }

    [Fact]
    public async Task PrefetchedVerifiedManifestBytesAvoidDuplicateManifestDownloadAndRejectTampering()
    {
        using var release = new ReleaseFixture { Version = "0.4.13", Rid = "linux-x64", GameVersions = new[] { "1.22.8" } }.Build();
        using var dir = new TempDir();
        string game = dir.PatchedInstall();

        int manifestRequests = 0;
        int archiveRequests = 0;
        var updater = new OptimumUpdater(game, "0.4.11", "1.22.8", release.Rid,
            () => release.Client(path =>
            {
                if (path.Contains("optimum-manifest-")) Interlocked.Increment(ref manifestRequests);
                if (path.EndsWith(".tar.gz")) Interlocked.Increment(ref archiveRequests);
                return null;
            }),
            ReleaseFixture.Base, _ => null);

        updater.OfferRelease(release.Version, release.ManifestSha256, release.ManifestSize,
            release.ArchiveSha256, release.ArchiveSize, release.ManifestBytes);
        updater.BeginStaging();
        await WaitFor(() => updater.Phase is UpdatePhase.Staged or UpdatePhase.Failed);

        Assert.Equal(UpdatePhase.Staged, updater.Phase);
        Assert.Equal(0, manifestRequests);
        Assert.Equal(1, archiveRequests);

        // Tampered prefetched bytes must be rejected by Stage and re-fetched over HTTPS instead of trusted.
        using var dir2 = new TempDir();
        byte[] tampered = (byte[])release.ManifestBytes.Clone();
        tampered[0] ^= 0xFF;
        int fallbackManifestRequests = 0;
        StageResult staged = new OverlayStager(
            release.Client(path => { if (path.Contains("optimum-manifest-")) fallbackManifestRequests++; return null; }),
            ReleaseFixture.Base)
            .Stage(dir2.PatchedInstall(), "0.4.11", "1.22.8", release.Rid, release.Version,
                release.ManifestSha256, release.ManifestSize, release.ArchiveSha256, release.ArchiveSize,
                null, CancellationToken.None, tampered);

        Assert.True(staged.Ok, staged.Message);
        Assert.Equal(1, fallbackManifestRequests);
    }

    private sealed class BlockingReadStream : Stream
    {
        private readonly ManualResetEventSlim _disposed = new(false);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            _disposed.Wait(TimeSpan.FromSeconds(5));
            throw new IOException("connection aborted");
        }

        protected override void Dispose(bool disposing)
        {
            _disposed.Set();
            base.Dispose(disposing);
        }
    }

    private sealed class FailingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset by peer");
    }
}
