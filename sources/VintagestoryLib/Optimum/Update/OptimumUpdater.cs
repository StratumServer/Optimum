using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace Optimum.Update;

/// <summary>
/// Where the update is. Integer constants rather than an enum, for the same reason as <see cref="UpdateFailure"/>.
/// </summary>
public static class UpdatePhase
{
    /// <summary>Nothing to do: no newer release, or this install cannot be updated in place.</summary>
    public const int Idle = 0;
    /// <summary>A newer release exists and can be staged.</summary>
    public const int Available = 1;
    /// <summary>Downloading and verifying.</summary>
    public const int Staging = 2;
    /// <summary>Verified and waiting for the game to close.</summary>
    public const int Staged = 3;
    /// <summary>The helper was started and the game is closing.</summary>
    public const int Applying = 4;
    /// <summary>Staging failed; <see cref="OptimumUpdater.Detail"/> says why.</summary>
    public const int Failed = 5;
}

/// <summary>
/// The in-game side of the one-click update: decides whether the button is offered, stages the release in the
/// background and starts the helper that applies it after the game exits.
///
/// It touches no game state and no UI, so it can be driven from tests. The menu reads <see cref="Phase"/>,
/// <see cref="Detail"/> and <see cref="Progress"/> and is told about changes through <see cref="StateChanged"/>.
/// </summary>
public sealed class OptimumUpdater
{
    /// <summary>Set by an integrator that manages installs itself (RiftLauncher); the button is then never offered.</summary>
    public const string ManagedByEnvironmentVariable = "OPTIMUM_MANAGED_BY";

    private readonly string _gameDir;
    private readonly string _installedVersion;
    private readonly string _gameVersion;
    private readonly string _rid;
    private readonly Func<HttpClient>? _http;
    private readonly string? _releaseBase;
    private readonly Func<string, string?> _environment;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private DateTime _lastNotify = DateTime.MinValue;
    private string _stageTarget = "";
    private string _manifestSha256 = "";
    private long _manifestSize;
    private string _archiveSha256 = "";
    private long _archiveSize;
    private byte[]? _prefetchedManifestBytes;
    private int _phase = UpdatePhase.Idle;
    private string _targetVersion = "";
    private string _detail = "";
    private double _progress;
    private int _lastFailure = UpdateFailure.None;
    private string? _stagedDirectory;

    public OptimumUpdater(
        string gameDir,
        string installedVersion,
        string gameVersion,
        string rid,
        Func<HttpClient>? http = null,
        string? releaseBase = null,
        Func<string, string?>? environment = null,
        Action<string>? log = null)
    {
        _gameDir = gameDir.TrimEnd('/', '\\');
        _installedVersion = installedVersion;
        _gameVersion = OverlayManifest.NormalizeGameVersion(gameVersion);
        _rid = rid ?? "";
        _http = http;
        _releaseBase = releaseBase;
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _log = log;
    }

    public int Phase { get { lock (_gate) return _phase; } }
    public string TargetVersion { get { lock (_gate) return _targetVersion; } }
    public string Detail { get { lock (_gate) return _detail; } }
    /// <summary>0 to 1 while staging.</summary>
    public double Progress { get { lock (_gate) return _progress; } }
    public int LastFailure { get { lock (_gate) return _lastFailure; } }
    public string? StagedDirectory { get { lock (_gate) return _stagedDirectory; } }

    /// <summary>Reads a coherent UI snapshot under the state lock.</summary>
    public void GetUiState(out int phase, out string targetVersion, out double progress, out int lastFailure)
    {
        lock (_gate)
        {
            phase = _phase;
            targetVersion = _targetVersion;
            progress = _progress;
            lastFailure = _lastFailure;
        }
    }

    public event Action? StateChanged;

    /// <summary>
    /// True when this build and this install can offer a one-click update at all. Each reason it cannot is a reason the
    /// menu keeps its plain link to the release page.
    /// </summary>
    public bool IsSupported(out string reason)
    {
        string manifestSha256;
        long manifestSize;
        string archiveSha256;
        long archiveSize;
        lock (_gate)
        {
            manifestSha256 = _manifestSha256;
            manifestSize = _manifestSize;
            archiveSha256 = _archiveSha256;
            archiveSize = _archiveSize;
        }
        return IsSupportedForRelease(manifestSha256, manifestSize, archiveSha256, archiveSize, out reason);
    }

    private bool IsSupportedForRelease(string manifestSha256, long manifestSize, string archiveSha256, long archiveSize, out string reason)
    {
        if (string.IsNullOrEmpty(_rid) || Array.IndexOf(OverlayManifest.SupportedRids, _rid) < 0)
        { reason = "this platform does not support one-click overlay updates"; return false; }
        if (!OverlayStager.IsValidSha256Digest(manifestSha256) || manifestSize <= 0 ||
            !OverlayStager.IsValidSha256Digest(archiveSha256) || archiveSize <= 0)
        { reason = "the GitHub release asset digests are unavailable"; return false; }
        if (!string.IsNullOrEmpty(_environment(ManagedByEnvironmentVariable))) { reason = "another launcher manages this install"; return false; }
        if (!InstallLayout.IsPatchedInPlace(_gameDir)) { reason = "this install is not patched in place"; return false; }
        reason = "";
        return true;
    }

