using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SkyCareer.Application.Efb;

/// <summary>State of the EFB package in a Community folder.</summary>
/// <param name="Version">Package version from its manifest; null when not installed.</param>
/// <param name="Port">Port the installed shell connects to; null when not installed or unreadable.</param>
/// <param name="Current">The installed files equal the shipped shell (false after a changed shell, even at the same version).</param>
public sealed record EfbInstallState(bool Installed, string? Version, int? Port, bool Current = true)
{
    public static readonly EfbInstallState None = new(false, null, null);

    /// <summary>Installed, but from another app version, for another port or with other files: install again.</summary>
    public bool Outdated(string appVersion, int port) => Installed && (!Current || Version != appVersion || Port != port);
}

/// <summary>
/// Installs the EFB shell (efb/package in the repo, shipped as efb/package next to the exe) as an MSFS 2024
/// Community package. html_ui-only packages need no fspackagetool: MSFS reads the files listed in layout.json, and
/// the manifest describes the package. Both are written at install time, as is the port in the shell's JS.
/// </summary>
public static partial class EfbPackage
{
    /// <summary>Folder name of the package in Community.</summary>
    public const string PackageName = "skycareer-efb";
    /// <summary>App folder below html_ui/efb_ui/efb_apps; also the JS/CSS file names.</summary>
    public const string AppName = "SkyCareerEfb";
    public const int DefaultPort = 47811;
    /// <summary>Placeholder in the built shell; the installer turns "SKYCAREER_PORT=%%SKYCAREER_PORT%%" into "SKYCAREER_PORT=47811".</summary>
    public const string PortPlaceholder = "%%SKYCAREER_PORT%%";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [GeneratedRegex("""^\s*InstalledPackagesPath\s+"([^"]+)"\s*$""", RegexOptions.Multiline)]
    private static partial Regex InstalledPackagesPathLine();

    [GeneratedRegex(@"SKYCAREER_PORT=(\d+)")]
    private static partial Regex InstalledPort();

    /// <summary>Where MSFS 2024 keeps its UserCfg.opt: Microsoft Store and Steam installs.</summary>
    public static IReadOnlyList<string> UserCfgCandidates() =>
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft Flight Simulator 2024", "UserCfg.opt")
    ];

    /// <summary>The packages folder named in a UserCfg.opt; null when the line is missing.</summary>
    public static string? InstalledPackagesPath(string userCfg) =>
        InstalledPackagesPathLine().Match(userCfg) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>Existing Community folders of all MSFS 2024 installs found (Store first).</summary>
    public static IReadOnlyList<string> FindCommunityFolders(IEnumerable<string>? userCfgFiles = null)
    {
        var found = new List<string>();
        foreach (var file in userCfgFiles ?? UserCfgCandidates())
        {
            try
            {
                if (!File.Exists(file) || InstalledPackagesPath(File.ReadAllText(file)) is not { } packages) continue;
                var community = Path.Combine(packages, "Community");
                if (Directory.Exists(community) && !found.Contains(community, StringComparer.OrdinalIgnoreCase)) found.Add(community);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Unreadable config: try the next install.
            }
        }
        return found;
    }

    public static string PackageFolder(string community) => Path.Combine(community, PackageName);

    /// <param name="source">The shipped shell; when given, the installed files are compared with it.</param>
    public static EfbInstallState ReadState(string community, string? source = null)
    {
        var folder = PackageFolder(community);
        var manifest = Path.Combine(folder, "manifest.json");
        if (!File.Exists(manifest)) return EfbInstallState.None;
        string? version = null;
        int? port = null;
        try
        {
            version = JsonNode.Parse(File.ReadAllText(manifest))?["package_version"]?.GetValue<string>();
            var js = Path.Combine(folder, "html_ui", "efb_ui", "efb_apps", AppName, AppName + ".js");
            if (File.Exists(js) && InstalledPort().Match(File.ReadAllText(js)) is { Success: true } m) port = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            // A broken package counts as installed but outdated, so the next install repairs it.
        }
        bool current = source is null || port is not { } p || SameFiles(source, folder, p);
        return new EfbInstallState(true, version, port, current);
    }

    /// <summary>Every shipped file is installed with the same content (the JS with the port filled in).</summary>
    private static bool SameFiles(string source, string installed, int port)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative is "layout.json" or "manifest.json") continue;
                var target = Path.Combine(installed, relative);
                if (!File.Exists(target)) return false;
                byte[] expected = Path.GetFileName(file) == AppName + ".js"
                    ? System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(file).Replace(PortPlaceholder, port.ToString(CultureInfo.InvariantCulture)))
                    : File.ReadAllBytes(file);
                if (!expected.AsSpan().SequenceEqual(File.ReadAllBytes(target))) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies the shell from <paramref name="source"/> (the folder holding html_ui) into Community and writes the port,
    /// manifest.json and layout.json. Built in a temporary folder first, so a failure never leaves half a package.
    /// </summary>
    public static void Install(string source, string community, string version, int port)
    {
        if (!Directory.Exists(Path.Combine(source, "html_ui"))) throw new DirectoryNotFoundException($"EFB package not found in {source}.");
        if (!Directory.Exists(community)) throw new DirectoryNotFoundException(community);

        var target = PackageFolder(community);
        var staging = Path.Combine(community, $".{PackageName}-{Guid.NewGuid():N}");
        try
        {
            CopyTree(source, staging);
            var js = Path.Combine(staging, "html_ui", "efb_ui", "efb_apps", AppName, AppName + ".js");
            File.WriteAllText(js, File.ReadAllText(js).Replace(PortPlaceholder, port.ToString(CultureInfo.InvariantCulture)));

            var layout = Layout(staging);
            File.WriteAllText(Path.Combine(staging, "layout.json"), layout.ToJsonString(Indented));
            long size = layout["content"]!.AsArray().Sum(e => e!["size"]!.GetValue<long>());
            File.WriteAllText(Path.Combine(staging, "manifest.json"), Manifest(version, size).ToJsonString(Indented));

            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    public static void Uninstall(string community)
    {
        var target = PackageFolder(community);
        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
    }

    /// <summary>layout.json: every file of the package except layout and manifest, with size and FILETIME.</summary>
    public static JsonObject Layout(string packageFolder)
    {
        var content = new JsonArray();
        foreach (var file in Directory.EnumerateFiles(packageFolder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(packageFolder, file).Replace('\\', '/');
            if (relative is "layout.json" or "manifest.json") continue;
            var info = new FileInfo(file);
            content.Add(new JsonObject
            {
                ["path"] = relative,
                ["size"] = info.Length,
                ["date"] = info.LastWriteTimeUtc.ToFileTimeUtc()
            });
        }
        return new JsonObject { ["content"] = content };
    }

    public static JsonObject Manifest(string version, long totalSize) => new()
    {
        ["dependencies"] = new JsonArray(),
        ["content_type"] = "MISC",
        ["title"] = "SkyCareer EFB",
        ["manufacturer"] = "",
        ["creator"] = "SkyCareer",
        ["package_version"] = version,
        ["minimum_game_version"] = "1.0.0",
        ["release_notes"] = new JsonObject { ["neutral"] = new JsonObject { ["LastUpdate"] = "", ["OlderHistory"] = "" } },
        ["total_package_size"] = totalSize.ToString("D20", CultureInfo.InvariantCulture)
    };

    private static void CopyTree(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative is "layout.json" or "manifest.json") continue;
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }
}
