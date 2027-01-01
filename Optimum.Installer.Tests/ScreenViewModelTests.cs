using System.IO;
using Optimum.Bootstrap.Core;
using Optimum.Bootstrap.Core.Acquisition;
using Optimum.Bootstrap.Core.Build;
using Optimum.Bootstrap.Core.Platform;
using Optimum.Bootstrap.Core.Tests;
using Optimum.Installer.Services;
using Optimum.Installer.ViewModels;
using Xunit;

namespace Optimum.Installer.Tests;

public class ScrollReadGateTests
{
    [Theory]
    [InlineData(200, 300, 0, true)]    // fits, no scroll needed
    [InlineData(1000, 300, 0, false)]  // long, at the top
    [InlineData(1000, 300, 400, false)] // long, mid-scroll
    [InlineData(1000, 300, 700, true)] // long, scrolled to the bottom
    [InlineData(0, 300, 0, false)]     // extent not measured yet
    public void ReadToEnd(double extent, double viewport, double offset, bool expected)
    {
        Assert.Equal(expected, ScrollReadGate.ReadToEnd(extent, viewport, offset));
    }
}

public class EulaViewModelTests
{
    [Fact]
    public void TheNoticeTextIsTheCoreConsentNotice()
    {
        var vm = new EulaViewModel();
        Assert.Contains("decompil", vm.ConsentText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("# Before", vm.ConsentText, StringComparison.Ordinal);
        Assert.Contains("endorsed by Anego Studios, the developers of Vintage Story.", vm.ConsentText, StringComparison.Ordinal);
        Assert.Contains("from Anego's content server, or uses a copy you already have.", vm.ConsentText, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextUnwrapsHardWrappedParagraphsAndListContinuations()
    {
        const string wrapped = """
            # Heading

            First line of a paragraph
            that was hard-wrapped.

            1. First list item that
               wraps onto the next line.
            2. Second list item.
            """;

        string plain = EulaViewModel.PlainText(wrapped);
        Assert.Contains("First line of a paragraph that was hard-wrapped.", plain, StringComparison.Ordinal);
        Assert.Contains("1. First list item that wraps onto the next line.\n2. Second list item.", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptNeedsBothScrollAndTheCheckbox()
    {
        var vm = new EulaViewModel();
        bool accepted = false;
        vm.AcceptRequested += () => accepted = true;

        vm.AcceptCommand.Execute(null);
        Assert.False(accepted);

        vm.Accepted = true;
        vm.ScrolledToEnd = true;
        vm.AcceptCommand.Execute(null);
        Assert.True(accepted);
    }

    [Fact]
    public void ResetClearsBothGates()
    {
        var vm = new EulaViewModel { Accepted = true, ScrolledToEnd = true };
        vm.Reset();
        Assert.False(vm.CanAccept);
    }
}

public class OptionsViewModelTests
{
    private static FakeSystemProbe RepoProbe()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
        return probe;
    }

    [Fact]
    public void DefaultsToAPlatformInstallDirectoryAndValidates()
    {
        var vm = new OptionsViewModel(RepoProbe(), "/repo");
        Assert.NotEqual(string.Empty, vm.InstallDirectory);
        Assert.Null(vm.ValidationError);
        Assert.True(vm.CanContinue);
    }

    [Fact]
    public void WindowsDefaultInstallDirectoryIsUserScopedAndExplainsPathEntry()
    {
        var probe = RepoProbe();
        probe.Os = Optimum.Bootstrap.Core.Platform.OsKind.Windows;
        probe.Environment["LOCALAPPDATA"] = @"C:\Users\tester\AppData\Local";

        var vm = new OptionsViewModel(probe, "/repo");

        Assert.Equal(Path.Combine(probe.Environment["LOCALAPPDATA"]!, "Programs", "Optimum"), vm.InstallDirectory);
        Assert.Contains("administrator", vm.InstallDirectoryHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AppData", vm.InstallDirectoryHint);
    }

    [Fact]
    public void ContinueRejectsAnUnwritableDestinationWithAUserScopedAlternative()
    {
        var probe = RepoProbe();
        probe.CanWrite = false;
        var vm = new OptionsViewModel(probe, "/repo")
        {
            InstallDirectory = "/home/tester/optimum-install",
        };
        bool continued = false;
        vm.ContinueRequested += () => continued = true;

        vm.ContinueCommand.Execute(null);

        Assert.False(continued);
        Assert.Contains("writable location", vm.ValidationError);
        Assert.Contains("administrator access", vm.ValidationError);
    }

    [Fact]
    public void AnUnsafeInstallDirectoryProducesAnInlineError()
    {
        var probe = RepoProbe();
        var vm = new OptionsViewModel(probe, "/repo") { InstallDirectory = probe.HomeDirectory };

        Assert.NotNull(vm.ValidationError);
        Assert.False(vm.CanContinue);
    }

    [Fact]
    public void ANonEmptyFolderThatIsNotAnOptimumInstallBlocksContinue()
    {
        var probe = RepoProbe();
        probe.AddDirectory("/home/tester/Programs");
        probe.AddFile("/home/tester/Programs/notes.txt");

        var vm = new OptionsViewModel(probe, "/repo") { InstallDirectory = "/home/tester/Programs" };

        Assert.False(vm.CanContinue);
        Assert.Contains("empty folder or an Optimum install", vm.ValidationError);
    }

    [Fact]
    public void PicksUpADetectedDataFolderWithASession()
    {
        var probe = RepoProbe();
        probe.AddDirectory("/home/tester/.config/VintagestoryData");
        probe.AddFile("/home/tester/.config/VintagestoryData/clientsettings.json", """{ "playeruid": "x" }""");

        var vm = new OptionsViewModel(probe, "/repo");

        // Prefilled and hinted, but not opted into: the default shares the folder.
        Assert.False(vm.UseSeparateDataFolder);
        Assert.Equal("/home/tester/.config/VintagestoryData", vm.DataPath);
        Assert.Contains("session", vm.DataPathHint!);
    }

    [Fact]
    public void ShowsAVersionChoiceOnlyWhenABridgeSetExists()
    {
        var probe = RepoProbe();
        Assert.False(new OptionsViewModel(probe, "/repo").ShowVersionChoice);

        probe.AddDirectory("/repo/patches-1.22.6-bridge");
        Assert.True(new OptionsViewModel(probe, "/repo").ShowVersionChoice);
    }

    [Fact]
    public void LinuxOptionsExposesExplicitModUriHandlerChoiceWithoutOverwritingExistingDefault()
    {
        var probe = RepoProbe();
        probe.AddFile(
            "/home/tester/.config/mimeapps.list",
            "[Default Applications]\nx-scheme-handler/vintagestorymodinstall=Vintagestory_url_mod.desktop\n");

        var vm = new OptionsViewModel(probe, "/repo");

        Assert.True(vm.IsLinux);
        Assert.False(vm.RegisterUriHandler);
        Assert.Equal("Vintagestory_url_mod.desktop", vm.ExistingUriHandler);
        Assert.Contains("Vintagestory_url_mod.desktop", vm.UriHandlerHint);

        // When Optimum is already the configured default handler, upgrading preserves the opt-in.
        var upgradeProbe = RepoProbe();
        upgradeProbe.AddFile(
            "/home/tester/.config/mimeapps.list",
            "[Default Applications]\nx-scheme-handler/vintagestorymodinstall=optimum.desktop\n");
        var upgradeVm = new OptionsViewModel(upgradeProbe, "/repo");
        Assert.True(upgradeVm.RegisterUriHandler);
        Assert.Null(upgradeVm.ExistingUriHandler);
    }
}

public class PrerequisitesViewModelTests
{
    [Fact]
    public void LabelsPackagingAndOptionalToolsSeparatelyFromBuildRequirements()
    {
        var probe = new FakeSystemProbe();
        InstallerServices services = TestServices.Build(probe: probe);
        probe.Files.Remove("/usr/bin/pwsh");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot, uiPost: services.UiPost);

        PrerequisiteRowViewModel powershell = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Pwsh);
        PrerequisiteRowViewModel appimage = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Appimagetool);

        Assert.Equal("Packaging", powershell.StatusLabel);
        Assert.False(powershell.Result.BlocksBuild);
        Assert.Equal("Optional", appimage.StatusLabel);
        Assert.False(appimage.Result.BlocksBuild);
    }

    [Fact]
    public void ShowsManualRepositoryInstructionsWhenNoSupportedPackageManagerExists()
    {
        var probe = new FakeSystemProbe();
        InstallerServices services = TestServices.Build(probe: probe);
        probe.Files.Remove("/usr/bin/perl");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot, uiPost: services.UiPost);
        PrerequisiteRowViewModel row = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl);

        Assert.Null(row.ActionCommand);
        Assert.Contains("No supported apt, dnf, pacman, or zypper manager was detected", row.ManualCommand);
    }

