using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace Optimum.Update;

/// <summary>
/// Why a stage failed. Integer constants rather than an enum: the patcher that transplants this code into the
/// game cannot resolve an enum-typed constant in a type it has just cloned.
/// </summary>
public static class UpdateFailure
{
    public const int None = 0;
    public const int Reserved = 1;
    public const int UnsupportedInstall = 2;
    public const int Network = 3;
    public const int BadManifest = 4;
    public const int NotNewer = 6;
    public const int UnsupportedGameVersion = 7;
    public const int BadArchive = 8;
    public const int Disk = 9;
    public const int Busy = 10;
    public const int Cancelled = 11;

    /// <summary>True when retrying the same release cannot succeed without changing the install or game version.</summary>
    public static bool IsTerminal(int failure)
        => failure == UnsupportedGameVersion || failure == UnsupportedInstall || failure == NotNewer;
}

/// <summary>
/// A compatible newer release verified against GitHub asset digests and the manifest's supported game versions.
/// Plain readonly fields rather than a record so the Cecil patcher can clone it cleanly.
/// </summary>
public sealed class UpdateCheckResult
{
    public UpdateCheckResult(
        string version,
        string releaseUrl,
        string manifestSha256,
        long manifestSize,
        string archiveSha256,
        long archiveSize,
        byte[]? verifiedManifestBytes)
    {
        Version = version;
        ReleaseUrl = releaseUrl;
        ManifestSha256 = manifestSha256;
        ManifestSize = manifestSize;
        ArchiveSha256 = archiveSha256;
        ArchiveSize = archiveSize;
        VerifiedManifestBytes = verifiedManifestBytes;
    }

    public string Version { get; }
    public string ReleaseUrl { get; }
    public string ManifestSha256 { get; }
    public long ManifestSize { get; }
    public string ArchiveSha256 { get; }
    public long ArchiveSize { get; }
    public byte[]? VerifiedManifestBytes { get; }
}

public sealed class StageProgress
{
    public StageProgress(string phase, long done, long total)
    {
        Phase = phase;
        Done = done;
        Total = total;
    }

    public string Phase { get; }
    public long Done { get; }
    public long Total { get; }
}

public sealed class StageResult
{
    public StageResult(bool ok, int failure, string message, string? stagedDirectory = null, OverlayManifest? manifest = null, string? manifestSha256 = null)
    {
        Ok = ok;
        Failure = failure;
        Message = message;
        StagedDirectory = stagedDirectory;
        Manifest = manifest;
        ManifestSha256 = manifestSha256;
    }

    public bool Ok { get; }
    public int Failure { get; }
    public string Message { get; }
    public string? StagedDirectory { get; }
    public OverlayManifest? Manifest { get; }
    public string? ManifestSha256 { get; }

    public static StageResult Fail(int failure, string message) => new(false, failure, message);
}

/// <summary>
/// Downloads a release overlay and stages it beside the install, touching nothing the game has loaded.
///
/// The checker gets asset digests from the GitHub Releases API over HTTPS. This class checks the exact
/// manifest bytes against GitHub's digest, then checks the archive and each extracted file against the
/// manifest. Nothing the manifest does not list is written. The staged folder appears in one rename,
/// so a partial download or a killed game never leaves a half-staged update that apply could mistake
/// for a whole one.
///
/// Everything here is synchronous and runs on a thread the caller owns. The code is transplanted into the game
/// assembly by the patcher, which handles plain methods reliably and async state machines and lambdas poorly.
/// </summary>
public sealed class OverlayStager
{
    public const string DefaultReleaseBase = "https://github.com/StratumServer/Optimum/releases/download/";
    public const string PendingFolder = ".optimum/pending";
    public const string StagedMarker = "staged.json";
    public const int MaxReleaseMetadataBytes = 512 * 1024;
    /// <summary>The exact manifest bytes, checked against the digest from the Releases API.</summary>
    public const string StagedManifest = "staged-manifest.json";

    private readonly HttpClient http;
    private readonly Uri releaseBase;

    public OverlayStager(HttpClient http, string? releaseBase = null)
    {
        this.http = http;
        this.releaseBase = new Uri(releaseBase ?? DefaultReleaseBase, UriKind.Absolute);
    }

    public StageResult Stage(
        string gameDir,
        string installedVersion,
        string gameVersion,
        string rid,
        string targetVersion,
        string manifestSha256,
        long manifestSize,
        string archiveSha256,
        long archiveSize,
        Action<StageProgress>? progress,
        CancellationToken cancellationToken)
        => Stage(gameDir, installedVersion, gameVersion, rid, targetVersion,
            manifestSha256, manifestSize, archiveSha256, archiveSize, progress, cancellationToken, null);

