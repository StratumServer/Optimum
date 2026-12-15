using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Optimum.Bootstrap.Core.Install;
using Optimum.Bootstrap.Core.Platform;

namespace Optimum.Bootstrap.Core.Paths;

public sealed record InstallPathRequest(
    string InstallDirectory,
    string? DataPath = null,
    string? VintageStoryDirectory = null,
    string? WorkspaceRoot = null,
    string? BuildRoot = null);

public sealed record InstallPathVerdict(bool Ok, string? Rejection, bool ForeignFiles = false)
{
    public static readonly InstallPathVerdict Allowed = new(true, null);

    public static InstallPathVerdict Reject(string reason) => new(false, reason);

    /// <summary>The folder has files that Optimum did not put there.</summary>
    public static InstallPathVerdict RejectForeignFiles() => new(false, InstallPathGuard.ForeignFilesMessage, ForeignFiles: true);
}

/// <summary>
/// Consolidates <c>guard_install_dir</c> from <c>scripts/install-linux.sh</c> and
/// <c>Assert-SafeInstallerPaths</c> from <c>scripts/install-windows.ps1</c>, plus
/// a symlink-component walk. Every current installer refuses a different subset
/// of these; the new one refuses all of them on every platform.
/// </summary>
public static partial class InstallPathGuard
{
    public static InstallPathVerdict Check(ISystemProbe probe, InstallPathRequest request)
    {
        string raw = request.InstallDirectory;
        if (string.IsNullOrWhiteSpace(raw))
            return InstallPathVerdict.Reject("The install directory is empty.");

        if (IsFilesystemRoot(probe, raw))
            return InstallPathVerdict.Reject($"The install directory cannot be a filesystem or drive root: {raw.Trim()}");

        string install = Canonical(probe, raw);

        if (PathEquals(probe, install, Canonical(probe, probe.HomeDirectory)))
            return InstallPathVerdict.Reject("The install directory cannot be your home directory.");

        foreach (string reserved in ReservedDirectories(probe))
        {
            if (PathEquals(probe, install, reserved))
                return InstallPathVerdict.Reject($"The install directory cannot be {reserved}.");
        }

        // Leaf only: a symlinked home or a symlinked parent (a second drive
        // mounted at ~/Games) is normal and the OS resolves it consistently. A
        // symlinked install directory itself is the risk, because the
        // transactional install and uninstall would then operate on the link's
        // target rather than the directory the user named.
        if (probe.PathExists(install) && probe.IsSymbolicLink(install))
            return InstallPathVerdict.Reject($"The install directory is a symbolic link: {install}. Choose a real directory.");

        if (probe.FileExists(install))
            return InstallPathVerdict.Reject($"A file already exists at the install directory path: {install}. Choose a folder.");

        foreach (string vsDir in KnownVintageStoryDirectories(probe))
        {
            if (IsWithinOrEqual(probe, install, Canonical(probe, vsDir)))
                return InstallPathVerdict.Reject(
                    $"The install directory cannot be inside a Vintage Story installation ({vsDir}). Optimum installs to a separate location.");
        }

        if (LooksLikeVanillaGame(probe, install))
            return InstallPathVerdict.Reject(
                "The install directory already holds a vanilla Vintage Story installation. Optimum installs to a separate location.");

        if (HoldsForeignFiles(probe, install))
            return InstallPathVerdict.RejectForeignFiles();

        foreach ((string? other, string name) in NamedNeighbours(request))
        {
            if (other is null)
                continue;
            string canonicalOther = Canonical(probe, other);
            if (IsWithinOrEqual(probe, install, canonicalOther) || IsWithinOrEqual(probe, canonicalOther, install))
                return InstallPathVerdict.Reject($"The install directory cannot overlap {name}.");
        }

        if (request.DataPath is { } dataRaw && !string.IsNullOrWhiteSpace(dataRaw))
        {
            string data = Canonical(probe, dataRaw);
            if (probe.PathExists(data) && probe.IsSymbolicLink(data))
                return InstallPathVerdict.Reject($"The data path is a symbolic link: {data}. Choose a real directory.");
            if (IsWithinOrEqual(probe, data, install))
                return InstallPathVerdict.Reject("The data path cannot be inside the install directory.");
            foreach (string vsDir in KnownVintageStoryDirectories(probe))
            {
                if (IsWithinOrEqual(probe, data, Canonical(probe, vsDir)))
                    return InstallPathVerdict.Reject("The data path cannot be inside a Vintage Story installation.");
            }
            foreach ((string? other, string name) in NamedNeighbours(request))
            {
                if (other is not null && IsWithinOrEqual(probe, data, Canonical(probe, other)))
                    return InstallPathVerdict.Reject($"The data path cannot be inside {name}.");
            }
        }

        return InstallPathVerdict.Allowed;
    }

    /// <summary>Shown when the chosen folder has files that Optimum did not put there.</summary>
    public const string ForeignFilesMessage =
        "This folder is not an empty folder or an Optimum install. Choose an empty folder, or a new folder such as Optimum inside it.";

    /// <summary>
    /// True when the directory holds an Optimum install: the manifest the .NET installer and the Linux
    /// scripts write, the completion marker the Windows packaging writes, or the launcher assembly that
    /// every package carries, which also identifies installs older than either marker.
    /// </summary>
    public static bool IsOptimumInstall(ISystemProbe probe, string directory) =>
        probe.FileExists(Path.Combine(directory, InstallManifest.RelativePath))
        || probe.FileExists(Path.Combine(directory, PackageCompleteMarker))
        || probe.FileExists(Path.Combine(directory, LauncherAssembly));

