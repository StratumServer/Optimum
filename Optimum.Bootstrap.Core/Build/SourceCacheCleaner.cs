using Optimum.Bootstrap.Core.Paths;
using Optimum.Bootstrap.Core.Platform;

namespace Optimum.Bootstrap.Core.Build;

/// <summary>Summary of a best-effort source cache cleanup pass.</summary>
public sealed record SourceCacheCleanupResult(
    int RemovedDirectories,
    IReadOnlyList<string> FailedDirectories)
{
    public static readonly SourceCacheCleanupResult Empty = new(0, []);
}

/// <summary>
/// Prunes previous versioned <c>src-*</c> source caches under
/// <see cref="SourceCache.ContainerDirectory"/> and cleans transient build and
/// extraction outputs from an active cached checkout after deployment.
///
/// Never touches developer checkouts outside the source cache container, never
/// touches non-managed sibling folders such as <c>tools</c> or <c>logs</c>,
/// coordinates across concurrent installer instances via per-checkout lock files,
/// and never follows symbolic links or NTFS junctions.
/// </summary>
public static class SourceCacheCleaner
{
    internal const string CheckoutLockFileName = ".optimum-cache.lock";
    private static readonly TimeSpan ActiveStagingGracePeriod = TimeSpan.FromMinutes(10);

    private static readonly string[] TopLevelTransientDirectories =
    [
        ".baseline",
        "baseline",
        ".build",
        "build",
        "VintagestoryApi",
        "Cairo",
        "VSEssentials",
        "VSSurvivalMod",
        "VSCreativeMod",
        "bin",
        "obj",
        "dist",
        "publish",
    ];

