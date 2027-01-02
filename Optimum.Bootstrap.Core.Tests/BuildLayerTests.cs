using System.Runtime.InteropServices;
using Optimum.Bootstrap.Core.Acquisition;
using Optimum.Bootstrap.Core;
using Optimum.Bootstrap.Core.Build;
using Optimum.Bootstrap.Core.Install;
using Optimum.Bootstrap.Core.Platform;
using Xunit;

namespace Optimum.Bootstrap.Core.Tests;

public class CapabilitiesTests
{
    [Fact]
    public void ReportsThePinnedVersionBridgeVersionsAndPatchSets()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
        probe.AddDirectory("/repo/patches-1.22.6-bridge");
        probe.AddDirectory("/repo/patches/vsapi");
        probe.AddDirectory("/repo/patches/runtime");

        EngineCapabilities caps = Capabilities.Read(probe, "/repo");

        Assert.Equal("1.22.7", caps.PinnedVersion);
        Assert.Equal(["1.22.7", "1.22.6"], caps.SupportedVersions);
        Assert.Equal(["runtime", "vsapi"], caps.PatchSets);
    }

    [Fact]
    public void DeduplicatesBridgeDirectoryMatchingThePinnedVersion()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.8", "vintageStorySourceVersion": "1.22.7" }""");
        probe.AddDirectory("/repo/patches-1.22.8-bridge");

        EngineCapabilities caps = Capabilities.Read(probe, "/repo");

        Assert.Equal("1.22.8", caps.PinnedVersion);
        Assert.Equal(["1.22.8"], caps.SupportedVersions);
    }

    [Fact]
    public void OrdersAlternateBridgeVersionsByNumericVersionDescending()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.10" }""");
        probe.AddDirectory("/repo/patches-1.22.2-bridge");
        probe.AddDirectory("/repo/patches-1.22.9-bridge");
        probe.AddDirectory("/repo/patches-1.22.10-bridge");

        EngineCapabilities caps = Capabilities.Read(probe, "/repo");

        Assert.Equal("1.22.10", caps.PinnedVersion);
        Assert.Equal(["1.22.10", "1.22.9", "1.22.2"], caps.SupportedVersions);
    }

    [Fact]
    public void FallsBackWhenForksJsonIsMissing()
    {
        Assert.Equal("1.23.0-rc.1", Capabilities.Read(new FakeSystemProbe(), "/repo").PinnedVersion);
    }
}

public class PackageLayoutTests
{
    [Fact]
    public void AcceptsADirectoryWithALauncherAndTheOptimumMarker()
    {
        var probe = new FakeSystemProbe();
        probe.AddDirectory("/pkg");
        probe.AddFile("/pkg/run.sh");
        probe.AddDirectory("/pkg/.optimum");

        Assert.True(PackageLayout.Validate(probe, "/pkg").Ok);
    }

    [Fact]
    public void FlagsAMissingMarkerDirectory()
    {
        var probe = new FakeSystemProbe();
        probe.AddDirectory("/pkg");
        probe.AddFile("/pkg/Optimum");

        PackageLayoutResult result = PackageLayout.Validate(probe, "/pkg");
        Assert.False(result.Ok);
        Assert.Contains(result.Problems, p => p.Contains(".optimum"));
    }

    [Fact]
    public void FlagsAMissingDirectory()
    {
        Assert.False(PackageLayout.Validate(new FakeSystemProbe(), "/nowhere").Ok);
    }
}

public class InstallManifestTests
{
    [Fact]
    public void RoundTrips()
    {
        var manifest = new InstallManifest
        {
            OptimumVersion = "0.3.14",
            InstalledAtUtc = DateTimeOffset.Parse("2026-08-27T12:00:00Z"),
            InstallDirectory = "/home/tester/games/optimum",
            DataPath = "/home/tester/.config/VintagestoryData",
            Launcher = "/home/tester/games/optimum/optimum-launch.sh",
            Entries = ["run.sh", "assets", ".optimum"],
        };

        InstallManifest? back = InstallManifest.Deserialize(manifest.Serialize());

        Assert.NotNull(back);
        Assert.Equal(manifest.OptimumVersion, back!.OptimumVersion);
        Assert.Equal(manifest.Entries, back.Entries);
        Assert.Equal(manifest.DataPath, back.DataPath);
    }