    /// <summary>
    /// True when the directory has any entry and is not an Optimum install. An install replaces only
    /// an empty folder or an Optimum install, because it moves the old contents aside and deletes them.
    /// </summary>
    public static bool HoldsForeignFiles(ISystemProbe probe, string directory)
    {
        if (!probe.DirectoryExists(directory) || IsOptimumInstall(probe, directory))
            return false;

        // An unreadable folder cannot be shown to be empty, so it is not safe to replace.
        return probe.DirectoryHasEntries(directory) is not false;
    }

    private const string PackageCompleteMarker = ".optimum/package-complete";

    private const string LauncherAssembly = "Optimum.dll";

    private static IEnumerable<(string? Path, string Name)> NamedNeighbours(InstallPathRequest request)
    {
        yield return (request.VintageStoryDirectory, "the Vintage Story directory");
        yield return (request.WorkspaceRoot, "the Optimum workspace");
        yield return (request.BuildRoot, "the temporary build directory");
    }

    private static bool IsFilesystemRoot(ISystemProbe probe, string raw)
    {
        string trimmed = raw.Trim();
        if (probe.Os == OsKind.Windows)
            return WindowsDriveRoot().IsMatch(trimmed) || trimmed is "\\" or "/";
        return trimmed == "/";
    }

    private static IEnumerable<string> ReservedDirectories(ISystemProbe probe)
    {
        if (probe.Os != OsKind.Windows)
        {
            string home = probe.HomeDirectory;
            string xdg = probe.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
                ? x
                : Path.Combine(home, ".local", "share");
            yield return Canonical(probe, xdg);
            yield return Canonical(probe, Path.Combine(home, ".local"));
        }
    }

    private static IEnumerable<string> KnownVintageStoryDirectories(ISystemProbe probe)
    {
        string home = probe.HomeDirectory;
        switch (probe.Os)
        {
            case OsKind.Windows:
                foreach (string var in new[] { "APPDATA", "LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)" })
                {
                    if (probe.GetEnvironmentVariable(var) is { Length: > 0 } value)
                        yield return Path.Combine(value, "Vintagestory");
                }
                break;
            case OsKind.MacOs:
                yield return Path.Combine(home, "Library", "Application Support", "vintagestory");
                yield return "/Applications/Vintagestory.app";
                break;
            default:
                yield return Path.Combine(home, ".local", "share", "vintagestory");
                yield return Path.Combine(home, "ApplicationData", "vintagestory");
                yield return "/opt/vintagestory";
                break;
        }
    }

    private static bool LooksLikeVanillaGame(ISystemProbe probe, string directory)
    {
        char sep = probe.Os == OsKind.Windows ? '\\' : '/';
        string d = directory.TrimEnd('\\', '/');
        bool hasGame = probe.FileExists(d + sep + "Vintagestory")
            || probe.FileExists(d + sep + "Vintagestory.exe");
        bool hasOptimum = probe.FileExists(d + sep + "Optimum")
            || probe.FileExists(d + sep + "Optimum.exe");
        return hasGame && !hasOptimum;
    }

    internal static string Canonical(ISystemProbe probe, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        string trimmed = path.Trim();

        if (ProbeMatchesHost(probe))
        {
            try { trimmed = Path.GetFullPath(trimmed); }
            catch (ArgumentException) { /* fall through to string normalization */ }
        }

        char sep = probe.Os == OsKind.Windows ? '\\' : '/';
        trimmed = CollapseRelativeSegments(trimmed, sep);

        if (probe.Os == OsKind.Windows)
        {
            if (WindowsDriveRoot().IsMatch(trimmed))
                return trimmed.Length == 2 ? trimmed + "\\" : trimmed;
            return trimmed.TrimEnd('\\');
        }

        trimmed = trimmed.Replace('\\', '/').TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    internal static string CollapseRelativeSegments(string path, char sep)
    {
        bool isAbsolute = path.StartsWith('/') || path.StartsWith('\\');
        bool hasWindowsDrive = path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':';
        string prefix = string.Empty;

        if (hasWindowsDrive)
        {
            prefix = path[..2];
            path = path[2..];
            if (path.StartsWith('/') || path.StartsWith('\\'))
            {
                prefix += sep;
                path = path.TrimStart('/', '\\');
            }
        }
        else if (isAbsolute)
        {
            prefix = sep.ToString();
        }

        string[] parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);

        foreach (string part in parts)
        {
            if (part == ".")
                continue;
            if (part == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
            }
            else
            {
                stack.Add(part);
            }
        }

        string joined = string.Join(sep, stack);
        return prefix + joined;
    }

    private static bool ProbeMatchesHost(ISystemProbe probe) => probe.Os switch
    {
        OsKind.Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows),
        OsKind.MacOs => RuntimeInformation.IsOSPlatform(OSPlatform.OSX),
        _ => RuntimeInformation.IsOSPlatform(OSPlatform.Linux),
    };

    private static StringComparison Comparison(ISystemProbe probe) =>
        probe.Os == OsKind.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool PathEquals(ISystemProbe probe, string a, string b) =>
        string.Equals(a, b, Comparison(probe));

    internal static bool IsWithinOrEqual(ISystemProbe probe, string child, string parent)
    {
        if (PathEquals(probe, child, parent))
            return true;
        char sep = probe.Os == OsKind.Windows ? '\\' : '/';
        return child.StartsWith(parent + sep, Comparison(probe));
    }

    [GeneratedRegex(@"^[A-Za-z]:[\\/]?$")]
    private static partial Regex WindowsDriveRoot();
}
