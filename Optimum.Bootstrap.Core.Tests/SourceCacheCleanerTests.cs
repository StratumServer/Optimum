using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Optimum.Bootstrap.Core.Acquisition;
using Optimum.Bootstrap.Core.Build;
using Optimum.Bootstrap.Core.Platform;
using Xunit;

namespace Optimum.Bootstrap.Core.Tests;

public sealed class SourceCacheCleanerTests
{
    private const string ClientVersion = "1.22.8";

    private static OsKind HostOs =>
        OperatingSystem.IsWindows() ? OsKind.Windows
        : OperatingSystem.IsMacOS() ? OsKind.MacOs
        : OsKind.Linux;

    private static FakeSystemProbe HostProbeForCache(string cacheRoot)
    {
        var probe = new FakeSystemProbe
        {
            Os = HostOs,
            HomeDirectory = cacheRoot,
        };
        if (probe.Os == OsKind.Windows)
            probe.Environment["LOCALAPPDATA"] = cacheRoot;
        else if (probe.Os == OsKind.Linux)
            probe.Environment["XDG_CACHE_HOME"] = cacheRoot;
        return probe;
    }

    private sealed class RecordingObserver : IBuildObserver
    {
        public List<(LogLevel Level, string Message)> Logs { get; } = [];
        public void Phase(ProgressPhase phase, int percent, string detail) { }
        public void Log(LogLevel level, string message) => Logs.Add((level, message));
        public void RawOutput(bool isError, string line) { }
    }

    [Theory]
    [InlineData("src-v0.4.12", OsKind.Windows, true)]
    [InlineData("SRC-V0.4.12", OsKind.Windows, true)]
    [InlineData("SRC-V0.4.12", OsKind.MacOs, true)]
    [InlineData("src-v0.4.12.partial-abcd1234", OsKind.Linux, true)]
    [InlineData("src-v0.4.12.previous-abcd1234", OsKind.Linux, true)]
    [InlineData("src-dev", OsKind.MacOs, true)]
    [InlineData("src-", OsKind.Linux, false)]
    [InlineData("tools", OsKind.Windows, false)]
    [InlineData("logs", OsKind.Windows, false)]
    [InlineData("git", OsKind.Linux, false)]
    [InlineData("", OsKind.Linux, false)]
    public void ManagedEntryNameMatchesOnlyManagedSourceCachePrefixes(string name, OsKind os, bool expected)
    {
        Assert.Equal(expected, SourceCache.IsManagedEntryName(name, os));
    }