    /// <summary>Called by the update checker when it learns of a newer release.</summary>
    public void OfferRelease(string version, string manifestSha256, long manifestSize, string archiveSha256, long archiveSize)
        => OfferRelease(version, manifestSha256, manifestSize, archiveSha256, archiveSize, null);

    private bool IsActiveOrTerminalForVersionLocked(string version)
        => _phase == UpdatePhase.Staging || _phase == UpdatePhase.Staged || _phase == UpdatePhase.Applying
            || (_phase == UpdatePhase.Failed && UpdateFailure.IsTerminal(_lastFailure) && string.Equals(_targetVersion, version, StringComparison.Ordinal));

    /// <summary>Called by the update checker when it learns of a newer release, optionally supplying verified manifest bytes.</summary>
    public void OfferRelease(string version, string manifestSha256, long manifestSize, string archiveSha256, long archiveSize, byte[]? prefetchedManifestBytes)
    {
        if (!OverlayManifest.IsValidVersion(version) || OverlayManifest.CompareVersions(version, _installedVersion) <= 0) return;
        lock (_gate)
        {
            if (IsActiveOrTerminalForVersionLocked(version)) return;
        }
        if (!IsSupportedForRelease(manifestSha256, manifestSize, archiveSha256, archiveSize, out string reason))
        {
            lock (_gate)
            {
                if (IsActiveOrTerminalForVersionLocked(version)) return;
                _targetVersion = version;
                _manifestSha256 = manifestSha256;
                _manifestSize = manifestSize;
                _archiveSha256 = archiveSha256;
                _archiveSize = archiveSize;
                _stagedDirectory = null;
                _prefetchedManifestBytes = null;
                _phase = UpdatePhase.Idle;
                _detail = "";
                _lastFailure = UpdateFailure.None;
            }
            _log?.Invoke($"One-click update not offered: {reason}.");
            Notify(force: true);
            return;
        }
        // A copy staged by an earlier run needs no download: offer the restart straight away,
        // only when its verified manifest also supports the running game version.
        string? staged = OverlayStager.FindStaged(_gameDir, version, _rid, _gameVersion, manifestSha256, out _);
        lock (_gate)
        {
            if (IsActiveOrTerminalForVersionLocked(version)) return;
            _targetVersion = version;
            _manifestSha256 = manifestSha256;
            _manifestSize = manifestSize;
            _archiveSha256 = archiveSha256;
            _archiveSize = archiveSize;
            _detail = "";
            _lastFailure = UpdateFailure.None;
            _stagedDirectory = staged;
            _prefetchedManifestBytes = staged is null ? prefetchedManifestBytes : null;
            _phase = staged is not null ? UpdatePhase.Staged : UpdatePhase.Available;
        }
        Notify(force: true);
    }