    [Fact]
    public void DeserializeReturnsNullOnGarbage()
    {
        Assert.Null(InstallManifest.Deserialize("{ not json"));
    }
}

public class BootstrapFailureClassifierTests
{
    [Theory]
    [InlineData("error: patch failed: build/Vintagestory/foo.cs:12")]
    [InlineData("Checking patch ...\nhunk #3 FAILED at 210")]
    [InlineData("Saved rejects in patches/vsapi/0007-x.patch.rej")]
    [InlineData("error: patches/vssurvivalmod/0002-thing.patch: No such file")]
    public void PatchDiagnosticsClassifyAsPatchConflict(string output)
    {
        Assert.Equal(FailureReason.PatchConflict, BootstrapFailureClassifier.Classify(output));
    }

    [Theory]
    [InlineData("curl: (22) The requested URL returned error: 404")]
    [InlineData("ilspycmd: could not decompile VintagestoryLib.dll")]
    [InlineData("")]
    public void EverythingElseClassifiesAsDecompileFailed(string output)
    {
        Assert.Equal(FailureReason.DecompileFailed, BootstrapFailureClassifier.Classify(output));
    }
}

public class ScriptBuildDriverPreconditionTests
{
    private static FakeSystemProbe ReadyProbe()
    {
        var probe = new FakeSystemProbe();
        probe.Path.Add("/usr/bin");
        foreach (string tool in new[] { "git", "perl", "python3", "curl", "tar", "chmod", "pwsh", "bash" })
            probe.AddFile($"/usr/bin/{tool}");
        probe.AddFile("/lib64/ld-linux-x86-64.so.2");
        probe.Environment["OPTIMUM_DOTNET_CANDIDATES"] = "/usr/bin/dotnet";
        probe.AddFile("/usr/bin/dotnet");
        probe.OnCommand("/usr/bin/dotnet", "--list-sdks", "10.0.100 [/x]\n");
        probe.OnCommand("/usr/bin/dotnet", "--version", "10.0.100\n");
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
        return probe;
    }

