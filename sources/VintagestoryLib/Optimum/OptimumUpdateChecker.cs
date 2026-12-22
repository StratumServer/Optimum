using System;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using Optimum.Internal;
using Optimum.Update;
using Vintagestory.API.Config;
using Vintagestory.Client;

namespace Optimum;

/// <summary>
/// Checks the GitHub releases API and the digest-verified release manifest for a compatible newer Optimum version.
/// Runs once on client startup, non-blocking. The result is read by GuiCompositeMainMenuLeft to show an update notice.
/// </summary>
public static class OptimumUpdateChecker
{
    private static readonly string ReleasesUrl =
        "https://api.github.com/repos/StratumServer/Optimum/releases/latest";

    private sealed class UpdateSnapshot
    {
        public static readonly UpdateSnapshot Empty = new UpdateSnapshot(false, null, OptimumBuildInfo.Url + "/releases/latest");

        public readonly bool UpdateAvailable;
        public readonly string LatestVersion;
        public readonly string ReleaseUrl;

        public UpdateSnapshot(bool updateAvailable, string latestVersion, string releaseUrl)
        {
            UpdateAvailable = updateAvailable;
            LatestVersion = latestVersion;
            ReleaseUrl = releaseUrl;
        }
    }

    private static volatile UpdateSnapshot snapshot = UpdateSnapshot.Empty;
    private static int started;

    /// <summary>Null until a compatible newer release is verified.</summary>
    public static string LatestVersion => snapshot.LatestVersion;

    /// <summary>True when a newer compatible release exists on GitHub.</summary>
    public static bool UpdateAvailable => snapshot.UpdateAvailable;

    /// <summary>Direct URL to the release page (for the link).</summary>
    public static string ReleaseUrl => snapshot.ReleaseUrl;

    /// <summary>Reads the published snapshot coherently in one atomic volatile load.</summary>
    public static bool TryGetAvailableUpdate(out string latestVersion, out string releaseUrl)
    {
        UpdateSnapshot current = snapshot;
        latestVersion = current.LatestVersion;
        releaseUrl = current.ReleaseUrl;
        return current.UpdateAvailable;
    }

    /// <summary>
    /// Reads the running Vintage Story version from the loaded VintagestoryAPI.dll metadata instead of
    /// relying on compile-time const inlining of GameVersion.ShortGameVersion. Fails closed if unavailable.
    /// </summary>
    public static string ReadRunningGameVersion()
    {
        try
        {
            FieldInfo field = typeof(GameVersion).GetField("ShortGameVersion", BindingFlags.Public | BindingFlags.Static);
            if (field is not null)
            {
                object rawValue = field.IsLiteral ? field.GetRawConstantValue() : field.GetValue(null);
                string raw = rawValue as string;
                if (!string.IsNullOrWhiteSpace(raw))
                    return OverlayManifest.NormalizeGameVersion(raw);
            }
        }
        catch (Exception)
        {
        }
        return "";
    }

    /// <summary>
    /// Fire-and-forget. Safe to call multiple times; only the first call runs.
    /// Short-circuits immediately with zero threads or network requests when managed by another launcher.
    /// </summary>
    public static void CheckAsync()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(OptimumUpdater.ManagedByEnvironmentVariable)))
            return;
        if (Interlocked.Exchange(ref started, 1) != 0) return;
        Thread thread = new Thread(new ThreadStart(CheckForUpdates));
        thread.IsBackground = true;
        thread.Name = "Optimum update checker";
        thread.Start();
    }

    private static void CheckForUpdates()
    {
        try
        {
            string releasesApiUrl = ReleasesUrl;
            string releaseBase = null;
#if OPTIMUM_UPDATE_TESTHOOK
            string testApi = Environment.GetEnvironmentVariable("OPTIMUM_UPDATE_TEST_API");
            if (!string.IsNullOrEmpty(testApi)) releasesApiUrl = testApi;
            releaseBase = Environment.GetEnvironmentVariable("OPTIMUM_UPDATE_TEST_BASE");
#endif
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var client = new HttpClient();
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.Add("User-Agent", "Optimum/" + OptimumBuildInfo.Version);

            string runningGameVersion = ReadRunningGameVersion();
            string hostRid = OverlayManifest.ResolveCurrentHostRid();

            UpdateCheckResult result = OverlayStager.CheckForUpdate(
                client,
                releasesApiUrl,
                releaseBase,
                OptimumBuildInfo.Url,
                OptimumBuildInfo.Version,
                runningGameVersion,
                hostRid,
                Environment.GetEnvironmentVariable,
                Log,
                cts.Token);

            if (result is null) return;

            snapshot = new UpdateSnapshot(true, result.Version, result.ReleaseUrl);
            OptimumUpdateUi.OnReleaseFound(
                result.Version,
                result.ManifestSha256,
                result.ManifestSize,
                result.ArchiveSha256,
                result.ArchiveSize,
                result.VerifiedManifestBytes);
        }
        catch
        {
            // Network failure, timeout, parse error: fail closed with no update badge.
        }
    }

    private static void Log(string message)
    {
        try
        {
            ScreenManager.Platform?.Logger?.Notification("[Optimum] " + message);
        }
        catch (Exception)
        {
        }
    }
}