    /// <summary>Starts downloading and verifying on a background thread. Returns at once.</summary>
    public void BeginStaging()
    {
        lock (_gate)
        {
            if (_phase != UpdatePhase.Available && _phase != UpdatePhase.Failed) return;
            if (_phase == UpdatePhase.Failed && UpdateFailure.IsTerminal(_lastFailure)) return;
            _stageTarget = _targetVersion;
            _phase = UpdatePhase.Staging;
            _progress = 0;
            _detail = "";
            _lastFailure = UpdateFailure.None;
        }
        try
        {
            var thread = new Thread(RunStage);
            thread.IsBackground = true;
            thread.Name = "Optimum update download";
            thread.Start();
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _phase = UpdatePhase.Failed;
                _detail = ex.Message;
                _lastFailure = UpdateFailure.None;
            }
            _log?.Invoke("One-click update could not start download thread: " + ex.Message);
        }
        Notify(force: true);
    }

    private HttpClient CreateHttpClient()
    {
        if (_http is not null) return _http();
        var client = new HttpClient();
        client.Timeout = TimeSpan.FromMinutes(10);
        client.DefaultRequestHeaders.Add("User-Agent", "Optimum-Updater/" + _installedVersion);
        return client;
    }

    private void OnStageProgress(StageProgress progress)
    {
        if (progress.Total > 0 && progress.Phase == "download")
        {
            lock (_gate) { _progress = (double)progress.Done / progress.Total; }
        }
        Notify(force: false);
    }

    /// <summary>Runs on the staging thread. Exposed to tests through <see cref="BeginStaging"/> only.</summary>
    private void RunStage()
    {
        string target;
        string manifestSha256;
        long manifestSize;
        string archiveSha256;
        long archiveSize;
        byte[]? prefetchedManifestBytes;
        lock (_gate)
        {
            target = _stageTarget;
            manifestSha256 = _manifestSha256;
            manifestSize = _manifestSize;
            archiveSha256 = _archiveSha256;
            archiveSize = _archiveSize;
            prefetchedManifestBytes = _prefetchedManifestBytes;
            _prefetchedManifestBytes = null;
        }
        try
        {
            using HttpClient http = CreateHttpClient();
            var stager = new OverlayStager(http, _releaseBase);
            StageResult result = stager.Stage(_gameDir, _installedVersion, _gameVersion, _rid, target,
                manifestSha256, manifestSize, archiveSha256, archiveSize, OnStageProgress, CancellationToken.None, prefetchedManifestBytes);
            lock (_gate)
            {
                if (result.Ok)
                {
                    _stagedDirectory = result.StagedDirectory;
                    _phase = UpdatePhase.Staged;
                    _detail = "";
                    _lastFailure = UpdateFailure.None;
                }
                else
                {
                    _phase = UpdatePhase.Failed;
                    _detail = result.Message;
                    _lastFailure = result.Failure;
                }
            }
            if (!result.Ok && _log is not null)
                _log("One-click update could not stage " + target + ": " + result.Failure + ": " + result.Message);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _phase = UpdatePhase.Failed;
                _detail = ex.Message;
                _lastFailure = UpdateFailure.None;
            }
            if (_log is not null) _log("One-click update failed unexpectedly: " + ex);
        }
        Notify(force: true);
    }

    /// <summary>
    /// Builds the command that applies the staged update, or null when there is nothing safe to run. The staged copy of
    /// the CLI is used rather than anything already installed, so the file doing the replacing is not one being replaced.
    /// </summary>
    public ProcessStartInfo? BuildHelperCommand(int gameProcessId, string restartExecutable, string restartArguments, bool windows)
    {
        string? stagedDirectory;
        string manifestSha256;
        lock (_gate)
        {
            if (_phase != UpdatePhase.Staged || _stagedDirectory is null) return null;
            stagedDirectory = _stagedDirectory;
            manifestSha256 = _manifestSha256;
        }
        return BuildHelperCommandForStaged(stagedDirectory, manifestSha256, gameProcessId, restartExecutable, restartArguments, windows);
    }

    private ProcessStartInfo? BuildHelperCommandForStaged(
        string stagedDirectory,
        string manifestSha256,
        int gameProcessId,
        string restartExecutable,
        string restartArguments,
        bool windows)
    {
        string cli = Path.Combine(stagedDirectory, windows ? "optimum.exe" : "optimum");
        if (!OverlayStager.IsLaunchHelperValid(stagedDirectory, manifestSha256, windows)) return null;

        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = stagedDirectory,
        };
        start.ArgumentList.Add("apply-update");
        start.ArgumentList.Add("--game-dir"); start.ArgumentList.Add(_gameDir);
        start.ArgumentList.Add("--overlay"); start.ArgumentList.Add(stagedDirectory);
        start.ArgumentList.Add("--wait-pid"); start.ArgumentList.Add(gameProcessId.ToString());
        start.ArgumentList.Add("--manifest-sha256"); start.ArgumentList.Add(manifestSha256);
        if (restartExecutable.Length > 0)
        {
            start.ArgumentList.Add("--restart"); start.ArgumentList.Add(restartExecutable);
            if (restartArguments.Length > 0) { start.ArgumentList.Add("--restart-args"); start.ArgumentList.Add(restartArguments); }
        }
        return start;
    }

    /// <summary>Starts the staged helper without blocking the game menu. The caller closes the game after it starts.</summary>
    public bool StartHelper(int gameProcessId, string restartExecutable, string restartArguments)
    {
        string? stagedDirectory;
        string manifestSha256;
        lock (_gate)
        {
            if (_phase == UpdatePhase.Applying) return false;
            if (_phase != UpdatePhase.Staged || _stagedDirectory is null)
            {
                _phase = UpdatePhase.Failed;
                _detail = "the staged update is not ready";
                _lastFailure = UpdateFailure.None;
                stagedDirectory = null;
                manifestSha256 = "";
            }
            else
            {
                _phase = UpdatePhase.Applying;
                _detail = "";
                _lastFailure = UpdateFailure.None;
                stagedDirectory = _stagedDirectory;
                manifestSha256 = _manifestSha256;
            }
        }
        if (stagedDirectory is null)
        {
            Notify(force: true);
            return false;
        }
        ProcessStartInfo? command = BuildHelperCommandForStaged(stagedDirectory, manifestSha256, gameProcessId, restartExecutable, restartArguments, OperatingSystem.IsWindows());
        if (command is null)
        {
            lock (_gate) { _phase = UpdatePhase.Failed; _detail = "the staged update is not ready"; _lastFailure = UpdateFailure.None; }
            Notify(force: true);
            return false;
        }
        try
        {
            using Process? process = Process.Start(command);
            if (process is null) throw new InvalidOperationException("the staged update helper did not start");
            Notify(force: true);
            return true;
        }
        catch (Exception ex)
        {
            lock (_gate) { _phase = UpdatePhase.Failed; _detail = ex.Message; _lastFailure = UpdateFailure.None; }
            _log?.Invoke($"One-click update could not start its helper: {ex.Message}");
            Notify(force: true);
            return false;
        }
    }

    private void Notify(bool force)
    {
        if (!force)
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastNotify < TimeSpan.FromMilliseconds(500)) return;
            _lastNotify = now;
        }
        StateChanged?.Invoke();
    }
}