    [Fact]
    public async Task RefusesWithBadInputWhenRequiredToolsAreMissing()
    {
        var probe = new FakeSystemProbe();
        probe.Environment["OPTIMUM_DOTNET_CANDIDATES"] = "/absent/dotnet";
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");

        BuildResult result = await new ScriptBuildDriver(probe).RunAsync(
            new BuildRequest("/repo", "/tmp/does-not-run"), NullBuildObserver.Instance, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(FailureReason.BadInput, result.Reason);
        Assert.Contains(".NET SDK", result.Message);
    }

    [Fact]
    public async Task RefusesAnOutputDirectoryThatHoldsOnlyASubdirectory()
    {
        FakeSystemProbe probe = ReadyProbe();
        probe.AddDirectory("/out");
        probe.AddDirectory("/out/Optimum-v0.3.13-linux-x64");

        BuildResult result = await new ScriptBuildDriver(probe).RunAsync(
            new BuildRequest("/repo", "/out"), NullBuildObserver.Instance, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(FailureReason.OutputExists, result.Reason);
    }

    [Fact]
    public async Task AnUnspawnableStepExecutableFailsTheBuildInsteadOfHangingTheWizard()
    {
        // A Windows-shaped probe whose PowerShell "exists" only on the fake
        // PATH: the build passes preconditions, then RunStep tries to spawn a
        // real `powershell` that is not on this (Linux) test host. The spawn
        // failure must come back as a classified BuildResult, not an exception.
        string root = Path.Combine(Path.GetTempPath(), "optimum-spawn-" + Guid.NewGuid().ToString("N")[..8]);
        string repo = Path.Combine(root, "repo");
        string output = Path.Combine(root, "out");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "forks.json"), """{ "vintageStoryVersion": "1.22.7" }""");

        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        probe.Path.Add("C:/ps");
        probe.AddFile("C:/ps/powershell.exe");
        probe.Path.Add("C:/git");
        probe.AddFile("C:/git/git.exe");
        probe.Environment["OPTIMUM_DOTNET_CANDIDATES"] = "C:/dotnet/dotnet.exe";
        probe.AddFile("C:/dotnet/dotnet.exe");
        probe.OnCommand("C:/dotnet/dotnet.exe", "--list-sdks", "10.0.100 [C:\\sdk]\n");
        probe.OnCommand("C:/dotnet/dotnet.exe", "--version", "10.0.100\n");
        probe.AddFile(Path.Combine(repo, "forks.json"), """{ "vintageStoryVersion": "1.22.7" }""");

        try
        {
            BuildResult result = await new ScriptBuildDriver(probe).RunAsync(
                new BuildRequest(repo, output, ClientArchive: @"C:\cache\vs_install_win-x64_1.22.7.exe"),
                NullBuildObserver.Instance, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(result.Ok);
            Assert.NotNull(result.Message);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(OsKind.Windows, Architecture.X64, ".vanilla/win-x64/vintagestory")]
    [InlineData(OsKind.Linux, Architecture.X64, ".vanilla/linux-x64/vintagestory")]
    [InlineData(OsKind.MacOs, Architecture.Arm64, ".vanilla/osx-arm64/Vintage Story.app")]
    public void MatchingBootstrapAndPackageExtractionsAvoidClientDownload(
        OsKind os,
        Architecture architecture,
        string packageCacheRelativePath)
    {
        string repo = Path.Combine(Path.GetTempPath(), "optimum-extraction-cache-" + Guid.NewGuid().ToString("N"));
        var probe = new FakeSystemProbe { Os = os, Arch = architecture };
        string bootstrapCache = Path.Combine(repo, ".vanilla", "win-x64", "vintagestory");
        string packageCache = Path.Combine(repo, packageCacheRelativePath);
        AddValidExtraction(bootstrapCache, "1.22.7");
        AddValidExtraction(packageCache, "1.22.7");
        if (os == OsKind.Windows)
        {
            File.Delete(Path.Combine(bootstrapCache, "VintagestoryLib.vanilla.dll"));
            File.WriteAllBytes(Path.Combine(bootstrapCache, "Vintagestory.exe"), [1]);
        }

        try
        {
            var driver = new ScriptBuildDriver(probe);

            Assert.True(driver.HasMatchingExtractionCaches(new BuildRequest(repo, Path.Combine(repo, "out"), Version: "1.22.7")));
            Assert.False(driver.HasMatchingExtractionCaches(new BuildRequest(repo, Path.Combine(repo, "out"), Version: "1.22.6")));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    private static void AddValidExtraction(string root, string version)
    {
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        File.WriteAllText(Path.Combine(root, "assets", $"version-{version}.txt"), string.Empty);
        File.WriteAllBytes(Path.Combine(root, "VintagestoryLib.vanilla.dll"), [1]);
    }

    [Fact]
    public void CacheSpaceWarningCombinesRequirementsOnSharedVolume()
    {
        Assert.True(ScriptBuildDriver.HasLowSpace(new StorageSpace("/", 3584L * 1024 * 1024),
            new StorageSpace("/", 3584L * 1024 * 1024)));
        Assert.False(ScriptBuildDriver.HasLowSpace(new StorageSpace("/", 4096L * 1024 * 1024),
            new StorageSpace("/", 4096L * 1024 * 1024)));
    }

    [Fact]
    public async Task MatchingExtractionCacheSkipsArchiveAcquisition()
    {
        string repo = Path.Combine(Path.GetTempPath(), "optimum-cache-reuse-" + Guid.NewGuid().ToString("N"));
        string bootstrapCache = Path.Combine(repo, ".vanilla", "win-x64", "vintagestory");
        string packageCache = Path.Combine(repo, ".vanilla", "linux-x64", "vintagestory");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.WriteAllText(Path.Combine(repo, "scripts", "bootstrap.sh"), "exit 1\n");
        File.WriteAllText(Path.Combine(repo, "forks.json"), "{\"vintageStoryVersion\":\"1.22.7\"}");
        AddValidExtraction(bootstrapCache, "1.22.7");
        AddValidExtraction(packageCache, "1.22.7");
        var probe = ReadyProbe();
        var observer = new RecordingBuildObserver();

        try
        {
            BuildResult result = await new ScriptBuildDriver(probe, new UnexpectedArchiveAcquisition(), VanillaArchivePins.None).RunAsync(
                new BuildRequest(repo, Path.Combine(repo, "out"), Version: "1.22.7"),
                observer, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains(observer.Phases, detail => detail.Contains("no client download is needed", StringComparison.Ordinal));
            Assert.DoesNotContain(observer.Logs, message => message.Contains("unexpected archive acquisition", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    private sealed class UnexpectedArchiveAcquisition : IClientArchiveAcquisition
    {
        public Task<ClientArchivePlan> InspectAsync(string repoRoot, string? version, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("unexpected archive acquisition");

        public Task<string> EnsureAsync(
            ClientArchivePlan plan,
            IProgress<ClientArchiveProgress>? progress,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("unexpected archive acquisition");
    }

    private sealed class RecordingBuildObserver : IBuildObserver
    {
        public List<string> Phases { get; } = [];
        public List<string> Logs { get; } = [];
        public List<string> RawLines { get; } = [];
        public void Phase(ProgressPhase phase, int percent, string detail) => Phases.Add(detail);
        public void Log(LogLevel level, string message) => Logs.Add(message);
        public void RawOutput(bool isError, string line) => RawLines.Add(line);
    }

    [Fact]
    public async Task RunStepDisablesMsbuildNodeReuseAndBuildServerInChildEnvironment()
    {
        if (OperatingSystem.IsWindows())
            return;

        string repo = Path.Combine(Path.GetTempPath(), "optimum-env-check-" + Guid.NewGuid().ToString("N"));
        string bootstrapCache = Path.Combine(repo, ".vanilla", "win-x64", "vintagestory");
        string packageCache = Path.Combine(repo, ".vanilla", "linux-x64", "vintagestory");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.WriteAllText(
            Path.Combine(repo, "scripts", "bootstrap.sh"),
            "echo \"NODE_REUSE=$MSBUILDDISABLENODEREUSE\"\necho \"NO_SERVER=$DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER\"\nexit 1\n");
        File.WriteAllText(Path.Combine(repo, "forks.json"), "{\"vintageStoryVersion\":\"1.22.7\"}");
        AddValidExtraction(bootstrapCache, "1.22.7");
        AddValidExtraction(packageCache, "1.22.7");
        var probe = ReadyProbe();
        var observer = new RecordingBuildObserver();

        try
        {
            BuildResult result = await new ScriptBuildDriver(probe, new UnexpectedArchiveAcquisition(), VanillaArchivePins.None).RunAsync(
                new BuildRequest(repo, Path.Combine(repo, "out"), Version: "1.22.7"),
                observer, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("NODE_REUSE=1", observer.RawLines);
            Assert.Contains("NO_SERVER=1", observer.RawLines);
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedSourceCachePrunesOlderVersionsBeforeBuildStarts()
    {
        if (OperatingSystem.IsWindows())
            return;

        string tempRoot = Directory.CreateTempSubdirectory("optimum-driver-prune").FullName;
        try
        {
            var probe = ReadyProbe();
            probe.Os = OperatingSystem.IsMacOS() ? OsKind.MacOs : OsKind.Linux;
            probe.HomeDirectory = tempRoot;
            if (probe.Os == OsKind.Linux)
                probe.Environment["XDG_CACHE_HOME"] = tempRoot;

            string oldRepo = SourceCache.Directory(probe, "0.4.12");
            string newRepo = SourceCache.Directory(probe, "0.4.13");
            Directory.CreateDirectory(oldRepo);
            File.WriteAllBytes(Path.Combine(oldRepo, "old-artifact.bin"), new byte[4096]);

            Directory.CreateDirectory(Path.Combine(newRepo, "scripts"));
            File.WriteAllText(Path.Combine(newRepo, "scripts", "bootstrap.sh"), "exit 1\n");
            File.WriteAllText(Path.Combine(newRepo, "forks.json"), "{\"vintageStoryVersion\":\"1.22.8\"}");
            AddValidExtraction(Path.Combine(newRepo, ".vanilla", "win-x64", "vintagestory"), "1.22.8");
            string packageDir = probe.Os == OsKind.MacOs
                ? Path.Combine(newRepo, ".vanilla", $"osx-{(probe.Arch == Architecture.Arm64 ? "arm64" : "x64")}", "Vintage Story.app")
                : Path.Combine(newRepo, ".vanilla", "linux-x64", "vintagestory");
            AddValidExtraction(packageDir, "1.22.8");

            var observer = new RecordingBuildObserver();
            BuildResult result = await new ScriptBuildDriver(probe, new UnexpectedArchiveAcquisition(), VanillaArchivePins.None).RunAsync(
                new BuildRequest(newRepo, Path.Combine(tempRoot, "out"), Version: "1.22.8"),
                observer, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.False(Directory.Exists(oldRepo));
            Assert.True(Directory.Exists(newRepo));
            Assert.Contains(observer.Logs, message => message.Contains("Removed 1 previous source cache.", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task UnverifiedExtractionDiscardsBeforeReusingSiblingArchiveAndPruningWithoutInspecting()
    {
        if (OperatingSystem.IsWindows())
            return;

        string tempRoot = Directory.CreateTempSubdirectory("optimum-driver-order").FullName;
        try
        {
            var probe = ReadyProbe();
            probe.Os = OperatingSystem.IsMacOS() ? OsKind.MacOs : OsKind.Linux;
            probe.HomeDirectory = tempRoot;
            if (probe.Os == OsKind.Linux)
                probe.Environment["XDG_CACHE_HOME"] = tempRoot;

            string oldRepo = SourceCache.Directory(probe, "0.4.12");
            string newRepo = SourceCache.Directory(probe, "0.4.13");
            Directory.CreateDirectory(oldRepo);
            Directory.CreateDirectory(Path.Combine(newRepo, "scripts"));
            File.WriteAllText(Path.Combine(newRepo, "scripts", "bootstrap.sh"), "exit 1\n");
            File.WriteAllText(Path.Combine(newRepo, "forks.json"), "{\"vintageStoryVersion\":\"1.22.8\"}");

            // Put an UNSTAMPED/unverified extraction in newRepo that has matching version files.
            AddValidExtraction(Path.Combine(newRepo, ".vanilla", "win-x64", "vintagestory"), "1.22.8");
            string packageDir = probe.Os == OsKind.MacOs
                ? Path.Combine(newRepo, ".vanilla", $"osx-{(probe.Arch == Architecture.Arm64 ? "arm64" : "x64")}", "Vintage Story.app")
                : Path.Combine(newRepo, ".vanilla", "linux-x64", "vintagestory");
            AddValidExtraction(packageDir, "1.22.8");

            // Put a pinned verified archive in oldRepo.
            string fileName = ClientArchiveAcquisition.ArchiveFileName("1.22.8", probe.Os, probe.Arch);
            byte[] archiveBytes = CreateMinimalTarGz("1.22.8");
            string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archiveBytes)).ToLowerInvariant();
            string oldArchive = Path.Combine(oldRepo, ".vanilla", "archives", fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(oldArchive)!);
            await File.WriteAllBytesAsync(oldArchive, archiveBytes);
            await File.WriteAllTextAsync(oldArchive + ".meta", $"{archiveBytes.Length}\n\"etag\"\n{sha256}");

            var pins = new StubArchivePins(fileName, new VanillaArchivePin(archiveBytes.Length, sha256));
            var observer = new RecordingBuildObserver();
            // UnexpectedArchiveAcquisition proves InspectAsync/EnsureAsync are NOT called when the sibling archive is reused.
            BuildResult result = await new ScriptBuildDriver(probe, new UnexpectedArchiveAcquisition(), pins).RunAsync(
                new BuildRequest(newRepo, Path.Combine(tempRoot, "out"), Version: "1.22.8"),
                observer, CancellationToken.None);

            Assert.False(result.Ok);
            Assert.False(Directory.Exists(oldRepo));
            Assert.True(File.Exists(Path.Combine(newRepo, ".vanilla", "archives", fileName)));
            Assert.Contains(observer.Logs, message => message.Contains("Reused verified Vintage Story 1.22.8 archive", StringComparison.Ordinal));
            Assert.Contains(observer.Phases, detail => detail.Contains("Using verified Vintage Story 1.22.8 archive from previous cache", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static byte[] CreateMinimalTarGz(string version)
    {
        using var stream = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new System.Formats.Tar.TarWriter(gzip, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach ((string name, string content) in new[] { ("vintagestory/VintagestoryLib.dll", "lib"), ($"vintagestory/assets/version-{version}.txt", version) })
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);
                tar.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(bytes),
                });
            }
        }
        return stream.ToArray();
    }

    private sealed class StubArchivePins(string archiveName, VanillaArchivePin pin) : IVanillaArchivePins
    {
        public VanillaArchivePin? FindArchive(string fileName) =>
            string.Equals(fileName, archiveName, StringComparison.OrdinalIgnoreCase) ? pin : null;

        public IReadOnlyDictionary<string, string> FindExtractedFiles(string version) =>
            new Dictionary<string, string> { ["VintagestoryLib.vanilla.dll"] = new string('f', 64) };
    }
}

public class ScriptBuildDriverWindowsCommandTests
{
    [Fact]
    public void BootstrapCommandUsesAnAbsoluteScriptPathFromTheSourceRoot()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        string repo = Path.Combine(Path.GetTempPath(), "optimum-source");
        BuildRequest request = new(repo, Path.Combine(Path.GetTempPath(), "optimum-output"));

        var command = new ScriptBuildDriver(probe).BootstrapCommand(request);

        Assert.Equal("-NoProfile", command.Args[0]);
        Assert.Equal("-ExecutionPolicy", command.Args[1]);
        Assert.Equal("Bypass", command.Args[2]);
        Assert.Equal("-File", command.Args[3]);
        Assert.Equal(Path.GetFullPath(Path.Combine(repo, "scripts", "bootstrap.ps1")), command.Args[4]);
        Assert.True(Path.IsPathFullyQualified(command.Args[4]));
    }

    [Fact]
    public void PackageCommandUsesAnAbsoluteScriptPathFromTheSourceRoot()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        string repo = Path.Combine(Path.GetTempPath(), "optimum-source");
        string output = Path.Combine(Path.GetTempPath(), "optimum-output");
        BuildRequest request = new(repo, output);

        var command = new ScriptBuildDriver(probe).PackageCommand(request);

        Assert.Equal("-NoProfile", command.Args[0]);
        Assert.Equal("-ExecutionPolicy", command.Args[1]);
        Assert.Equal("Bypass", command.Args[2]);
        Assert.Equal("-File", command.Args[3]);
        Assert.Equal(Path.GetFullPath(Path.Combine(repo, "scripts", "package.ps1")), command.Args[4]);
        Assert.True(Path.IsPathFullyQualified(command.Args[4]));
        Assert.Equal(output, command.Args[6]);
    }

    [Fact]
    public void PackageCommandPassesVersionWhenProvidedOnWindows()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        string repo = Path.Combine(Path.GetTempPath(), "optimum-source");
        string output = Path.Combine(Path.GetTempPath(), "optimum-output");
        BuildRequest request = new(repo, output, ClientArchive: null, Version: "1.22.7");

        var command = new ScriptBuildDriver(probe).PackageCommand(request);

        Assert.Contains("-Version", command.Args);
        int versionIndex = command.Args.ToList().IndexOf("-Version");
        Assert.Equal("1.22.7", command.Args[versionIndex + 1]);
    }

    [Fact]
    public void BuildCommandDisablesResidentBuildServers()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };

        var command = new ScriptBuildDriver(probe).BuildCommand();

        Assert.Contains("build", command.Args);
        Assert.Contains("VintageStory.slnx", command.Args);
        Assert.Contains("--disable-build-servers", command.Args);
    }
}