    /// <summary>
    /// Acquires an OS-enforced exclusive lock file inside <paramref name="checkoutDirectory"/>
    /// so another installer instance will not prune or move files out of an in-use cache.
    /// Returns null if the directory is missing, is a link, or is already locked.
    /// </summary>
    internal static IDisposable? TryAcquireCheckoutLock(string checkoutDirectory)
    {
        if (string.IsNullOrWhiteSpace(checkoutDirectory)
            || !Directory.Exists(checkoutDirectory)
            || IsReparsePointOrLink(checkoutDirectory))
        {
            return null;
        }

        string lockPath = Path.Combine(checkoutDirectory, CheckoutLockFileName);
        if (IsReparsePointOrLink(lockPath))
            return null;

        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns true when another process currently holds the checkout lock or when a
    /// staging/backup folder was modified within the active clone grace window.
    /// </summary>
    internal static bool IsCheckoutInUse(string checkoutDirectory, OsKind os, DateTime? utcNow = null)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(checkoutDirectory));
        if (SourceCache.IsTransientStagingEntryName(name, os))
        {
            try
            {
                DateTime now = utcNow ?? DateTime.UtcNow;
                DateTime lastWrite = Directory.GetLastWriteTimeUtc(checkoutDirectory);
                if (now - lastWrite < ActiveStagingGracePeriod)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        using IDisposable? held = TryAcquireCheckoutLock(checkoutDirectory);
        return held is null;
    }

    /// <summary>
    /// Deletes older managed <c>src-*</c> sibling directories in
    /// <see cref="SourceCache.ContainerDirectory"/> while preserving
    /// <paramref name="keepDirectory"/>, in-use checkouts, and any unrelated folders.
    /// </summary>
    public static SourceCacheCleanupResult PrunePreviousVersions(
        ISystemProbe probe,
        string? keepDirectory,
        string? overrideRoot = null,
        IBuildObserver? observer = null,
        CancellationToken cancellationToken = default)
    {
        string container = SourceCache.ContainerDirectory(probe, overrideRoot);
        if (!Directory.Exists(container))
            return SourceCacheCleanupResult.Empty;

        if (IsReparsePointOrLink(container))
        {
            observer?.Log(LogLevel.Warn, $"Skipped source cache cleanup because {container} is a symbolic link.");
            return SourceCacheCleanupResult.Empty;
        }

        string? keepCanonical = string.IsNullOrWhiteSpace(keepDirectory)
            ? null
            : InstallPathGuard.Canonical(probe, keepDirectory);
        StringComparison pathComparison = SourceCache.PathComparison(probe.Os);

        int removed = 0;
        List<string>? failed = null;

        try
        {
            foreach (string candidate in Directory.EnumerateDirectories(container))
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                string name = Path.GetFileName(candidate);
                if (!SourceCache.IsManagedEntryName(name, probe.Os))
                    continue;

                string candidateCanonical = InstallPathGuard.Canonical(probe, candidate);
                if (keepCanonical is not null && string.Equals(candidateCanonical, keepCanonical, pathComparison))
                    continue;

                if (IsReparsePointOrLink(candidate))
                {
                    observer?.Log(LogLevel.Warn, $"Skipped symbolic link in source cache: {name}");
                    continue;
                }

                if (IsCheckoutInUse(candidate, probe.Os))
                {
                    observer?.Log(LogLevel.Info, $"Skipped in-use source cache: {name}");
                    continue;
                }

                if (TryDeleteDirectoryTree(candidate, out string? error))
                {
                    removed++;
                }
                else
                {
                    failed ??= [];
                    failed.Add(candidate);
                    observer?.Log(LogLevel.Warn, $"Could not remove old source cache {name}: {error}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            observer?.Log(LogLevel.Warn, $"Could not inspect source cache directory {container}: {ex.Message}");
        }

        if (removed > 0)
        {
            string noun = removed == 1 ? "cache" : "caches";
            observer?.Log(LogLevel.Info, $"Removed {removed} previous source {noun}.");
        }

        return new SourceCacheCleanupResult(removed, failed ?? (IReadOnlyList<string>)[]);
    }

    /// <summary>
    /// Removes transient extraction, decompilation, and build outputs inside a
    /// managed <c>src-*</c> checkout while preserving the git checkout and any
    /// verified Vintage Story archives under <c>.vanilla/archives</c>.
    /// </summary>
    public static SourceCacheCleanupResult CleanBuildArtifacts(
        ISystemProbe probe,
        string repoRoot,
        string? overrideRoot = null,
        IBuildObserver? observer = null,
        CancellationToken cancellationToken = default)
    {
        if (!SourceCache.IsManagedCheckoutPath(probe, repoRoot, overrideRoot))
            return SourceCacheCleanupResult.Empty;

        string container = SourceCache.ContainerDirectory(probe, overrideRoot);
        if (IsReparsePointOrLink(container))
        {
            observer?.Log(LogLevel.Warn, $"Skipped build cache cleanup because {container} is a symbolic link.");
            return SourceCacheCleanupResult.Empty;
        }

        string trimmedRepoRoot = Path.TrimEndingDirectorySeparator(repoRoot);
        if (!Directory.Exists(trimmedRepoRoot) || IsReparsePointOrLink(trimmedRepoRoot))
            return SourceCacheCleanupResult.Empty;

        using IDisposable? checkoutLock = TryAcquireCheckoutLock(trimmedRepoRoot);
        if (checkoutLock is null)
        {
            observer?.Log(LogLevel.Info, $"Skipped build cache cleanup because {Path.GetFileName(trimmedRepoRoot)} is in use.");
            return SourceCacheCleanupResult.Empty;
        }

        int removed = 0;
        List<string>? failed = null;

        TryDeleteFile(Path.Combine(trimmedRepoRoot, ".bootstrap-complete"), ref failed, observer);

        string vanillaRoot = Path.Combine(trimmedRepoRoot, ".vanilla");
        if (Directory.Exists(vanillaRoot) && !IsReparsePointOrLink(vanillaRoot))
        {
            // Drop the extraction verification stamp first so an interrupted cleanup
            // never leaves a stamp vouching for a partial extraction tree. Only delete
            // extracted subdirectories once the stamp is confirmed absent.
            string stampPath = ExtractionCacheGuard.StampPath(trimmedRepoRoot);
            bool stampCleared = TryDeleteFile(stampPath, ref failed, observer) && !File.Exists(stampPath);
            if (stampCleared)
            {
                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(vanillaRoot))
                    {
                        if (cancellationToken.IsCancellationRequested)
                            break;

                        string subName = Path.GetFileName(subDir);
                        if (string.Equals(subName, "archives", StringComparison.OrdinalIgnoreCase))
                            continue;

                        RemoveCandidateDirectory(subDir, ref removed, ref failed, observer);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    observer?.Log(LogLevel.Warn, $"Could not inspect .vanilla cache: {ex.Message}");
                }
            }
        }

        foreach (string relative in TopLevelTransientDirectories)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            RemoveCandidateDirectory(Path.Combine(trimmedRepoRoot, relative), ref removed, ref failed, observer);
        }

        // Remove bin/ and obj/ directories inside direct subprojects (for example
        // Optimum.Launcher/bin, Optimum.Patcher/obj) without descending into .git
        // or following symbolic links.
        try
        {
            foreach (string projectDir in Directory.EnumerateDirectories(trimmedRepoRoot))
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                string name = Path.GetFileName(projectDir);
                if (name.StartsWith('.') || IsReparsePointOrLink(projectDir))
                    continue;

                RemoveCandidateDirectory(Path.Combine(projectDir, "bin"), ref removed, ref failed, observer);
                RemoveCandidateDirectory(Path.Combine(projectDir, "obj"), ref removed, ref failed, observer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            observer?.Log(LogLevel.Warn, $"Could not inspect subproject build directories: {ex.Message}");
        }

        if (removed > 0)
        {
            string archivesDir = Path.Combine(vanillaRoot, "archives");
            bool keptArchive = Directory.Exists(archivesDir)
                && !IsReparsePointOrLink(archivesDir)
                && HasAnyFile(archivesDir);
            string suffix = keptArchive ? " (verified client archive kept)." : ".";
            observer?.Log(LogLevel.Info, $"Cleaned temporary build cache{suffix}");
        }

        return new SourceCacheCleanupResult(removed, failed ?? (IReadOnlyList<string>)[]);
    }

    /// <summary>
    /// Returns true when <paramref name="path"/> is a symbolic link or reparse point,
    /// false when it is a regular entry or does not exist. Trims trailing separators
    /// so POSIX <c>lstat</c> never dereferences a directory symlink. Fails closed on
    /// access errors.
    /// </summary>
    internal static bool IsReparsePointOrLink(string path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        string trimmed = Path.TrimEndingDirectorySeparator(path);
        if (trimmed.Length == 0)
            trimmed = path;

        try
        {
            return File.GetAttributes(trimmed).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Deletes a real directory tree (never a symbolic link root), retrying after a
    /// top-down permission/read-only reset so read-only Git pack files on Windows and
    /// restrictive directory modes on Unix delete cleanly.
    /// </summary>
    internal static bool TryDeleteDirectoryTree(string directory, out string? error)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(directory);
        if (IsReparsePointOrLink(trimmed))
        {
            error = "target is a symbolic link";
            return false;
        }

        try
        {
            Directory.Delete(trimmed, recursive: true);
            error = null;
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if (IsReparsePointOrLink(trimmed))
            {
                error = "target became a symbolic link";
                return false;
            }

            try
            {
                ClearReadOnlyAttributes(trimmed);
                if (IsReparsePointOrLink(trimmed))
                {
                    error = "target became a symbolic link";
                    return false;
                }

                Directory.Delete(trimmed, recursive: true);
                error = null;
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                error = null;
                return true;
            }
            catch (Exception retryEx) when (retryEx is UnauthorizedAccessException or IOException)
            {
                error = retryEx.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// Top-down iterative traversal that restores directory read/write/execute permissions
    /// before enumerating children, without allocating a full-tree list or following
    /// symbolic links / NTFS junctions.
    /// </summary>
    internal static void ClearReadOnlyAttributes(string directory)
    {
        string trimmedRoot = Path.TrimEndingDirectorySeparator(directory);
        if (!Directory.Exists(trimmedRoot) || IsReparsePointOrLink(trimmedRoot))
            return;

        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(trimmedRoot));

        while (pending.Count > 0)
        {
            DirectoryInfo current = pending.Pop();
            if (IsReparsePointOrLink(current.FullName))
                continue;

            MakeEntryWritable(current, isDirectory: true);

            IEnumerable<FileSystemInfo> children;
            try
            {
                children = current.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                foreach (FileSystemInfo child in children)
                {
                    if (IsReparsePointOrLink(child.FullName))
                        continue;

                    if (child is DirectoryInfo subDir)
                        pending.Push(subDir);
                    else
                        MakeEntryWritable(child, isDirectory: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort; final Directory.Delete surfaces any remaining failure.
            }
        }
    }

    private static void MakeEntryWritable(FileSystemInfo entry, bool isDirectory)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                FileAttributes attributes = File.GetAttributes(entry.FullName);
                if (!attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.ReadOnly))
                    File.SetAttributes(entry.FullName, attributes & ~FileAttributes.ReadOnly);
            }
            else
            {
                UnixFileMode mode = File.GetUnixFileMode(entry.FullName);
                UnixFileMode needed = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | (isDirectory ? UnixFileMode.UserExecute : UnixFileMode.None);
                if ((mode & needed) != needed)
                    File.SetUnixFileMode(entry.FullName, mode | needed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; the final delete reports any remaining failure.
        }
    }

    private static void RemoveCandidateDirectory(
        string directory,
        ref int removed,
        ref List<string>? failed,
        IBuildObserver? observer)
    {
        if (!Directory.Exists(directory))
            return;

        if (IsReparsePointOrLink(directory))
        {
            observer?.Log(LogLevel.Warn, $"Skipped symbolic link during cache cleanup: {Path.GetFileName(directory)}");
            return;
        }

        if (TryDeleteDirectoryTree(directory, out string? error))
        {
            removed++;
        }
        else
        {
            failed ??= [];
            failed.Add(directory);
            observer?.Log(LogLevel.Warn, $"Could not clean {Path.GetFileName(directory)}: {error}");
        }
    }

    private static bool TryDeleteFile(string path, ref List<string>? failed, IBuildObserver? observer)
    {
        if (IsReparsePointOrLink(path))
        {
            observer?.Log(LogLevel.Warn, $"Skipped symbolic link during cache cleanup: {Path.GetFileName(path)}");
            failed ??= [];
            failed.Add(path);
            return false;
        }

        if (!File.Exists(path))
            return true;

        try
        {
            File.Delete(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (!IsReparsePointOrLink(path))
                {
                    MakeEntryWritable(new FileInfo(path), isDirectory: false);
                    File.Delete(path);
                    return true;
                }
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (Exception retryEx) when (retryEx is IOException or UnauthorizedAccessException)
            {
                ex = retryEx;
            }

            failed ??= [];
            failed.Add(path);
            observer?.Log(LogLevel.Warn, $"Could not remove {Path.GetFileName(path)}: {ex.Message}");
            return false;
        }
    }

    private static bool HasAnyFile(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