    [Fact]
    public void ManagedCheckoutPathAcceptsDirectManagedChildAcrossPlatformsAndRejectsDeveloperCheckout()
    {
        var winProbe = new FakeSystemProbe { Os = OsKind.Windows };
        winProbe.Environment["LOCALAPPDATA"] = @"C:\Users\tester\AppData\Local";

        Assert.True(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\Users\tester\AppData\Local\optimum\src-v0.4.13"));
        Assert.True(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\Users\tester\AppData\Local\Optimum\SRC-V0.4.13\"));
        Assert.False(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\Users\tester\AppData\Local\optimum\tools"));
        Assert.False(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\Users\tester\AppData\Local\optimum\src-v0.4.13\nested"));
        Assert.False(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\dev\optimum"));
        Assert.False(SourceCache.IsManagedCheckoutPath(winProbe, @"C:\Users\tester\AppData\Local\optimum\src-v0.4.13\..\..\elsewhere"));

        var macProbe = new FakeSystemProbe { Os = OsKind.MacOs, HomeDirectory = "/Users/Alice" };
        Assert.True(SourceCache.IsManagedCheckoutPath(macProbe, "/Users/alice/Library/Caches/Optimum/SRC-v0.4.13"));
        Assert.False(SourceCache.IsManagedCheckoutPath(macProbe, "/Users/Alice/Projects/Optimum"));

        var linuxProbe = new FakeSystemProbe { Os = OsKind.Linux, HomeDirectory = "/home/tester" };
        linuxProbe.Environment["XDG_CACHE_HOME"] = "/xdg/cache";

        Assert.True(SourceCache.IsManagedCheckoutPath(linuxProbe, "/xdg/cache/optimum/src-v0.4.13"));
        Assert.False(SourceCache.IsManagedCheckoutPath(linuxProbe, "/home/tester/Github/Optimum"));
    }

    [Fact]
    public void EmptyEnvironmentVariablesFallBackToDefaultCacheRoot()
    {
        var linuxProbe = new FakeSystemProbe { Os = OsKind.Linux, HomeDirectory = "/home/tester" };
        linuxProbe.Environment["XDG_CACHE_HOME"] = "";
        Assert.Equal("/home/tester/.cache/optimum", SourceCache.ContainerDirectory(linuxProbe));
        Assert.Equal("/home/tester/.cache/optimum", SourceCache.ContainerDirectory(linuxProbe, overrideRoot: "   "));

        var winProbe = new FakeSystemProbe { Os = OsKind.Windows, HomeDirectory = @"C:\Users\tester" };
        winProbe.Environment["LOCALAPPDATA"] = "  ";
        Assert.Equal(@"C:\Users\tester\AppData\Local\optimum", SourceCache.ContainerDirectory(winProbe));
    }

    [Fact]
    public void PrunePreviousVersionsRemovesOldCachesAndStaleOrphansWhileKeepingActiveAndTools()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-prune-test").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string container = SourceCache.ContainerDirectory(probe, tempRoot);
            string oldV1 = SourceCache.Directory(probe, "0.4.11", tempRoot);
            string oldV2 = SourceCache.Directory(probe, "0.4.12", tempRoot);
            string stalePartial = Path.Combine(container, "src-v0.4.12.partial-deadbeef");
            string freshPartial = Path.Combine(container, "src-v0.4.13.partial-12345678");
            string stalePrevious = Path.Combine(container, "src-v0.4.12.previous-cafebabe");
            string active = SourceCache.Directory(probe, "0.4.13", tempRoot);
            string toolsDir = Path.Combine(container, "tools", "git");
            string logsDir = Path.Combine(container, "logs");

            string restrictedDir = Path.Combine(oldV1, ".git", "objects", "pack");
            Directory.CreateDirectory(restrictedDir);
            Directory.CreateDirectory(oldV2);
            Directory.CreateDirectory(stalePartial);
            Directory.CreateDirectory(freshPartial);
            Directory.CreateDirectory(stalePrevious);
            Directory.CreateDirectory(active);
            Directory.CreateDirectory(toolsDir);
            Directory.CreateDirectory(logsDir);

            string readOnlyPack = Path.Combine(restrictedDir, "pack-1.idx");
            File.WriteAllBytes(readOnlyPack, new byte[4096]);
            MakeReadOnlyFileAndParent(readOnlyPack, restrictedDir);

            File.WriteAllBytes(Path.Combine(oldV2, "payload.bin"), new byte[8192]);
            File.WriteAllBytes(Path.Combine(stalePartial, "partial.bin"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(freshPartial, "cloning.bin"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(stalePrevious, "prev.bin"), new byte[512]);
            // Mark stale partial/previous older than the active staging grace window.
            DateTime oldTime = DateTime.UtcNow.AddHours(-2);
            Directory.SetLastWriteTimeUtc(stalePartial, oldTime);
            Directory.SetLastWriteTimeUtc(stalePrevious, oldTime);

            File.WriteAllText(Path.Combine(active, "forks.json"), "{}");
            File.WriteAllText(Path.Combine(toolsDir, "git.exe"), "stub");
            File.WriteAllText(Path.Combine(logsDir, "session.log"), "ok");

            var observer = new RecordingObserver();
            SourceCacheCleanupResult result = SourceCacheCleaner.PrunePreviousVersions(
                probe, keepDirectory: active, overrideRoot: tempRoot, observer: observer);

            Assert.Equal(4, result.RemovedDirectories);
            Assert.Empty(result.FailedDirectories);
            Assert.False(Directory.Exists(oldV1));
            Assert.False(Directory.Exists(oldV2));
            Assert.False(Directory.Exists(stalePartial));
            Assert.False(Directory.Exists(stalePrevious));
            Assert.True(Directory.Exists(freshPartial));
            Assert.True(Directory.Exists(active));
            Assert.True(File.Exists(Path.Combine(active, "forks.json")));
            Assert.True(File.Exists(Path.Combine(toolsDir, "git.exe")));
            Assert.True(File.Exists(Path.Combine(logsDir, "session.log")));
            Assert.Contains(observer.Logs, l => l.Level == LogLevel.Info && l.Message.Contains("Removed 4 previous source caches."));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [Fact]
    public void PrunePreviousVersionsSkipsLockedInUseCheckout()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-prune-lock").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string lockedOld = SourceCache.Directory(probe, "0.4.12", tempRoot);
            string active = SourceCache.Directory(probe, "0.4.13", tempRoot);
            Directory.CreateDirectory(lockedOld);
            Directory.CreateDirectory(active);
            File.WriteAllText(Path.Combine(lockedOld, "marker.txt"), "busy");

            using IDisposable? held = SourceCacheCleaner.TryAcquireCheckoutLock(lockedOld);
            Assert.NotNull(held);

            var observer = new RecordingObserver();
            SourceCacheCleanupResult result = SourceCacheCleaner.PrunePreviousVersions(
                probe, keepDirectory: active, overrideRoot: tempRoot, observer: observer);

            Assert.Equal(0, result.RemovedDirectories);
            Assert.True(Directory.Exists(lockedOld));
            Assert.Contains(observer.Logs, l => l.Message.Contains("Skipped in-use source cache"));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [Fact]
    public void PrunePreviousVersionsPreservesMacOsKeepDirectoryAcrossCasingDifferences()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-macos-case").FullName;
        try
        {
            var macProbe = new FakeSystemProbe { Os = OsKind.MacOs, HomeDirectory = tempRoot };
            string container = SourceCache.ContainerDirectory(macProbe, tempRoot);
            string upperActive = Path.Combine(container, "SRC-V0.4.13");
            string lowerKeepArg = Path.Combine(container, "src-v0.4.13");
            Directory.CreateDirectory(upperActive);
            File.WriteAllText(Path.Combine(upperActive, "forks.json"), "{}");

            SourceCacheCleanupResult result = SourceCacheCleaner.PrunePreviousVersions(
                macProbe, keepDirectory: lowerKeepArg, overrideRoot: tempRoot);

            Assert.Equal(0, result.RemovedDirectories);
            Assert.True(Directory.Exists(upperActive));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [SymlinkFact]
    public void PrunePreviousVersionsSkipsSymbolicLinksAndDetectsTrailingSlashLinks()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-prune-symlink").FullName;
        string outside = Directory.CreateTempSubdirectory("optimum-prune-outside").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string container = SourceCache.ContainerDirectory(probe, tempRoot);
            Directory.CreateDirectory(container);

            string outsideFile = Path.Combine(outside, "precious.txt");
            File.WriteAllText(outsideFile, "do not delete");

            string symlinkEntry = Path.Combine(container, "src-v0.4.10");
            Directory.CreateSymbolicLink(symlinkEntry, outside);

            Assert.True(SourceCacheCleaner.IsReparsePointOrLink(symlinkEntry + Path.DirectorySeparatorChar));
            Assert.False(SourceCacheCleaner.IsReparsePointOrLink(Path.Combine(container, "does-not-exist")));

            var observer = new RecordingObserver();
            SourceCacheCleanupResult result = SourceCacheCleaner.PrunePreviousVersions(
                probe, keepDirectory: SourceCache.Directory(probe, "0.4.13", tempRoot), overrideRoot: tempRoot, observer: observer);

            Assert.Equal(0, result.RemovedDirectories);
            Assert.True(Directory.Exists(outside));
            Assert.True(File.Exists(outsideFile));
            Assert.Contains(observer.Logs, l => l.Level == LogLevel.Warn && l.Message.Contains("symbolic link"));
        }
        finally
        {
            CleanupTemp(tempRoot);
            CleanupTemp(outside);
        }
    }

    [Fact]
    public void CleanBuildArtifactsRemovesTransientOutputsIncludingLinuxArm64WhilePreservingCheckoutAndArchive()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-clean-artifacts").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string repo = SourceCache.Directory(probe, "0.4.13", tempRoot);

            Directory.CreateDirectory(Path.Combine(repo, "Optimum.Launcher", "bin", "Release"));
            Directory.CreateDirectory(Path.Combine(repo, "Optimum.Launcher", "obj"));
            Directory.CreateDirectory(Path.Combine(repo, "scripts"));
            File.WriteAllText(Path.Combine(repo, "forks.json"), "{}");
            File.WriteAllText(Path.Combine(repo, "Optimum.Launcher", "Optimum.Launcher.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(repo, "scripts", "bootstrap.sh"), "#!/bin/sh");
            File.WriteAllText(Path.Combine(repo, "scripts", "bootstrap.ps1"), "# ps1");
            File.WriteAllText(Path.Combine(repo, "scripts", "package.ps1"), "# ps1");

            string archivesDir = Path.Combine(repo, ".vanilla", "archives");
            Directory.CreateDirectory(archivesDir);
            string archiveFile = Path.Combine(archivesDir, "vs_client_linux-x64_1.22.8.tar.gz");
            File.WriteAllBytes(archiveFile, new byte[2048]);
            File.WriteAllText(archiveFile + ".meta", "2048\n\"etag\"\nSHA");

            Directory.CreateDirectory(Path.Combine(repo, ".vanilla", "win-x64", "vintagestory"));
            Directory.CreateDirectory(Path.Combine(repo, ".vanilla", "linux-arm64", "vintagestory"));
            Directory.CreateDirectory(Path.Combine(repo, ".baseline", "VintagestoryLib"));
            Directory.CreateDirectory(Path.Combine(repo, "build", "snapshot"));
            Directory.CreateDirectory(Path.Combine(repo, "VintagestoryApi"));
            Directory.CreateDirectory(Path.Combine(repo, "VSEssentials"));
            File.WriteAllBytes(Path.Combine(repo, ".vanilla", "win-x64", "vintagestory", "VintagestoryLib.dll"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(repo, ".vanilla", "linux-arm64", "vintagestory", "VintagestoryLib.dll"), new byte[4096]);
            File.WriteAllText(ExtractionCacheGuard.StampPath(repo), "{}");
            File.WriteAllText(Path.Combine(repo, ".bootstrap-complete"), "ok");
            File.WriteAllBytes(Path.Combine(repo, ".baseline", "VintagestoryLib", "Client.cs"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(repo, "build", "snapshot", "donor.dll"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(repo, "VintagestoryApi", "Api.cs"), new byte[512]);
            File.WriteAllBytes(Path.Combine(repo, "VSEssentials", "Mod.cs"), new byte[512]);
            File.WriteAllBytes(Path.Combine(repo, "Optimum.Launcher", "bin", "Release", "Optimum.dll"), new byte[2048]);
            File.WriteAllBytes(Path.Combine(repo, "Optimum.Launcher", "obj", "temp.cache"), new byte[512]);

            var observer = new RecordingObserver();
            SourceCacheCleanupResult result = SourceCacheCleaner.CleanBuildArtifacts(
                probe, repo + Path.DirectorySeparatorChar, overrideRoot: tempRoot, observer: observer);

            Assert.True(result.RemovedDirectories >= 8);
            Assert.Empty(result.FailedDirectories);
            Assert.Contains(observer.Logs, l => l.Message.Contains("verified client archive kept"));

            Assert.True(File.Exists(Path.Combine(repo, "forks.json")));
            Assert.True(File.Exists(Path.Combine(repo, "Optimum.Launcher", "Optimum.Launcher.csproj")));
            Assert.True(File.Exists(archiveFile));
            Assert.True(File.Exists(archiveFile + ".meta"));
            Assert.True(SourceCache.IsUsableCheckout(SystemProbe.Default, repo));

            Assert.False(File.Exists(ExtractionCacheGuard.StampPath(repo)));
            Assert.False(File.Exists(Path.Combine(repo, ".bootstrap-complete")));
            Assert.False(Directory.Exists(Path.Combine(repo, ".vanilla", "win-x64")));
            Assert.False(Directory.Exists(Path.Combine(repo, ".vanilla", "linux-arm64")));
            Assert.False(Directory.Exists(Path.Combine(repo, ".baseline")));
            Assert.False(Directory.Exists(Path.Combine(repo, "build")));
            Assert.False(Directory.Exists(Path.Combine(repo, "VintagestoryApi")));
            Assert.False(Directory.Exists(Path.Combine(repo, "VSEssentials")));
            Assert.False(Directory.Exists(Path.Combine(repo, "Optimum.Launcher", "bin")));
            Assert.False(Directory.Exists(Path.Combine(repo, "Optimum.Launcher", "obj")));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [SymlinkFact]
    public void CleanBuildArtifactsDoesNotFollowSymlinkedContainerOrVanillaOrBaseline()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-clean-symlink").FullName;
        string outsideVanilla = Directory.CreateTempSubdirectory("optimum-clean-out-vanilla").FullName;
        string outsideBaseline = Directory.CreateTempSubdirectory("optimum-clean-out-baseline").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string repo = SourceCache.Directory(probe, "0.4.13", tempRoot);
            Directory.CreateDirectory(repo);

            string outsideStamp = Path.Combine(outsideVanilla, "client-archive-verified.json");
            string outsidePayload = Path.Combine(outsideVanilla, "win-x64", "keep.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(outsidePayload)!);
            File.WriteAllText(outsideStamp, "{}");
            File.WriteAllText(outsidePayload, "keep");
            File.WriteAllText(Path.Combine(outsideBaseline, "keep.cs"), "keep");

            Directory.CreateSymbolicLink(Path.Combine(repo, ".vanilla"), outsideVanilla);
            Directory.CreateSymbolicLink(Path.Combine(repo, ".baseline"), outsideBaseline);

            SourceCacheCleaner.CleanBuildArtifacts(probe, repo, overrideRoot: tempRoot);

            Assert.True(File.Exists(outsideStamp));
            Assert.True(File.Exists(outsidePayload));
            Assert.True(File.Exists(Path.Combine(outsideBaseline, "keep.cs")));

            // Also verify a symlinked container itself is rejected.
            string linkedRoot = Directory.CreateTempSubdirectory("optimum-linked-container").FullName;
            try
            {
                FakeSystemProbe linkedProbe = HostProbeForCache(linkedRoot);
                Directory.CreateSymbolicLink(SourceCache.ContainerDirectory(linkedProbe, linkedRoot), outsideBaseline);
                string child = SourceCache.Directory(linkedProbe, "0.4.13", linkedRoot);
                Directory.CreateDirectory(Path.Combine(outsideBaseline, "src-v0.4.13", "build"));
                File.WriteAllText(Path.Combine(outsideBaseline, "src-v0.4.13", "build", "keep.dll"), "keep");

                SourceCacheCleanupResult res = SourceCacheCleaner.CleanBuildArtifacts(linkedProbe, child, overrideRoot: linkedRoot);
                Assert.Equal(0, res.RemovedDirectories);
                Assert.True(File.Exists(Path.Combine(outsideBaseline, "src-v0.4.13", "build", "keep.dll")));
            }
            finally
            {
                CleanupTemp(linkedRoot);
            }
        }
        finally
        {
            CleanupTemp(tempRoot);
            CleanupTemp(outsideVanilla);
            CleanupTemp(outsideBaseline);
        }
    }

    [Fact]
    public void CleanBuildArtifactsRefusesToTouchCheckoutOutsideManagedCacheContainer()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-dev-checkout").FullName;
        string devRepo = Path.Combine(tempRoot, "my-dev-repo");
        try
        {
            FakeSystemProbe probe = HostProbeForCache(Path.Combine(tempRoot, "cache"));
            Directory.CreateDirectory(Path.Combine(devRepo, ".baseline"));
            File.WriteAllText(Path.Combine(devRepo, ".baseline", "keep.cs"), "keep");

            SourceCacheCleanupResult result = SourceCacheCleaner.CleanBuildArtifacts(probe, devRepo);

            Assert.Equal(0, result.RemovedDirectories);
            Assert.True(File.Exists(Path.Combine(devRepo, ".baseline", "keep.cs")));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [Fact]
    public async Task ReusesVerifiedPinnedSiblingArchiveForHostPlatformBeforePruning()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-reuse-archive").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string oldRepo = SourceCache.Directory(probe, "0.4.12", tempRoot);
            string newRepo = SourceCache.Directory(probe, "0.4.13", tempRoot);
            Directory.CreateDirectory(oldRepo);
            Directory.CreateDirectory(newRepo);

            byte[] archiveBytes = CreateValidHostClientArchive(probe.Os, ClientVersion);
            string sha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
            string fileName = ClientArchiveAcquisition.ArchiveFileName(ClientVersion, probe.Os, probe.Arch);
            var pin = new VanillaArchivePin(archiveBytes.Length, sha256);

            string oldArchivesDir = Path.Combine(oldRepo, ".vanilla", "archives");
            Directory.CreateDirectory(oldArchivesDir);
            string oldArchivePath = Path.Combine(oldArchivesDir, fileName);
            await File.WriteAllBytesAsync(oldArchivePath, archiveBytes);
            await File.WriteAllTextAsync(oldArchivePath + ".meta", $"{archiveBytes.Length}\n\"etag-1\"\n{sha256}");

            var observer = new RecordingObserver();
            string? reused = await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, ClientVersion, pin, observer, CancellationToken.None, overrideRoot: tempRoot);

            string expectedNewPath = Path.Combine(newRepo, ".vanilla", "archives", fileName);
            Assert.Equal(expectedNewPath, reused);
            Assert.True(File.Exists(expectedNewPath));
            Assert.True(File.Exists(expectedNewPath + ".meta"));
            Assert.Equal(archiveBytes, await File.ReadAllBytesAsync(expectedNewPath));
            Assert.Contains(observer.Logs, l => l.Message.Contains("Reused verified Vintage Story 1.22.8 archive"));

            SourceCacheCleanupResult pruned = SourceCacheCleaner.PrunePreviousVersions(
                probe, keepDirectory: newRepo, overrideRoot: tempRoot, observer: observer);

            Assert.Equal(1, pruned.RemovedDirectories);
            Assert.False(Directory.Exists(oldRepo));
            Assert.True(File.Exists(expectedNewPath));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [Fact]
    public async Task RejectsInvalidVersionsUnpinnedArchivesLockedSiblingsAndTamperedPins()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-reject-reuse").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string oldRepo = SourceCache.Directory(probe, "0.4.12", tempRoot);
            string newRepo = SourceCache.Directory(probe, "0.4.13", tempRoot);
            Directory.CreateDirectory(oldRepo);
            Directory.CreateDirectory(newRepo);

            byte[] archiveBytes = CreateValidHostClientArchive(probe.Os, ClientVersion);
            string actualSha = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
            string fileName = ClientArchiveAcquisition.ArchiveFileName(ClientVersion, probe.Os, probe.Arch);
            var validPin = new VanillaArchivePin(archiveBytes.Length, actualSha);
            var wrongPin = new VanillaArchivePin(archiveBytes.Length, new string('0', 64));

            string oldArchivesDir = Path.Combine(oldRepo, ".vanilla", "archives");
            Directory.CreateDirectory(oldArchivesDir);
            string oldArchivePath = Path.Combine(oldArchivesDir, fileName);
            await File.WriteAllBytesAsync(oldArchivePath, archiveBytes);
            await File.WriteAllTextAsync(oldArchivePath + ".meta", $"{archiveBytes.Length}\n\"etag-1\"\n{actualSha}");

            // Traversal / malformed version rejected
            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, "../../1.22.8", validPin, null, CancellationToken.None, overrideRoot: tempRoot));
            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, "1.22..8", validPin, null, CancellationToken.None, overrideRoot: tempRoot));

            // Unpinned reuse rejected
            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, ClientVersion, pin: null, null, CancellationToken.None, overrideRoot: tempRoot));

            // Wrong pin rejected
            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, ClientVersion, wrongPin, null, CancellationToken.None, overrideRoot: tempRoot));

            // Locked sibling skipped
            using (IDisposable? held = SourceCacheCleaner.TryAcquireCheckoutLock(oldRepo))
            {
                Assert.NotNull(held);
                Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                    probe, newRepo, ClientVersion, validPin, null, CancellationToken.None, overrideRoot: tempRoot));
            }