    public StageResult Stage(
        string gameDir,
        string installedVersion,
        string gameVersion,
        string rid,
        string targetVersion,
        string manifestSha256,
        long manifestSize,
        string archiveSha256,
        long archiveSize,
        Action<StageProgress>? progress,
        CancellationToken cancellationToken,
        byte[]? prefetchedManifestBytes)
    {
        string? tempRoot = null;
        try
        {
            if (!InstallLayout.IsPatchedInPlace(gameDir))
                return StageResult.Fail(UpdateFailure.UnsupportedInstall, "this install is not patched in place");
            if (Array.IndexOf(OverlayManifest.SupportedRids, rid) < 0 || !OverlayManifest.IsValidVersion(targetVersion))
                return StageResult.Fail(UpdateFailure.BadManifest, "the platform or version is not valid");
            if (OverlayManifest.CompareVersions(targetVersion, installedVersion) <= 0)
                return StageResult.Fail(UpdateFailure.NotNewer, "the release is not newer than the installed version");
            if (!IsValidSha256Digest(manifestSha256) || manifestSize <= 0 || manifestSize > OverlayManifest.MaxManifestBytes ||
                !IsValidSha256Digest(archiveSha256) || archiveSize <= 0 || archiveSize > OverlayManifest.MaxArchiveBytes)
                return StageResult.Fail(UpdateFailure.BadManifest, "the release has no usable GitHub asset digests");

            string tag = "v" + targetVersion;
            Report(progress, "manifest", 0, 0);
            OverlayManifest? manifest;
            byte[]? manifestBytes;
            if (prefetchedManifestBytes is not null &&
                TryVerifyManifestBytes(prefetchedManifestBytes, targetVersion, rid, manifestSha256, manifestSize,
                    archiveSha256, archiveSize, out manifest, out _) &&
                manifest is not null)
            {
                manifestBytes = prefetchedManifestBytes;
            }
            else if (!TryFetchVerifiedManifest(targetVersion, rid, manifestSha256, manifestSize, archiveSha256, archiveSize,
                cancellationToken, out manifest, out manifestBytes, out int manifestFailure, out string manifestError) ||
                manifest is null || manifestBytes is null)
            {
                return StageResult.Fail(manifestFailure, manifestError);
            }

            if (!manifest.SupportsGameVersion(gameVersion))
                return StageResult.Fail(UpdateFailure.UnsupportedGameVersion, "this release does not support game version " + gameVersion);

            string pending = Path.Combine(gameDir, PendingFolder.Replace('/', Path.DirectorySeparatorChar));
            string finalDir = Path.Combine(pending, manifest.OptimumVersion + "-" + manifest.Rid);
            Directory.CreateDirectory(pending);
            SweepTemporaryFolders(pending);

            if (TryValidateStaged(finalDir, manifestSha256, out OverlayManifest? stagedManifest, out _) &&
                stagedManifest is not null && stagedManifest.SupportsGameVersion(gameVersion))
                return new StageResult(true, UpdateFailure.None, "already staged", finalDir, stagedManifest, manifestSha256);

            tempRoot = Path.Combine(pending, ".tmp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            string archivePath = Path.Combine(tempRoot, "overlay.tar.gz");

            DownloadArchive(new Uri(releaseBase, tag + "/" + manifest.ArchiveFileName), manifest, archivePath, progress, cancellationToken);

            string extractTo = Path.Combine(tempRoot, "overlay");
            Report(progress, "verify", 0, manifest.Files.Count);
            ExtractAndVerify(archivePath, extractTo, manifest, progress, cancellationToken);

            File.WriteAllBytes(Path.Combine(extractTo, StagedManifest), manifestBytes);
            File.WriteAllText(Path.Combine(extractTo, StagedMarker), JsonSerializer.Serialize(new StagedMarkerData(manifest.OptimumVersion, manifest.Rid, manifest.ArchiveSha256, manifestSha256, DateTimeOffset.UtcNow)));
            if (Directory.Exists(finalDir)) Directory.Delete(finalDir, recursive: true);
            Directory.Move(extractTo, finalDir);
            return new StageResult(true, UpdateFailure.None, "staged", finalDir, manifest, manifestSha256);
        }
        catch (OperationCanceledException)
        {
            return StageResult.Fail(UpdateFailure.Cancelled, "cancelled");
        }
        catch (HttpRequestException ex)
        {
            return StageResult.Fail(UpdateFailure.Network, ex.Message);
        }
        catch (OverlayException ex)
        {
            return StageResult.Fail(ex.Failure, ex.Message);
        }
        catch (IOException ex)
        {
            return StageResult.Fail(UpdateFailure.Disk, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return StageResult.Fail(UpdateFailure.Disk, ex.Message);
        }
        finally
        {
            if (tempRoot is not null) TryDelete(tempRoot);
        }
    }

    /// <summary>
    /// Verifies exact length, SHA-256 digest, JSON schema, version/RID match, and archive consistency for raw manifest bytes.
    /// </summary>
    public static bool TryVerifyManifestBytes(
        byte[] manifestBytes,
        string targetVersion,
        string rid,
        string manifestSha256,
        long manifestSize,
        string archiveSha256,
        long archiveSize,
        out OverlayManifest? manifest,
        out string error)
    {
        manifest = null;
        if (manifestBytes is null || Array.IndexOf(OverlayManifest.SupportedRids, rid) < 0 || !OverlayManifest.IsValidVersion(targetVersion))
        {
            error = "the platform or version is not valid";
            return false;
        }
        if (!IsValidSha256Digest(manifestSha256) || manifestSize <= 0 || manifestSize > OverlayManifest.MaxManifestBytes ||
            !IsValidSha256Digest(archiveSha256) || archiveSize <= 0 || archiveSize > OverlayManifest.MaxArchiveBytes)
        {
            error = "the release has no usable GitHub asset digests";
            return false;
        }
        if (manifestBytes.LongLength != manifestSize || !MatchesSha256(manifestBytes, manifestSha256))
        {
            error = "the manifest does not match the GitHub release asset digest";
            return false;
        }
        if (!OverlayManifest.TryParse(manifestBytes, out manifest, out error) || manifest is null)
        {
            manifest = null;
            return false;
        }
        if (manifest.OptimumVersion != targetVersion || manifest.Rid != rid)
        {
            manifest = null;
            error = "the manifest is for a different version or platform";
            return false;
        }
        if (manifest.ArchiveSize != archiveSize || !string.Equals(manifest.ArchiveSha256, archiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            manifest = null;
            error = "the archive details do not match the GitHub release asset";
            return false;
        }
        error = "";
        return true;
    }

    /// <summary>
    /// Downloads optimum-manifest-&lt;rid&gt;.json from the pinned HTTPS release base into a bounded buffer
    /// and verifies its length, SHA-256 digest, schema, version, RID, and archive metadata before returning it.
    /// </summary>
    public bool TryFetchVerifiedManifest(
        string targetVersion,
        string rid,
        string manifestSha256,
        long manifestSize,
        string archiveSha256,
        long archiveSize,
        CancellationToken cancellationToken,
        out OverlayManifest? manifest,
        out byte[]? manifestBytes,
        out int failure,
        out string error)
    {
        manifest = null;
        manifestBytes = null;
        if (Array.IndexOf(OverlayManifest.SupportedRids, rid) < 0 || !OverlayManifest.IsValidVersion(targetVersion))
        {
            failure = UpdateFailure.BadManifest;
            error = "the platform or version is not valid";
            return false;
        }
        if (!IsValidSha256Digest(manifestSha256) || manifestSize <= 0 || manifestSize > OverlayManifest.MaxManifestBytes ||
            !IsValidSha256Digest(archiveSha256) || archiveSize <= 0 || archiveSize > OverlayManifest.MaxArchiveBytes)
        {
            failure = UpdateFailure.BadManifest;
            error = "the release has no usable GitHub asset digests";
            return false;
        }

        try
        {
            int maxBytes = (int)Math.Min(manifestSize, OverlayManifest.MaxManifestBytes);
            Uri manifestUri = new Uri(releaseBase, "v" + targetVersion + "/optimum-manifest-" + rid + ".json");
            byte[] downloaded = GetBytes(manifestUri, maxBytes, cancellationToken);
            if (!TryVerifyManifestBytes(downloaded, targetVersion, rid, manifestSha256, manifestSize,
                    archiveSha256, archiveSize, out manifest, out error) || manifest is null)
            {
                failure = UpdateFailure.BadManifest;
                manifest = null;
                return false;
            }
            manifestBytes = downloaded;
            failure = UpdateFailure.None;
            error = "";
            return true;
        }
        catch (OperationCanceledException)
        {
            failure = UpdateFailure.Cancelled;
            error = "cancelled";
            return false;
        }
        catch (HttpRequestException ex)
        {
            failure = UpdateFailure.Network;
            error = ex.Message;
            return false;
        }
        catch (IOException ex)
        {
            failure = UpdateFailure.Network;
            error = ex.Message;
            return false;
        }
        catch (OverlayException ex)
        {
            failure = ex.Failure;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Runs the full synchronous in-game update check against the GitHub Releases API and the digest-verified
    /// release manifest. Returns null (failing closed) when managed by another launcher, already up to date,
    /// incompatible with <paramref name="runningGameVersion"/>, or when any network/digest/schema check fails.
    /// </summary>
    public static UpdateCheckResult? CheckForUpdate(
        HttpClient http,
        string releasesApiUrl,
        string? releaseBase,
        string releasePageBaseUrl,
        string installedVersion,
        string runningGameVersion,
        string? hostRid,
        Func<string, string?>? environment,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        Func<string, string?> getEnv = environment ?? Environment.GetEnvironmentVariable;
        if (!string.IsNullOrEmpty(getEnv(OptimumUpdater.ManagedByEnvironmentVariable)))
            return null;

        string normalizedGameVersion = OverlayManifest.NormalizeGameVersion(runningGameVersion);
        if (string.IsNullOrEmpty(normalizedGameVersion))
        {
            log?.Invoke("Skipped update check: running Vintage Story version could not be determined.");
            return null;
        }

        if (!Uri.TryCreate(releasesApiUrl, UriKind.Absolute, out Uri? apiUri) ||
            !string.Equals(apiUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("Skipped update check: releases API URL must use HTTPS.");
            return null;
        }

        string effectiveReleaseBase = releaseBase ?? DefaultReleaseBase;
        if (!Uri.TryCreate(effectiveReleaseBase, UriKind.Absolute, out Uri? baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("Skipped update check: release download base URL must use HTTPS.");
            return null;
        }

        if (!IsSafeHttpsPageBaseUrl(releasePageBaseUrl))
        {
            log?.Invoke("Skipped update check: release page base URL must be a valid HTTPS URL.");
            return null;
        }

        try
        {
            var stager = new OverlayStager(http, effectiveReleaseBase);
            byte[] releaseJsonBytes = stager.GetBytes(apiUri, MaxReleaseMetadataBytes, cancellationToken);
            if (!TryReadPublishedRelease(
                    releaseJsonBytes,
                    installedVersion,
                    hostRid,
                    out string tagName,
                    out string latestVersion,
                    out bool canStageForHost,
                    out string manifestRid,
                    out string manifestSha256,
                    out long manifestSize,
                    out string archiveSha256,
                    out long archiveSize,
                    out string skipReason))
            {
                if (skipReason.Length > 0)
                    log?.Invoke(skipReason);
                return null;
            }

            if (!stager.TryFetchVerifiedManifest(latestVersion, manifestRid, manifestSha256, manifestSize,
                    archiveSha256, archiveSize, cancellationToken,
                    out OverlayManifest? manifest, out byte[]? manifestBytes, out _, out string manifestError) ||
                manifest is null || manifestBytes is null)
            {
                log?.Invoke("Skipped Optimum v" + latestVersion + " update notice: " + manifestError + ".");
                return null;
            }

            if (!manifest.SupportsGameVersion(normalizedGameVersion))
            {
                string supported = string.Join(", ", manifest.SupportedGameVersions);
                log?.Invoke("Skipped Optimum v" + latestVersion + " update notice: targets Vintage Story " + supported + ", running " + normalizedGameVersion + ".");
                return null;
            }

            string releaseUrl = releasePageBaseUrl.TrimEnd('/') + "/releases/tag/" + tagName;
            if (canStageForHost)
                return new UpdateCheckResult(latestVersion, releaseUrl, manifestSha256, manifestSize, archiveSha256, archiveSize, manifestBytes);

            return new UpdateCheckResult(latestVersion, releaseUrl, "", 0, "", 0, null);
        }
        catch (OperationCanceledException)
        {
            log?.Invoke("Update check timed out or was cancelled.");
            return null;
        }
        catch (HttpRequestException ex)
        {
            log?.Invoke("Update check failed: " + ex.Message);
            return null;
        }
        catch (IOException ex)
        {
            log?.Invoke("Update check failed: " + ex.Message);
            return null;
        }
        catch (OverlayException ex)
        {
            log?.Invoke("Update check failed: " + ex.Message);
            return null;
        }
        catch (UriFormatException ex)
        {
            log?.Invoke("Update check failed: " + ex.Message);
            return null;
        }
    }

    private static bool IsSafeHttpsPageBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (char c in value)
            if (c <= 0x20 || c == 0x7f || c == '"' || c == '\'' || c == '<' || c == '>') return false;
        return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses the Releases API payload once directly from UTF-8 bytes and extracts the published tag
    /// and matching overlay asset digests. Sets <paramref name="skipReason"/> only when a newer
    /// published release exists but lacks usable digests.
    /// </summary>
    private static bool TryReadPublishedRelease(
        byte[] releaseJsonBytes,
        string installedVersion,
        string? hostRid,
        out string tagName,
        out string latestVersion,
        out bool canStageForHost,
        out string manifestRid,
        out string manifestSha256,
        out long manifestSize,
        out string archiveSha256,
        out long archiveSize,
        out string skipReason)
    {
        tagName = "";
        latestVersion = "";
        canStageForHost = false;
        manifestRid = "";
        manifestSha256 = "";
        manifestSize = 0;
        archiveSha256 = "";
        archiveSize = 0;
        skipReason = "";

        if (releaseJsonBytes is null || releaseJsonBytes.Length == 0 || releaseJsonBytes.Length > MaxReleaseMetadataBytes)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse((ReadOnlyMemory<byte>)releaseJsonBytes, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("draft", out JsonElement draft) || draft.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("prerelease", out JsonElement prerelease) || prerelease.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("tag_name", out JsonElement tag) || tag.ValueKind != JsonValueKind.String)
                return false;

            string? rawTag = tag.GetString();
            if (string.IsNullOrEmpty(rawTag)) return false;

            string parsedVersion = rawTag[0] is 'v' or 'V' ? rawTag.Substring(1) : rawTag;
            if (!OverlayManifest.IsValidVersion(parsedVersion)) return false;

            if (OverlayManifest.CompareVersions(parsedVersion, installedVersion) <= 0)
                return false;

            tagName = rawTag;
            latestVersion = parsedVersion;
            canStageForHost = !string.IsNullOrEmpty(hostRid) && Array.IndexOf(OverlayManifest.SupportedRids, hostRid) >= 0;

            if (canStageForHost)
            {
                manifestRid = hostRid!;
                if (!TryGetReleaseAssetDigests(root, tagName, manifestRid,
                        out manifestSha256, out manifestSize, out archiveSha256, out archiveSize, out string digestError))
                {
                    skipReason = "Skipped Optimum v" + latestVersion + " update notice: " + digestError + ".";
                    return false;
                }
                return true;
            }

            foreach (string candidateRid in OverlayManifest.SupportedRids)
            {
                if (TryGetReleaseAssetDigests(root, tagName, candidateRid,
                        out manifestSha256, out manifestSize, out archiveSha256, out archiveSize, out _))
                {
                    manifestRid = candidateRid;
                    return true;
                }
            }

            skipReason = "Skipped Optimum v" + latestVersion + " update notice: no published overlay manifest digests are available.";
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the two assets needed by the updater from one GitHub Releases API response. The response arrives over
    /// HTTPS, so its digests authenticate the bytes the release API says are attached to this exact published tag.
    /// </summary>
    public static bool TryGetReleaseAssetDigests(
        string releaseJson,
        string expectedTag,
        string rid,
        out string manifestSha256,
        out long manifestSize,
        out string archiveSha256,
        out long archiveSize,
        out string error)
    {
        manifestSha256 = "";
        manifestSize = 0;
        archiveSha256 = "";
        archiveSize = 0;
        error = "the release metadata is not valid";
        if (string.IsNullOrEmpty(releaseJson) || string.IsNullOrEmpty(expectedTag) || releaseJson.Length > MaxReleaseMetadataBytes ||
            !OverlayManifest.IsValidVersion(expectedTag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? expectedTag.Substring(1) : expectedTag) ||
            Array.IndexOf(OverlayManifest.SupportedRids, rid) < 0)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(releaseJson, new JsonDocumentOptions { MaxDepth = 16 });
            return TryGetReleaseAssetDigests(document.RootElement, expectedTag, rid,
                out manifestSha256, out manifestSize, out archiveSha256, out archiveSize, out error);
        }
        catch (JsonException)
        {
            error = "the GitHub release metadata is not valid JSON";
            return false;
        }
    }

    private static bool TryGetReleaseAssetDigests(
        JsonElement root,
        string expectedTag,
        string rid,
        out string manifestSha256,
        out long manifestSize,
        out string archiveSha256,
        out long archiveSize,
        out string error)
    {
        manifestSha256 = "";
        manifestSize = 0;
        archiveSha256 = "";
        archiveSize = 0;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("tag_name", out JsonElement tag) || tag.ValueKind != JsonValueKind.String || tag.GetString() != expectedTag ||
            !root.TryGetProperty("draft", out JsonElement draft) || draft.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("prerelease", out JsonElement prerelease) || prerelease.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
        {
            error = "the release metadata does not describe the expected published release";
            return false;
        }

        string version = expectedTag[0] is 'v' or 'V' ? expectedTag.Substring(1) : expectedTag;
        if (!TryReadAsset(assets, "optimum-manifest-" + rid + ".json", OverlayManifest.MaxManifestBytes,
                out manifestSha256, out manifestSize, out error) ||
            !TryReadAsset(assets, OverlayManifest.ExpectedArchiveName(version, rid), OverlayManifest.MaxArchiveBytes,
                out archiveSha256, out archiveSize, out error))
        {
            manifestSha256 = "";
            manifestSize = 0;
            archiveSha256 = "";
            archiveSize = 0;
            return false;
        }

        error = "";
        return true;
    }

    /// <summary>Validates the GitHub API's asset digest format and returns the digest without its algorithm prefix.</summary>
    private static bool TryReadAsset(JsonElement assets, string expectedName, long maximumSize, out string sha256, out long size, out string error)
    {
        sha256 = "";
        size = 0;
        error = "the GitHub release is missing " + expectedName;
        int matches = 0;
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out JsonElement name) ||
                name.ValueKind != JsonValueKind.String || name.GetString() != expectedName)
                continue;

            matches++;
            if (matches > 1)
            {
                error = "the GitHub release contains duplicate " + expectedName + " assets";
                return false;
            }
            if (!asset.TryGetProperty("state", out JsonElement state) || state.ValueKind != JsonValueKind.String || state.GetString() != "uploaded" ||
                !asset.TryGetProperty("size", out JsonElement assetSize) || assetSize.ValueKind != JsonValueKind.Number ||
                !assetSize.TryGetInt64(out size) || size <= 0 || size > maximumSize ||
                !asset.TryGetProperty("digest", out JsonElement digest) || digest.ValueKind != JsonValueKind.String)
            {
                error = "the GitHub release asset " + expectedName + " is incomplete or too large";
                return false;
            }

            string value = digest.GetString() ?? "";
            if (!value.StartsWith("sha256:", StringComparison.Ordinal) || !IsValidSha256Digest(value.Substring(7)))
            {
                error = "the GitHub release asset " + expectedName + " has no usable SHA-256 digest";
                return false;
            }
            sha256 = value.Substring(7);
        }

        if (matches == 1)
        {
            error = "";
            return true;
        }
        return false;
    }

    public static bool IsValidSha256Digest(string value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        return true;
    }

    public static bool MatchesSha256(byte[] bytes, string digest)
        => IsValidSha256Digest(digest) && string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), digest, StringComparison.OrdinalIgnoreCase);

    private static void Report(Action<StageProgress>? progress, string phase, long done, long total)
    {
        if (progress is not null) progress(new StageProgress(phase, done, total));
    }

    private HttpResponseMessage Get(Uri uri, CancellationToken cancellationToken)
    {
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new OverlayException(UpdateFailure.Network, "release URLs must use HTTPS");

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        HttpResponseMessage response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            Uri? finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new OverlayException(UpdateFailure.Network, "release request redirected away from HTTPS");
            response.EnsureSuccessStatusCode();
            return response;
        }
        catch (Exception)
        {
            response.Dispose();
            throw;
        }
    }

    private static void AbortResponse(object? state)
    {
        try
        {
            if (state is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private byte[] GetBytes(Uri uri, int maxBytes, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = Get(uri, cancellationToken);
        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
            throw new OverlayException(UpdateFailure.BadManifest, "a release file is larger than allowed");

        using Stream stream = response.Content.ReadAsStream(cancellationToken);
        using CancellationTokenRegistration cancelRegistration = cancellationToken.Register(AbortResponse, response);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 65536));
        byte[] chunk = new byte[8192];
        while (true)
        {
            int read;
            try
            {
                read = stream.Read(chunk, 0, chunk.Length);
            }
            catch (IOException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                throw new OverlayException(UpdateFailure.Network, ex.Message);
            }
            catch (ObjectDisposedException ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                throw new OverlayException(UpdateFailure.Network, ex.Message);
            }
            if (read <= 0) break;
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.Length + read > maxBytes)
                throw new OverlayException(UpdateFailure.BadManifest, "a release file is larger than allowed");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private void DownloadArchive(Uri uri, OverlayManifest manifest, string path, Action<StageProgress>? progress, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = Get(uri, cancellationToken);
        if (response.Content.Headers.ContentLength is long length && length != manifest.ArchiveSize)
            throw new OverlayException(UpdateFailure.BadArchive, "the archive size differs from the manifest");

        using Stream source = response.Content.ReadAsStream(cancellationToken);
        using CancellationTokenRegistration cancelRegistration = cancellationToken.Register(AbortResponse, response);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
        {
            byte[] chunk = new byte[81920];
            long total = 0;
            while (true)
            {
                int read;
                try
                {
                    read = source.Read(chunk, 0, chunk.Length);
                }
                catch (IOException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);
                    throw new OverlayException(UpdateFailure.Network, ex.Message);
                }
                catch (ObjectDisposedException ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);
                    throw new OverlayException(UpdateFailure.Network, ex.Message);
                }
                if (read <= 0) break;
                cancellationToken.ThrowIfCancellationRequested();
                total += read;
                if (total > manifest.ArchiveSize)
                    throw new OverlayException(UpdateFailure.BadArchive, "the archive is larger than the manifest says");
                hash.AppendData(chunk, 0, read);
                target.Write(chunk, 0, read);
                Report(progress, "download", total, manifest.ArchiveSize);
            }
            if (total != manifest.ArchiveSize)
                throw new OverlayException(UpdateFailure.BadArchive, "the archive is shorter than the manifest says");
        }

        if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new OverlayException(UpdateFailure.BadArchive, "the archive hash does not match the manifest");
    }

    private static void ExtractAndVerify(string archivePath, string destination, OverlayManifest manifest, Action<StageProgress>? progress, CancellationToken cancellationToken)
    {
        string top = manifest.ArchiveFileName.Substring(0, manifest.ArchiveFileName.Length - ".tar.gz".Length);
        var expected = new Dictionary<string, OverlayFile>(StringComparer.OrdinalIgnoreCase);
        foreach (OverlayFile file in manifest.Files) expected[file.Path] = file;
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string manifestCopy = "optimum-manifest.json";
        string manifestCopyForRid = "optimum-manifest-" + manifest.Rid + ".json";
        string root = Path.GetFullPath(destination);
        Directory.CreateDirectory(root);
        long totalBytes = 0;

        using FileStream archive = File.OpenRead(archivePath);
        using var gzip = new GZipStream(archive, CompressionMode.Decompress);
        using var reader = new TarReader(gzip, leaveOpen: false);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry(copyData: false)) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;

            string name = entry.Name.Replace('\\', '/');
            if (name.StartsWith("./", StringComparison.Ordinal)) name = name.Substring(2);
            if (name.EndsWith('/')) name = name.TrimEnd('/');
            if (name != top && !name.StartsWith(top + "/", StringComparison.Ordinal))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive has an entry outside its folder");
            string relative = name == top ? "" : name.Substring(top.Length + 1);

            if (entry.EntryType == TarEntryType.Directory)
            {
                if (relative.Length != 0 && !OverlayManifest.IsSafeRelativePath(relative))
                    throw new OverlayException(UpdateFailure.BadArchive, "the archive has an unsafe folder name");
                continue;
            }
            if (entry.EntryType != TarEntryType.RegularFile && entry.EntryType != TarEntryType.V7RegularFile)
                throw new OverlayException(UpdateFailure.BadArchive, "the archive has an entry that is not a plain file");
            if (!OverlayManifest.IsSafeRelativePath(relative))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive has an unsafe file name");

            bool isManifestCopy = relative == manifestCopy || relative == manifestCopyForRid;
            if (!isManifestCopy && !expected.ContainsKey(relative))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive carries a file the manifest does not list");
            if (!written.Add(relative))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive carries a file twice");

            string target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive tries to write outside its folder");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            long limit = isManifestCopy ? OverlayManifest.MaxManifestBytes : expected[relative].Size;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            using (Stream? data = entry.DataStream)
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (data is not null)
                {
                    byte[] chunk = new byte[81920];
                    int read;
                    while ((read = data.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        size += read;
                        totalBytes += read;
                        if (size > limit || totalBytes > OverlayManifest.MaxArchiveBytes)
                            throw new OverlayException(UpdateFailure.BadArchive, relative + " is larger than the manifest says");
                        hash.AppendData(chunk, 0, read);
                        output.Write(chunk, 0, read);
                    }
                }
            }

            if (!isManifestCopy)
            {
                OverlayFile want = expected[relative];
                if (size != want.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), want.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new OverlayException(UpdateFailure.BadArchive, relative + " does not match the manifest");
            }

            if (!OperatingSystem.IsWindows())
            {
                bool executable = (entry.Mode & UnixFileMode.UserExecute) != 0;
                File.SetUnixFileMode(target, executable
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            }
            Report(progress, "verify", written.Count, manifest.Files.Count);
        }

        foreach (OverlayFile file in manifest.Files)
            if (!written.Contains(file.Path))
                throw new OverlayException(UpdateFailure.BadArchive, "the archive is missing " + file.Path);
    }