    [Fact]
    public async Task LinuxPackageInstallRequiresReviewAndConfirmationThenRescans()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/usr/bin/apt-get");
        probe.AddFile("/usr/bin/pkexec");
        var acquisition = new FakeDistroPackageAcquisition(probe)
        {
            Behaviour = plan =>
            {
                Assert.Equal("perl", plan.Package);
                probe.AddFile("/usr/bin/perl");
                return ToolAcquisitionResult.Success(plan.Package);
            },
        };
        InstallerServices services = TestServices.Build(probe: probe, distroPackages: acquisition);
        probe.Files.Remove("/usr/bin/perl");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot,
            uiPost: services.UiPost, distroPackages: acquisition);
        PrerequisiteRowViewModel row = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl);

        Assert.Equal("Review install", row.ActionLabel);
        Assert.Equal("sudo apt-get install -y perl", row.ManualCommand);
        await row.ActionCommand!.ExecuteAsync(null);
        Assert.True(row.AwaitingConfirmation);
        Assert.Equal(0, acquisition.Calls);
        Assert.Contains("install perl", row.ConfirmationDetail);

        await row.ConfirmInstallCommand!.ExecuteAsync(null);

        Assert.Equal(1, acquisition.Calls);
        Assert.False(row.AwaitingConfirmation);
        Assert.DoesNotContain(vm.Rows, r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl
            && r.Result.State == Bootstrap.Core.Prerequisites.PrerequisiteState.Missing);
    }

    [Fact]
    public async Task CancellingPackageReviewDoesNotRunAnythingAndKeepsManualCommand()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/usr/bin/apt-get");
        probe.AddFile("/usr/bin/pkexec");
        var acquisition = new FakeDistroPackageAcquisition(probe);
        InstallerServices services = TestServices.Build(probe: probe, distroPackages: acquisition);
        probe.Files.Remove("/usr/bin/perl");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot,
            uiPost: services.UiPost, distroPackages: acquisition);
        PrerequisiteRowViewModel row = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl);

        await row.ActionCommand!.ExecuteAsync(null);
        row.CancelConfirmationCommand!.Execute(null);

        Assert.False(row.AwaitingConfirmation);
        Assert.Equal(0, acquisition.Calls);
        Assert.Equal("sudo apt-get install -y perl", row.ManualCommand);
    }

    [Fact]
    public async Task CancellingRunningPackageInstallReportsCancellationAndKeepsManualCommand()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/usr/bin/apt-get");
        probe.AddFile("/usr/bin/pkexec");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisition = new FakeDistroPackageAcquisition(probe)
        {
            AsyncBehaviour = async (_, token) =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                    return ToolAcquisitionResult.Failure(FailureReason.Cancelled, "installation cancelled");
                }
                return ToolAcquisitionResult.Success("perl");
            },
        };
        InstallerServices services = TestServices.Build(probe: probe, distroPackages: acquisition);
        probe.Files.Remove("/usr/bin/perl");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot,
            uiPost: services.UiPost, distroPackages: acquisition);
        PrerequisiteRowViewModel row = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl);

        await row.ActionCommand!.ExecuteAsync(null);
        Task install = row.ConfirmInstallCommand!.ExecuteAsync(null);
        await started.Task;
        row.CancelInstallCommand!.Execute(null);
        await install;

        Assert.Equal("sudo apt-get install -y perl", row.ManualCommand);
        Assert.Contains("installation cancelled", row.Detail);
    }

    [Fact]
    public async Task PackageFailureLeavesManualInstructionsVisible()
    {
        var probe = new FakeSystemProbe();
        probe.AddFile("/usr/bin/dnf");
        probe.AddFile("/usr/bin/pkexec");
        var acquisition = new FakeDistroPackageAcquisition(probe)
        {
            Behaviour = _ => ToolAcquisitionResult.Failure(FailureReason.SourceUnavailable,
                "authentication was dismissed; retry or use the manual command"),
        };
        InstallerServices services = TestServices.Build(probe: probe, distroPackages: acquisition);
        probe.Files.Remove("/usr/bin/perl");
        var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot,
            uiPost: services.UiPost, distroPackages: acquisition);
        PrerequisiteRowViewModel row = vm.Rows.Single(r =>
            r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Perl);

        await row.ActionCommand!.ExecuteAsync(null);
        await row.ConfirmInstallCommand!.ExecuteAsync(null);

        Assert.Equal("sudo dnf install -y perl", row.ManualCommand);
        Assert.Contains("authentication was dismissed", row.Detail);
    }

    [Fact]
    public async Task AppimagetoolInstallActionRunsAndRescansTheTool()
    {
        var probe = new FakeSystemProbe();
        var acquisition = new FakeAppimagetoolAcquisition
        {
            Behaviour = repoRoot =>
            {
                string path = AppimagetoolAcquisition.TargetPath(repoRoot);
                probe.AddFile(path);
                return ToolAcquisitionResult.Success(path);
            },
        };
        InstallerServices services = TestServices.Build(probe: probe, appimagetool: acquisition);
        var vm = new PrerequisitesViewModel(
            services.Probe, services.RepoRoot, services.SourceProvider, services.Appimagetool, services.UiPost);

        PrerequisiteRowViewModel before = vm.Rows.Single(
            row => row.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Appimagetool);
        Assert.Equal("Install", before.ActionLabel);
        Assert.NotNull(before.ActionCommand);

        await before.ActionCommand!.ExecuteAsync(null);

        Assert.Equal(1, acquisition.Calls);
        PrerequisiteRowViewModel after = vm.Rows.Single(
            row => row.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Appimagetool);
        Assert.Equal(Bootstrap.Core.Prerequisites.PrerequisiteState.Ok, after.Result.State);
        Assert.Null(after.ActionCommand);
        Assert.Null(after.ActionLabel);
    }

    [Fact]
    public void AutomaticRowsWithoutAWiredInstallerAndManualOrNoneRowsHaveNoButton()
    {
        InstallerServices services = TestServices.Build(appimagetool: new FakeAppimagetoolAcquisition());
        var vm = new PrerequisitesViewModel(
            services.Probe, services.RepoRoot, services.SourceProvider, services.Appimagetool, services.UiPost);

        foreach (var row in vm.Rows)
        {
            bool wiredAutomatic = row.Result.Acquisition == Bootstrap.Core.Prerequisites.AcquisitionKind.Automatic
                && row.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Appimagetool;
            bool downloadPage = row.Result.Acquisition == Bootstrap.Core.Prerequisites.AcquisitionKind.DownloadPage
                && !string.IsNullOrEmpty(row.Result.DownloadUrl);
            if (wiredAutomatic || downloadPage)
                Assert.NotNull(row.ActionCommand);
            else
                Assert.Null(row.ActionCommand);
        }
    }

    [Fact]
    public void ADownloadPageRowOffersAGetItButton()
    {
        InstallerServices services = TestServices.Build();
        var vm = new PrerequisitesViewModel(
            services.Probe, services.RepoRoot, services.SourceProvider, services.Appimagetool, services.UiPost);

        PrerequisiteRowViewModel inno = vm.Rows.Single(
            r => r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Innoextract);
        Assert.Equal("Get it", inno.ActionLabel);
        Assert.NotNull(inno.ActionCommand);
    }

    [Fact]
    public async Task WindowsWithoutTheSdkRunsTheWiredSdkInstaller()
    {
        var probe = new FakeSystemProbe { Os = Bootstrap.Core.Platform.OsKind.Windows, HomeDirectory = "C:/Users/tester" };
        probe.Path.Add("C:/ps");
        probe.AddFile("C:/ps/powershell.exe");
        probe.Path.Add("C:/git");
        probe.AddFile("C:/git/git.exe");
        probe.Environment["OPTIMUM_DOTNET_CANDIDATES"] = "C:/absent/dotnet.exe";
        probe.AddFile("C:/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");

        var sdk = new FakeSdkAcquisition();
        var vm = new PrerequisitesViewModel(probe, "C:/repo", uiPost: a => a(), sdk: sdk);

        PrerequisiteRowViewModel dotnet = vm.Rows.Single(
            r => r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Dotnet);
        Assert.Equal("Install", dotnet.ActionLabel);

        await dotnet.ActionCommand!.ExecuteAsync(null);
        Assert.Equal(1, sdk.Calls);
    }

    [Fact]
    public async Task WindowsOffersPortableInstallFirstAndManualDownloadOnlyAfterFailure()
    {
        SynchronizationContext? acquisitionContext = null;
        var probe = new FakeSystemProbe { Os = Bootstrap.Core.Platform.OsKind.Windows, HomeDirectory = "C:/Users/tester" };
        probe.Path.Add("C:/ps");
        probe.AddFile("C:/ps/powershell.exe");
        probe.Path.Add("C:/dotnet");
        probe.AddFile("C:/dotnet/dotnet.exe");
        probe.Environment["OPTIMUM_DOTNET_CANDIDATES"] = "C:/dotnet/dotnet.exe";
        probe.OnCommand("C:/dotnet/dotnet.exe", "--list-sdks", "10.0.100 [C:/sdk]\n");
        probe.OnCommand("C:/dotnet/dotnet.exe", "--version", "10.0.100\n");
        probe.AddFile("C:/repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");

        var gitAcquisition = new FakeGitAcquisition
        {
            AsyncBehaviour = _ =>
            {
                acquisitionContext = SynchronizationContext.Current;
                return Task.FromResult(ToolAcquisitionResult.Failure(
                    FailureReason.SourceUnavailable,
                    "All portable Git variants failed. Install manually: https://git-scm.com/install/windows"));
            },
        };
        var vm = new PrerequisitesViewModel(probe, "C:/repo", uiPost: a => a(), git: gitAcquisition);

        PrerequisiteRowViewModel git = vm.Rows.Single(
            r => r.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Git);
        Assert.Equal("Install", git.ActionLabel);
        Assert.NotNull(git.ActionCommand);
        Assert.Null(git.ManualFallbackLabel);
        Assert.NotNull(git.ManualDownloadCommand);
        Assert.Contains("MinGit portable", git.Detail);
        Assert.Contains("BusyBox", git.Detail);
        Assert.DoesNotContain("https://git-scm.com/install/windows", git.Detail);

        SynchronizationContext? previousContext = SynchronizationContext.Current;
        var uiContext = new SynchronizationContext();
        Task installation;
        try
        {
            SynchronizationContext.SetSynchronizationContext(uiContext);
            installation = git.ActionCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
        await installation;

        Assert.NotSame(uiContext, acquisitionContext);
        Assert.Equal("Manual download", git.ManualFallbackLabel);
        Assert.Contains("All portable Git variants failed", git.Detail);
        Assert.Contains("https://git-scm.com/install/windows", git.Detail);
    }

    [Fact]
    public async Task GitAcquisitionCanBeCancelledFromTheWizard()
    {
        var probe = new FakeSystemProbe { Os = Bootstrap.Core.Platform.OsKind.Windows, HomeDirectory = "C:/Users/tester" };
        probe.Path.Add("C:/ps");
        probe.AddFile("C:/ps/powershell.exe");
        probe.AddFile("C:/repo/forks.json", "{}");
        var gitAcquisition = new FakeGitAcquisition
        {
            AsyncBehaviour = async cancellationToken =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    return ToolAcquisitionResult.Success("unused");
                }
                catch (OperationCanceledException)
                {
                    return ToolAcquisitionResult.Failure(FailureReason.Cancelled, "the Git installation was cancelled");
                }
            },
        };
        var vm = new PrerequisitesViewModel(probe, "C:/repo", uiPost: a => a(), git: gitAcquisition);
        PrerequisiteRowViewModel gitRow = vm.Rows.Single(
            row => row.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Git);

        Task installation = gitRow.ActionCommand!.ExecuteAsync(null);
        Assert.True(gitRow.CanCancelInstall);
        gitRow.CancelInstallCommand!.Execute(null);
        await installation;

        Assert.False(gitRow.CanCancelInstall);
        Assert.Contains("cancelled", gitRow.Detail);
        Assert.Null(gitRow.ManualFallbackLabel);
    }

    [Fact]
    public async Task StandaloneWindowsInstallerAcquiresGitBeforeAllowingSourceDownload()
    {
        var probe = new FakeSystemProbe
        {
            Os = Bootstrap.Core.Platform.OsKind.Windows,
            HomeDirectory = "C:/Users/tester",
        };
        var source = new FakeSourceProvider();
        string gitPath = "C:/Users/tester/AppData/Local/Optimum/tools/git/cmd/git.exe";
        var gitAcquisition = new FakeGitAcquisition
        {
            Behaviour = () =>
            {
                probe.Path.Insert(0, "C:/Users/tester/AppData/Local/Optimum/tools/git/cmd");
                probe.AddFile(gitPath);
                probe.OnCommand(gitPath, "--version", "git version 2.56.0.windows.3\n");
                return ToolAcquisitionResult.Success(gitPath);
            },
        };
        var vm = new PrerequisitesViewModel(
            probe, repoRoot: null, source, uiPost: a => a(), git: gitAcquisition);

        Assert.False(vm.CanAcquireSource);
        Assert.Single(vm.AttentionRows);
        PrerequisiteRowViewModel gitRow = vm.AttentionRows.Single();
        Assert.Equal("Install", gitRow.ActionLabel);

        await gitRow.ActionCommand!.ExecuteAsync(null);

        Assert.Equal(1, gitAcquisition.Calls);
        Assert.True(vm.CanAcquireSource);
        await vm.AcquireSourceCommand.ExecuteAsync(null);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task AppimagetoolInstallFailureIsVisibleInTheRow()
    {
        var acquisition = new FakeAppimagetoolAcquisition
        {
            Behaviour = _ => ToolAcquisitionResult.Failure(
                FailureReason.SourceUnavailable, "curl exit 22"),
        };
        InstallerServices services = TestServices.Build(appimagetool: acquisition);
        var vm = new PrerequisitesViewModel(
            services.Probe, services.RepoRoot, services.SourceProvider, services.Appimagetool, services.UiPost);
        PrerequisiteRowViewModel row = vm.Rows.Single(
            item => item.Result.Definition.Id == Bootstrap.Core.Prerequisites.PrerequisiteId.Appimagetool);

        await row.ActionCommand!.ExecuteAsync(null);

        Assert.Contains("curl exit 22", row.Detail);
        Assert.Equal("Install", row.ActionLabel);
    }

    [Fact]
    public void ReportsRepoRootMissingWhenThereIsNoCheckout()
    {
        var vm = new PrerequisitesViewModel(new FakeSystemProbe(), repoRoot: null);
        Assert.True(vm.RepoRootMissing);
        Assert.False(vm.CanContinue);
        Assert.False(vm.CanAcquireSource);
        Assert.Contains("inside an Optimum checkout", vm.Summary);
    }

    [Fact]
    public void OffersToDownloadTheSourceWhenGivenAProvider()
    {
        var vm = new PrerequisitesViewModel(
            new FakeSystemProbe(), repoRoot: null, new FakeSourceProvider(), uiPost: a => a());

        Assert.True(vm.CanAcquireSource);
        Assert.Contains("downloaded from GitHub", vm.Summary);
    }

    [Fact]
    public async Task DownloadingTheSourceClearsTheMissingStateAndScans()
    {
        var probe = new FakeSystemProbe();
        probe.Path.Add("/usr/bin");
        foreach (string tool in new[] { "dotnet", "git", "perl", "python3", "curl", "tar", "chmod", "pwsh", "bash" })
            probe.AddFile($"/usr/bin/{tool}");
        probe.OnCommand("/usr/bin/dotnet", "--list-sdks", "10.0.100 [/x]\n");
        probe.OnCommand("/usr/bin/dotnet", "--version", "10.0.100\n");
        probe.AddFile("/downloaded-repo/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
        probe.AddFile("/downloaded-repo/scripts/bootstrap.sh");
        var provider = new FakeSourceProvider();

        string? continuedWith = null;
        var vm = new PrerequisitesViewModel(probe, repoRoot: null, provider, uiPost: a => a());
        vm.ContinueRequested += root => continuedWith = root;

        await vm.AcquireSourceCommand.ExecuteAsync(null);

        Assert.Equal(1, provider.Calls);
        Assert.False(vm.RepoRootMissing);
        Assert.NotEmpty(vm.Rows);

        vm.ContinueCommand.Execute(null);
        Assert.Equal("/downloaded-repo", continuedWith);
    }

    [Fact]
    public async Task AFailedDownloadShowsTheError()
    {
        var provider = new FakeSourceProvider
        {
            Behaviour = _ => SourceAcquisitionResult.Failure(FailureReason.SourceUnavailable, "git clone failed (exit 128)"),
        };
        var vm = new PrerequisitesViewModel(new FakeSystemProbe(), repoRoot: null, provider, uiPost: a => a());

        await vm.AcquireSourceCommand.ExecuteAsync(null);

        Assert.True(vm.RepoRootMissing);
        Assert.False(vm.CanContinue);
        Assert.Contains("git clone failed", vm.Summary);
    }

    [Fact]
    public void CreateForProbeFindsWindowsCachedSourceAndWritesStartupLogBeforeBuild()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        probe.Environment["LOCALAPPDATA"] = @"C:\Users\tester\AppData\Local";
        string cached = @"C:\Users\tester\AppData\Local\optimum\src-v0.4.4";
        probe.AddFile($@"{cached}\forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
        probe.AddFile($@"{cached}\Optimum.Launcher\Optimum.Launcher.csproj");
        probe.AddFile($@"{cached}\scripts\bootstrap.ps1");
        probe.AddFile($@"{cached}\scripts\package.ps1");

        string logDir = Path.Combine(Path.GetTempPath(), "optimum-736-startup-" + Guid.NewGuid().ToString("N"));
        try
        {
            InstallerServices services = InstallerServices.CreateForProbe(
                probe,
                workingDirectory: @"C:\Program Files\Optimum",
                logDirectory: logDir,
                version: "0.4.4");

            Assert.Equal(cached, services.RepoRoot);
            Assert.NotNull(services.SessionLog);
            Assert.True(services.SessionLog!.IsAvailable);
            Assert.True(File.Exists(services.SessionLog.FilePath));

            var vm = new PrerequisitesViewModel(services.Probe, services.RepoRoot, uiPost: a => a(), sessionLog: services.SessionLog);
            Assert.False(vm.RepoRootMissing);
            Assert.True(vm.CanOpenLog);

            string logText = ReadSharedText(services.SessionLog.FilePath);
            Assert.Contains($"Resolved Optimum source: {cached}", logText);
            Assert.Contains("Scanned", logText);

            services.SessionLog.Dispose();
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public void CreateForProbeWritesStartupLogEvenWhenSourceIsMissing()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Windows };
        probe.Environment["LOCALAPPDATA"] = @"C:\Users\tester\AppData\Local";
        string logDir = Path.Combine(Path.GetTempPath(), "optimum-736-missing-" + Guid.NewGuid().ToString("N"));
        try
        {
            InstallerServices services = InstallerServices.CreateForProbe(
                probe,
                workingDirectory: @"C:\Program Files\Optimum",
                logDirectory: logDir,
                version: "0.4.4");

            Assert.Null(services.RepoRoot);
            Assert.NotNull(services.SessionLog);
            Assert.True(File.Exists(services.SessionLog!.FilePath));

            var vm = new PrerequisitesViewModel(
                services.Probe, services.RepoRoot, new FakeSourceProvider(), uiPost: a => a(), sessionLog: services.SessionLog);
            Assert.True(vm.RepoRootMissing);
            Assert.True(vm.CanOpenLog);

            string logText = ReadSharedText(services.SessionLog.FilePath);
            Assert.Contains(@"Expected source cache: C:\Users\tester\AppData\Local\optimum\src-v0.4.4", logText);
            Assert.Contains("Optimum source was not found", logText);
            Assert.Contains("Optimum source missing; waiting for download.", logText);

            services.SessionLog.Dispose();
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public async Task PrerequisitesRescanFindsCachedSourceAndLogsSourceFailures()
    {
        var probe = new FakeSystemProbe { Os = OsKind.Linux, HomeDirectory = "/home/tester" };
        probe.Path.Add("/usr/bin");
        foreach (string tool in new[] { "dotnet", "git", "perl", "python3", "curl", "tar", "chmod", "pwsh", "bash" })
            probe.AddFile($"/usr/bin/{tool}");
        probe.OnCommand("/usr/bin/dotnet", "--list-sdks", "10.0.100 [/x]\n");
        probe.OnCommand("/usr/bin/dotnet", "--version", "10.0.100\n");

        var provider = new FakeSourceProvider
        {
            Behaviour = _ => SourceAcquisitionResult.Failure(FailureReason.SourceUnavailable, "git clone failed (exit 128)"),
        };

        string logDir = Path.Combine(Path.GetTempPath(), "optimum-736-rescan-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sessionLog = InstallerSessionLog.Create(logDir);
            var vm = new PrerequisitesViewModel(probe, repoRoot: null, provider, uiPost: a => a(), sessionLog: sessionLog);
            Assert.True(vm.RepoRootMissing);

            await vm.AcquireSourceCommand.ExecuteAsync(null);
            Assert.True(vm.RepoRootMissing);

            string cached = SourceCache.Directory(probe, Bootstrap.Core.CoreInfo.Version);
            probe.AddFile($"{cached}/forks.json", """{ "vintageStoryVersion": "1.22.7" }""");
            probe.AddFile($"{cached}/Optimum.Launcher/Optimum.Launcher.csproj");
            probe.AddFile($"{cached}/scripts/bootstrap.sh");

            vm.RescanCommand.Execute(null);
            Assert.False(vm.RepoRootMissing);

            string logText = ReadSharedText(sessionLog.FilePath);
            Assert.Contains("git clone failed (exit 128)", logText);
            Assert.Contains($"Discovered cached Optimum source at {cached}", logText);
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, recursive: true);
        }
    }

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public class InstallerLogFilterTests
{
    [Theory]
    [InlineData("error: patch failed", true)]
    [InlineData("[Optimum] Applying patches", true)]
    [InlineData("Restored /home/x", true)]
    [InlineData("  at System.String.Format (Exception)", true)]
    [InlineData("You are not using the latest version of the tool, please update.", true)]
    [InlineData("    INJECTED DEPENDENCY METHOD: Vintagestory.Common.TCPNetworkConnection::HandleReceiveException(1 params)", false)]
    [InlineData("  MEMBER EXISTS: Vintagestory.Common.TCPNetworkConnection::HandleReceiveException", false)]
    [InlineData("Determining projects to restore...", false)]
    [InlineData("  copying 1834 files", false)]
    // Routine compiler / SDK warnings are dropped from the visible pane.
    [InlineData("Core.cs(970,68): warning CS0618: \"ItemWearable\" é obsoleto", false)]
    [InlineData("targets(94,5): warning NETSDK1086: uma FrameworkReference foi incluída", false)]
    [InlineData("Runtime donor compatibility gate failed:", true)]
    [InlineData("VSEssentials requires a patch refresh for foo.patch: error", true)]
    [InlineData("Download failed: https://cdn.vintagestory.at/gamefiles/stable/vs_install_win-x64_1.22.7.exe", true)]
    [InlineData("ilspycmd failed for VSEssentials", true)]
    [InlineData(@"C:\repo\scripts\bootstrap.ps1 : The term 'curl.exe' is not recognized as a name of a cmdlet", true)]
    [InlineData("The term 'ilspycmd' is not recognized as a name of a cmdlet", true)]
    public void KeepsFailuresAdvisoriesAndProgressOnly(string line, bool kept)
    {
        Assert.Equal(kept, InstallerLogFilter.IsInteresting(line));
    }

    [Theory]
    [InlineData("    INJECTED DEPENDENCY METHOD: Vintagestory.Common.TCPNetworkConnection::HandleReceiveException(1 params)", "info")]
    [InlineData("  MEMBER EXISTS: Vintagestory.Common.TCPNetworkConnection::HandleReceiveException", "info")]
    [InlineData("Compilação com êxito.", "info")]
    [InlineData("Decompiling exact VSEssentials runtime donor...", "info")]
    [InlineData("Patches: 116 applied, 0 skipped, 0 failed (filter: all)", "info")]
    [InlineData("    0 Error(s)", "info")]
    // Compiler noise, if it slips through, is info -- not a blocker.
    [InlineData("Core.cs(970,68): warning CS0618: \"ItemWearable\" é obsoleto", "info")]
    [InlineData("targets(94,5): warning NETSDK1086: uma FrameworkReference", "info")]
    // Actionable advisory from the decompiler.
    [InlineData("You are not using the latest version of the tool, please update.", "warn")]
    [InlineData("Latest version is '11.0.0.9375' (yours is '10.1.0.8386')", "warn")]
    // Real failures.
    [InlineData("Core.cs(12,5): error CS1002: ; expected", "error")]
    [InlineData("error: patch failed", "error")]
    [InlineData("hunk #3 FAILED at 210", "error")]
    [InlineData("Unhandled exception. System.InvalidOperationException: failed", "error")]
    [InlineData("System.IO.IOException: disk full", "error")]
    [InlineData("Build FAILED.", "error")]
    [InlineData("    2 Error(s)", "error")]
    [InlineData("Runtime donor compatibility gate failed:", "error")]
    [InlineData("VSEssentials requires a patch refresh for foo.patch: error", "error")]
    [InlineData("Download failed: https://cdn.vintagestory.at/gamefiles/stable/vs_install_win-x64_1.22.7.exe", "error")]
    [InlineData("ilspycmd failed for VSEssentials", "error")]
    [InlineData("Runtime donor build failed: VSEssentials", "error")]
    [InlineData("Incompatible .NET SDK candidate: C:\\dotnet\\dotnet.exe", "error")]
    [InlineData(@"C:\repo\scripts\bootstrap.ps1 : The term 'curl.exe' is not recognized as a name of a cmdlet", "error")]
    [InlineData("The term 'ilspycmd' is not recognized as a name of a cmdlet", "error")]
    public void ClassifyPicksSeverityFromContentNotStream(string line, string expected)
    {
        Assert.Equal(expected, InstallerLogFilter.Classify(line, fromStdErr: true));
    }
}

public class ProgressViewModelTests
{
    [Fact]
    public void CancellingRequiresAnExplicitConfirmation()
    {
        var vm = new ProgressViewModel(
            TestServices.Build(),
            new InstallSession("/repo", "/home/tester/games/optimum", null, null,
                Bootstrap.Core.Install.ShortcutKinds.None),
            action => action());

        vm.RequestCancelCommand.Execute(null);
        Assert.True(vm.ConfirmCancel);
        Assert.False(vm.CancelRequested);

        vm.KeepInstallingCommand.Execute(null);
        Assert.False(vm.ConfirmCancel);
        Assert.False(vm.CancelRequested);
    }

    private static InstallSession Session() =>
        new("/repo", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None);

    [Fact]
    public async Task ClickingCancelAfterTheRunFinishesIsANoOpNotACrash()
    {
        // The Progress view can still be on screen for a beat after RunAsync
        // returns; a late click on Cancel must not touch a disposed CTS.
        var vm = new ProgressViewModel(TestServices.Build(), Session(), action => action());
        await vm.RunAsync();

        Exception? thrown = Record.Exception(() =>
        {
            vm.RequestCancelCommand.Execute(null);
            vm.CancelCommand.Execute(null);
        });

        Assert.Null(thrown);
    }

    [Fact]
    public async Task CancellingMidRunEndsTheBuildWithoutAnUnobservedException()
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) => { unobserved.Add(e.Exception); e.SetObserved(); };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var driver = new GatedBuildDriver();
            var vm = new ProgressViewModel(TestServices.Build(driver: driver), Session(), action => action());

            Task run = vm.RunAsync();
            vm.RequestCancelCommand.Execute(null);
            vm.CancelCommand.Execute(null);
            await run;

            Assert.True(vm.CancelRequested);

            await Task.Delay(50, TestContext.Current.CancellationToken);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }

        Assert.Empty(unobserved);
    }

    [Fact]
    public async Task ACleanRunReportsSuccessAndAHundredPercent()
    {
        var services = TestServices.Build();
        var session = new InstallSession("/repo", "/home/tester/games/optimum", null, null,
            Bootstrap.Core.Install.ShortcutKinds.None);
        var vm = new ProgressViewModel(services, session, action => action());

        InstallOutcome? outcome = null;
        vm.Finished += o => outcome = o;
        await vm.RunAsync();

        Assert.NotNull(outcome);
        Assert.True(outcome!.Succeeded);
        Assert.Equal(100, vm.Percent);
    }

    [Fact]
    public async Task TheTemporaryBuildDirectoryIsDeletedAfterwards()
    {
        string? capturedOutput = null;
        var driver = new FakeBuildDriver
        {
            Behaviour = (_, _) => BuildResult.Success("/tmp/pkg/Optimum-v0.3.14-linux-x64"),
        };
        var services = TestServices.Build(driver: driver);
        var vm = new ProgressViewModel(services,
            new InstallSession("/repo", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
            action => action());

        // Have the driver create the directory the way the real one does.
        driver.Behaviour = (_, _) =>
        {
            capturedOutput = driver.LastOutputDirectory;
            Directory.CreateDirectory(capturedOutput!);
            File.WriteAllText(Path.Combine(capturedOutput!, "marker"), "x");
            return BuildResult.Success("/tmp/pkg/Optimum-v0.3.14-linux-x64");
        };

        await vm.RunAsync();

        Assert.NotNull(capturedOutput);
        Assert.False(Directory.Exists(capturedOutput!));
    }

    [Fact]
    public async Task AFailedDeployReportsTheMessage()
    {
        var installer = new FakePackageInstaller
        {
            Behaviour = _ => Bootstrap.Core.Install.DeployResult.Failure(FailureReason.OutputExists, "already there"),
        };
        var services = TestServices.Build(installer: installer);
        var vm = new ProgressViewModel(services,
            new InstallSession("/repo", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
            action => action());

        InstallOutcome? outcome = null;
        vm.Finished += o => outcome = o;
        await vm.RunAsync();

        Assert.False(outcome!.Succeeded);
        Assert.Contains("already there", outcome.Message);
    }

    [Fact]
    public async Task InterestingRawOutputReachesTheLogPaneButNoiseDoesNot()
    {
        var driver = new FakeBuildDriver
        {
            Behaviour = (observer, _) =>
            {
                observer.RawOutput(false, "Determining projects to restore...");
                observer.RawOutput(false, "[Optimum] Applying patches: vsapi");
                observer.RawOutput(true, "error: something broke");
                return BuildResult.Success("/tmp/pkg/Optimum-v0.3.14-linux-x64");
            },
        };
        var services = TestServices.Build(driver: driver);
        var vm = new ProgressViewModel(services,
            new InstallSession("/repo", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
            action => action());
        await vm.RunAsync();

        Assert.Contains(vm.Log, l => l.Text.Contains("Applying patches"));
        Assert.Contains(vm.Log, l => l.Text.Contains("something broke"));
        Assert.DoesNotContain(vm.Log, l => l.Text.Contains("Determining projects"));
    }

    [Fact]
    public async Task ProgressViewModelStreamsIntoSessionLogWithoutCreatingASecondFile()
    {
        string logDir = Path.Combine(Path.GetTempPath(), "optimum-736-progress-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sessionLog = Services.InstallerSessionLog.Create(logDir);
            sessionLog.WriteEvent("startup", "session started");

            var driver = new FakeBuildDriver
            {
                Behaviour = (observer, _) =>
                {
                    observer.Phase(ProgressPhase.Decompile, 10, "decompiling");
                    observer.RawOutput(false, "raw-line-1");
                    return BuildResult.Success("/tmp/pkg/Optimum-v0.4.4-linux-x64");
                },
            };
            var services = TestServices.Build(driver: driver, sessionLog: sessionLog);
            var vm = new ProgressViewModel(
                services,
                new InstallSession("/repo", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
                action => action());

            InstallOutcome? outcome = null;
            vm.Finished += o => outcome = o;
            await vm.RunAsync();

            Assert.NotNull(outcome);
            Assert.Equal(sessionLog.FilePath, outcome!.RawLogPath);
            Assert.Single(Directory.GetFiles(logDir, "optimum-install-*.log"));

            using var stream = new FileStream(sessionLog.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string logText = reader.ReadToEnd();
            Assert.Contains("session started", logText);
            Assert.Contains("Decompile (10%): decompiling", logText);
            Assert.Contains("raw-line-1", logText);
            Assert.Contains("[complete] Optimum is installed.", logText);
        }
        finally
        {
            if (Directory.Exists(logDir))
                Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProgressViewModelCleansPreviousSourceCachesAndTransientArtifactsAfterDeploy()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-926-progress").FullName;
        try
        {
            var probe = new FakeSystemProbe
            {
                Os = OperatingSystem.IsWindows() ? OsKind.Windows
                    : OperatingSystem.IsMacOS() ? OsKind.MacOs
                    : OsKind.Linux,
                HomeDirectory = tempRoot,
            };
            if (probe.Os == OsKind.Windows)
                probe.Environment["LOCALAPPDATA"] = tempRoot;
            else if (probe.Os == OsKind.Linux)
                probe.Environment["XDG_CACHE_HOME"] = tempRoot;

            string oldCache = SourceCache.Directory(probe, "0.4.12");
            string currentCache = SourceCache.Directory(probe, "0.4.13");
            Directory.CreateDirectory(oldCache);
            Directory.CreateDirectory(Path.Combine(currentCache, ".vanilla", "archives"));
            Directory.CreateDirectory(Path.Combine(currentCache, ".vanilla", "win-x64", "vintagestory"));
            Directory.CreateDirectory(Path.Combine(currentCache, ".baseline"));
            File.WriteAllBytes(Path.Combine(oldCache, "old.bin"), new byte[4096]);
            File.WriteAllText(Path.Combine(currentCache, "forks.json"), "{}");
            File.WriteAllBytes(Path.Combine(currentCache, ".vanilla", "archives", "vs_client.tar.gz"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(currentCache, ".vanilla", "win-x64", "vintagestory", "VintagestoryLib.dll"), new byte[2048]);
            File.WriteAllText(Path.Combine(currentCache, ".baseline", "Client.cs"), "// decompiled");

            var services = TestServices.Build(probe: probe);
            var vm = new ProgressViewModel(
                services,
                new InstallSession(currentCache, "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
                action => action());

            InstallOutcome? outcome = null;
            vm.Finished += o => outcome = o;
            await vm.RunAsync();

            Assert.NotNull(outcome);
            Assert.True(outcome!.Succeeded);
            Assert.False(Directory.Exists(oldCache));
            Assert.False(Directory.Exists(Path.Combine(currentCache, ".baseline")));
            Assert.False(Directory.Exists(Path.Combine(currentCache, ".vanilla", "win-x64")));
            Assert.True(File.Exists(Path.Combine(currentCache, "forks.json")));
            Assert.True(File.Exists(Path.Combine(currentCache, ".vanilla", "archives", "vs_client.tar.gz")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProgressViewModelDoesNotCleanBuildArtifactsWhenDeployFails()
    {
        string tempRoot = Directory.CreateTempSubdirectory("optimum-926-fail").FullName;
        try
        {
            var probe = new FakeSystemProbe
            {
                Os = OperatingSystem.IsWindows() ? OsKind.Windows
                    : OperatingSystem.IsMacOS() ? OsKind.MacOs
                    : OsKind.Linux,
                HomeDirectory = tempRoot,
            };
            if (probe.Os == OsKind.Windows)
                probe.Environment["LOCALAPPDATA"] = tempRoot;
            else if (probe.Os == OsKind.Linux)
                probe.Environment["XDG_CACHE_HOME"] = tempRoot;

            string currentCache = SourceCache.Directory(probe, "0.4.13");
            Directory.CreateDirectory(Path.Combine(currentCache, ".baseline"));
            File.WriteAllText(Path.Combine(currentCache, ".baseline", "keep.cs"), "current");

            var failingInstaller = new FakePackageInstaller
            {
                Behaviour = _ => Bootstrap.Core.Install.DeployResult.Failure(FailureReason.EngineInternal, "locked file"),
            };
            var services = TestServices.Build(probe: probe, installer: failingInstaller);
            var vm = new ProgressViewModel(
                services,
                new InstallSession(currentCache, "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
                action => action());

            InstallOutcome? outcome = null;
            vm.Finished += o => outcome = o;
            await vm.RunAsync();

            Assert.NotNull(outcome);
            Assert.False(outcome!.Succeeded);
            Assert.True(Directory.Exists(Path.Combine(currentCache, ".baseline")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProgressViewModelKeepsInstallSuccessfulWhenPostDeployCleanupThrows()
    {
        var services = new InstallerServices(
            new ThrowingEnvProbe(),
            "/tmp/optimum/src-v0.4.13",
            new FakeBuildDriver(),
            new FakePackageInstaller())
        {
            UiPost = action => action(),
        };
        var vm = new ProgressViewModel(
            services,
            new InstallSession("/tmp/optimum/src-v0.4.13", "/home/tester/games/optimum", null, null, Bootstrap.Core.Install.ShortcutKinds.None),
            action => action());

        InstallOutcome? outcome = null;
        vm.Finished += o => outcome = o;
        await vm.RunAsync();

        Assert.NotNull(outcome);
        Assert.True(outcome!.Succeeded);
        Assert.Contains(vm.Log, l => l.Level == "warn" && l.Text.Contains("Post-install cache cleanup did not finish"));
    }

    private sealed class ThrowingEnvProbe : ISystemProbe
    {
        private readonly ISystemProbe _inner = new FakeSystemProbe();
        public OsKind Os => _inner.Os;
        public System.Runtime.InteropServices.Architecture Arch => _inner.Arch;
        public string HomeDirectory => _inner.HomeDirectory;
        public string? GetEnvironmentVariable(string name) =>
            throw new InvalidOperationException("simulated env failure");
        public IReadOnlyList<string> PathDirectories => _inner.PathDirectories;
        public bool FileExists(string path) => _inner.FileExists(path);
        public bool IsExecutable(string path) => _inner.IsExecutable(path);
        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
        public bool PathExists(string path) => _inner.PathExists(path);
        public bool IsSymbolicLink(string path) => _inner.IsSymbolicLink(path);
        public bool CanWriteToDirectory(string path) => _inner.CanWriteToDirectory(path);
        public bool? DirectoryHasEntries(string path) => _inner.DirectoryHasEntries(path);
        public string? ReadText(string path) => _inner.ReadText(path);
        public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => _inner.EnumerateFiles(directory, searchPattern);
        public IEnumerable<string> EnumerateDirectories(string directory, string searchPattern) => _inner.EnumerateDirectories(directory, searchPattern);
        public ProcessOutcome Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout) => _inner.Run(executable, arguments, timeout);
    }
}


public class CompletionViewModelTests
{
    private static InstallOutcome Success(string? installDir = "/opt/optimum") =>
        new(Succeeded: true, Cancelled: false, Message: "ok",
            InstallDirectory: installDir, Launcher: null, RawLogPath: "/does/not/exist.log");

    [Fact]
    public void FinishAsksTheShellToExit()
    {
        var vm = new CompletionViewModel(Success());
        bool exitAsked = false;
        vm.ExitRequested += () => exitAsked = true;

        Assert.True(vm.FinishCommand.CanExecute(null));
        vm.FinishCommand.Execute(null);

        Assert.True(exitAsked);
    }

    [Fact]
    public void OpenFolderIsEnabledOnlyWhenTheInstallDirectoryExists()
    {
        string dir = Path.Combine(Path.GetTempPath(), "optimum-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var present = new CompletionViewModel(Success(dir));
            Assert.True(present.CanOpenFolder);
            Assert.True(present.OpenFolderCommand.CanExecute(null));

            var missing = new CompletionViewModel(Success("/does/not/exist"));
            Assert.False(missing.CanOpenFolder);
            Assert.False(missing.OpenFolderCommand.CanExecute(null));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