            Assert.False(File.Exists(Path.Combine(newRepo, ".vanilla", "archives", fileName)));
        }
        finally
        {
            CleanupTemp(tempRoot);
        }
    }

    [SymlinkFact]
    public async Task RejectsSiblingOrTargetArchivesBehindSymbolicLinksWithoutCreatingOutsideDirs()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-reuse-symlink").FullName;
        string outside = Directory.CreateTempSubdirectory("optimum-reuse-outside").FullName;
        string outsideTarget = Directory.CreateTempSubdirectory("optimum-reuse-target-out").FullName;
        try
        {
            FakeSystemProbe probe = HostProbeForCache(tempRoot);
            string oldRepo = SourceCache.Directory(probe, "0.4.12", tempRoot);
            string newRepo = SourceCache.Directory(probe, "0.4.13", tempRoot);
            Directory.CreateDirectory(Path.Combine(oldRepo, ".vanilla"));
            Directory.CreateDirectory(newRepo);

            byte[] archiveBytes = CreateValidHostClientArchive(probe.Os, ClientVersion);
            string sha256 = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
            string fileName = ClientArchiveAcquisition.ArchiveFileName(ClientVersion, probe.Os, probe.Arch);
            var pin = new VanillaArchivePin(archiveBytes.Length, sha256);

            // Case 1: sibling .vanilla/archives is a symlink
            string outsideArchive = Path.Combine(outside, fileName);
            await File.WriteAllBytesAsync(outsideArchive, archiveBytes);
            await File.WriteAllTextAsync(outsideArchive + ".meta", $"{archiveBytes.Length}\n\"etag-1\"\n{sha256}");
            Directory.CreateSymbolicLink(Path.Combine(oldRepo, ".vanilla", "archives"), outside);

            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, ClientVersion, pin, null, CancellationToken.None, overrideRoot: tempRoot));

            // Case 2: real sibling archive, but target .vanilla is a symlink (must NOT create archives/ inside outsideTarget)
            Directory.Delete(Path.Combine(oldRepo, ".vanilla", "archives"), recursive: false);
            Directory.CreateDirectory(Path.Combine(oldRepo, ".vanilla", "archives"));
            await File.WriteAllBytesAsync(Path.Combine(oldRepo, ".vanilla", "archives", fileName), archiveBytes);
            await File.WriteAllTextAsync(Path.Combine(oldRepo, ".vanilla", "archives", fileName + ".meta"), $"{archiveBytes.Length}\n\"etag-1\"\n{sha256}");
            Directory.CreateSymbolicLink(Path.Combine(newRepo, ".vanilla"), outsideTarget);

            Assert.Null(await ClientArchiveAcquisition.TryReuseFromSiblingSourceCacheAsync(
                probe, newRepo, ClientVersion, pin, null, CancellationToken.None, overrideRoot: tempRoot));
            Assert.False(Directory.Exists(Path.Combine(outsideTarget, "archives")));
        }
        finally
        {
            CleanupTemp(tempRoot);
            CleanupTemp(outside);
            CleanupTemp(outsideTarget);
        }
    }

    private static byte[] CreateValidHostClientArchive(OsKind os, string version)
    {
        if (os == OsKind.Windows)
        {
            // Minimal valid PE header accepted by ClientArchiveAcquisition.ValidateWindowsInstaller.
            byte[] pe = new byte[256];
            pe[0] = (byte)'M';
            pe[1] = (byte)'Z';
            pe[0x3C] = 0x80;
            pe[0x80] = (byte)'P';
            pe[0x81] = (byte)'E';
            pe[0x82] = 0;
            pe[0x83] = 0;
            return pe;
        }

        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            WriteEntry(tar, "vintagestory/VintagestoryLib.dll", "lib");
            WriteEntry(tar, $"vintagestory/assets/version-{version}.txt", version);
        }

        return stream.ToArray();
    }

    private static void WriteEntry(TarWriter tar, string name, string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
        };
        tar.WriteEntry(entry);
    }

    private static void MakeReadOnlyFileAndParent(string filePath, string parentDir)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(filePath, File.GetAttributes(filePath) | FileAttributes.ReadOnly);
        }
        else
        {
            // Making the parent directory 0500 (no write) forces Directory.Delete to fail on the
            // first attempt on Unix, exercising the top-down ClearReadOnlyAttributes retry path.
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead);
            File.SetUnixFileMode(parentDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    private static void CleanupTemp(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        SourceCacheCleaner.TryDeleteDirectoryTree(directory, out _);
    }
}