    /// <summary>
    /// The folder of a copy of <paramref name="version"/> staged earlier for <paramref name="gameVersion"/>, or null.
    /// The current release metadata must supply the manifest digest again; a digest stored beside the manifest is not a trust anchor.
    /// </summary>
    public static string? FindStaged(string gameDir, string version, string rid, string gameVersion, string manifestSha256, out OverlayManifest? manifest)
    {
        manifest = null;
        try
        {
            if (string.IsNullOrEmpty(gameVersion)) return null;
            string directory = Path.Combine(gameDir, PendingFolder.Replace('/', Path.DirectorySeparatorChar), version + "-" + rid);
            if (!TryValidateStaged(directory, manifestSha256, out manifest, out string _) || manifest is null) return null;
            if (manifest.OptimumVersion != version || manifest.Rid != rid || !manifest.SupportsGameVersion(gameVersion))
            {
                manifest = null;
                return null;
            }
            return directory;
        }
        catch (Exception)
        {
            manifest = null;
            return null;
        }
    }

    /// <summary>Validates a staged manifest against the digest obtained over HTTPS and all files against that manifest.</summary>
    public static bool TryValidateStaged(string directory, string manifestSha256, out OverlayManifest? manifest, out string error)
    {
        manifest = null;
        try
        {
            if (!IsValidSha256Digest(manifestSha256))
            {
                error = "the release has no usable manifest digest";
                return false;
            }
            string manifestPath = Path.Combine(directory, StagedManifest);
            if (!File.Exists(manifestPath))
            {
                error = "the staged update has no manifest";
                return false;
            }
            byte[] manifestBytes = File.ReadAllBytes(manifestPath);
            if (!MatchesSha256(manifestBytes, manifestSha256))
            {
                error = "the staged manifest does not match the GitHub release asset digest";
                return false;
            }
            if (!OverlayManifest.TryParse(manifestBytes, out manifest, out error) || manifest is null) return false;
            string markerPath = Path.Combine(directory, StagedMarker);
            if (!File.Exists(markerPath))
            {
                error = "the staged update has no marker";
                manifest = null;
                return false;
            }
            StagedMarkerData? marker = JsonSerializer.Deserialize<StagedMarkerData>(File.ReadAllText(markerPath));
            if (marker is null || marker.Version != manifest.OptimumVersion || marker.Rid != manifest.Rid ||
                marker.ArchiveSha256 != manifest.ArchiveSha256 || marker.ManifestSha256 != manifestSha256)
            {
                error = "the staged marker does not match the verified manifest";
                manifest = null;
                return false;
            }
            foreach (OverlayFile file in manifest.Files)
            {
                string path = Path.Combine(directory, file.Path.Replace('/', Path.DirectorySeparatorChar));
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != file.Size)
                {
                    error = "the staged file " + file.Path + " is missing or changed";
                    manifest = null;
                    return false;
                }
                using FileStream stream = File.OpenRead(path);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    error = "the staged file " + file.Path + " does not match the manifest";
                    manifest = null;
                    return false;
                }
            }
            error = "";
            return true;
        }
        catch (Exception)
        {
            manifest = null;
            error = "the staged update could not be verified";
            return false;
        }
    }

    /// <summary>Checks the staged manifest digest and helper executable without retaining a parsed manifest in memory.</summary>
    public static bool IsLaunchHelperValid(string directory, string manifestSha256, bool windows)
    {
        try
        {
            byte[] manifestBytes = File.ReadAllBytes(Path.Combine(directory, StagedManifest));
            if (!MatchesSha256(manifestBytes, manifestSha256)) return false;
            if (!OverlayManifest.TryParse(manifestBytes, out OverlayManifest? manifest, out _) || manifest is null) return false;
            return IsHelperExecutableValid(directory, manifest, windows);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Checks the manifest and the helper executable before the game starts that helper.</summary>
    public static bool IsLaunchHelperValid(string directory, string manifestSha256, OverlayManifest manifest, bool windows)
    {
        try
        {
            byte[] manifestBytes = File.ReadAllBytes(Path.Combine(directory, StagedManifest));
            if (!MatchesSha256(manifestBytes, manifestSha256)) return false;
            return IsHelperExecutableValid(directory, manifest, windows);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsHelperExecutableValid(string directory, OverlayManifest manifest, bool windows)
    {
        string relativePath = windows ? "optimum.exe" : "optimum";
        OverlayFile? helper = null;
        foreach (OverlayFile file in manifest.Files)
            if (string.Equals(file.Path, relativePath, StringComparison.Ordinal)) { helper = file; break; }
        if (helper is null) return false;
        string helperPath = Path.Combine(directory, relativePath);
        var info = new FileInfo(helperPath);
        if (!info.Exists || info.Length != helper.Size) return false;
        using FileStream stream = File.OpenRead(helperPath);
        return string.Equals(Convert.ToHexString(SHA256.HashData(stream)), helper.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes every staged copy of <paramref name="version"/>, so one that just failed to apply is not offered again.</summary>
    public static void RemoveStaged(string gameDir, string version)
    {
        try
        {
            string pending = Path.Combine(gameDir, PendingFolder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(pending) || !OverlayManifest.IsValidVersion(version)) return;
            foreach (string directory in Directory.EnumerateDirectories(pending, version + "-*"))
                TryDelete(directory);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Removes staged copies of versions that are no longer newer than the installed one. The helper cannot delete the
    /// folder it ran from on Windows, so the first start after an update does it.
    /// </summary>
    public static void SweepStale(string gameDir, string installedVersion)
    {
        try
        {
            string pending = Path.Combine(gameDir, PendingFolder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(pending)) return;
            foreach (string directory in Directory.EnumerateDirectories(pending))
            {
                string name = Path.GetFileName(directory);
                int dash = name.IndexOf('-');
                if (dash <= 0) continue;
                string version = name.Substring(0, dash);
                if (OverlayManifest.IsValidVersion(version) && OverlayManifest.CompareVersions(version, installedVersion) <= 0)
                    TryDelete(directory);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Removes temporary folders a killed run left behind, once they are old enough not to belong to a live one.</summary>
    private static void SweepTemporaryFolders(string pending)
    {
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(pending, ".tmp-*"))
                if (Directory.GetCreationTimeUtc(directory) < DateTime.UtcNow.AddHours(-1)) TryDelete(directory);
        }
        catch (Exception)
        {
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private sealed class StagedMarkerData
    {
        public StagedMarkerData(string version, string rid, string archiveSha256, string manifestSha256, DateTimeOffset stagedAtUtc)
        {
            Version = version;
            Rid = rid;
            ArchiveSha256 = archiveSha256;
            ManifestSha256 = manifestSha256;
            StagedAtUtc = stagedAtUtc;
        }

        public string Version { get; }
        public string Rid { get; }
        public string ArchiveSha256 { get; }
        public string ManifestSha256 { get; }
        public DateTimeOffset StagedAtUtc { get; }
    }

    private sealed class OverlayException : Exception
    {
        public int Failure { get; }
        public OverlayException(int failure, string message) : base(message) => Failure = failure;
    }
}
