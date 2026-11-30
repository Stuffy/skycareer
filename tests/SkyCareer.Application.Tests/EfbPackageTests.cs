using System.Text.Json.Nodes;
using SkyCareer.Application.Efb;

namespace SkyCareer.Application.Tests;

public sealed class EfbPackageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "skycareer-efb-" + Guid.NewGuid().ToString("N"));

    public EfbPackageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string AppDir(string package) => Path.Combine(package, "html_ui", "efb_ui", "efb_apps", EfbPackage.AppName);

    /// <summary>A shell like the one efb/build.mjs produces, with the port placeholder in the JS.</summary>
    private string Source()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(Path.Combine(AppDir(source), "Assets"));
        File.WriteAllText(Path.Combine(AppDir(source), EfbPackage.AppName + ".js"), "var p=\"SKYCAREER_PORT=%%SKYCAREER_PORT%%\";");
        File.WriteAllText(Path.Combine(AppDir(source), EfbPackage.AppName + ".css"), ".a{}");
        File.WriteAllText(Path.Combine(AppDir(source), "Assets", "app-icon.svg"), "<svg/>");
        return source;
    }

    private string Community()
    {
        var community = Path.Combine(_root, "Packages", "Community");
        Directory.CreateDirectory(community);
        return community;
    }

    [Fact]
    public void The_packages_path_is_read_from_UserCfg_opt()
    {
        const string cfg = "Version 1\n{Graphics\n\tPreset Custom\n}\nInstalledPackagesPath \"D:\\MSFS 2024\\Packages\"\n";
        Assert.Equal(@"D:\MSFS 2024\Packages", EfbPackage.InstalledPackagesPath(cfg));
        Assert.Null(EfbPackage.InstalledPackagesPath("Version 1\n"));
    }

    [Fact]
    public void Community_folders_are_found_from_existing_installs_only()
    {
        var community = Community();
        var store = Path.Combine(_root, "store.opt");
        File.WriteAllText(store, $"InstalledPackagesPath \"{Path.GetDirectoryName(community)}\"\r\n");
        var steam = Path.Combine(_root, "steam.opt");
        File.WriteAllText(steam, "InstalledPackagesPath \"Z:\\does\\not\\exist\"\r\n");

        var found = EfbPackage.FindCommunityFolders([store, steam, Path.Combine(_root, "missing.opt")]);

        Assert.Equal([community], found);
    }

    [Fact]
    public void Install_writes_port_manifest_and_layout()
    {
        var community = Community();

        EfbPackage.Install(Source(), community, "0.7.0", 48000);

        var package = EfbPackage.PackageFolder(community);
        var js = File.ReadAllText(Path.Combine(AppDir(package), EfbPackage.AppName + ".js"));
        Assert.Contains("SKYCAREER_PORT=48000", js);

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(package, "manifest.json")))!;
        Assert.Equal("0.7.0", manifest["package_version"]!.GetValue<string>());
        Assert.Equal("MISC", manifest["content_type"]!.GetValue<string>());

        var layout = JsonNode.Parse(File.ReadAllText(Path.Combine(package, "layout.json")))!["content"]!.AsArray();
        var paths = layout.Select(e => e!["path"]!.GetValue<string>()).ToList();
        Assert.Equal(3, paths.Count);
        Assert.Contains($"html_ui/efb_ui/efb_apps/{EfbPackage.AppName}/{EfbPackage.AppName}.js", paths);
        Assert.Contains($"html_ui/efb_ui/efb_apps/{EfbPackage.AppName}/Assets/app-icon.svg", paths);
        Assert.DoesNotContain(paths, p => p.EndsWith("layout.json") || p.EndsWith("manifest.json"));
        long size = layout.Sum(e => e!["size"]!.GetValue<long>());
        Assert.Equal(size, long.Parse(manifest["total_package_size"]!.GetValue<string>()));
        Assert.All(layout, e => Assert.True(e!["date"]!.GetValue<long>() > 0));

        Assert.Empty(Directory.GetDirectories(community).Where(d => Path.GetFileName(d).StartsWith('.')));
    }

    [Fact]
    public void The_state_tells_installed_and_outdated_packages_apart()
    {
        var community = Community();
        Assert.False(EfbPackage.ReadState(community).Installed);

        EfbPackage.Install(Source(), community, "0.7.0", 47811);
        var state = EfbPackage.ReadState(community);

        Assert.Equal(new EfbInstallState(true, "0.7.0", 47811), state);
        Assert.False(state.Outdated("0.7.0", 47811));
        Assert.True(state.Outdated("0.7.1", 47811));
        Assert.True(state.Outdated("0.7.0", 48000));
    }

    [Fact]
    public void A_changed_shell_makes_the_package_outdated_at_the_same_version()
    {
        var community = Community();
        var source = Source();
        EfbPackage.Install(source, community, "0.7.0", 47811);

        var unchanged = EfbPackage.ReadState(community, source);
        Assert.True(unchanged.Current);
        Assert.False(unchanged.Outdated("0.7.0", 47811));

        File.WriteAllText(Path.Combine(AppDir(source), EfbPackage.AppName + ".css"), ".b{}");
        var changed = EfbPackage.ReadState(community, source);
        Assert.False(changed.Current);
        Assert.True(changed.Outdated("0.7.0", 47811));

        EfbPackage.Install(source, community, "0.7.0", 47811);
        Assert.True(EfbPackage.ReadState(community, source).Current);
    }

    [Fact]
    public void Reinstalling_replaces_the_package_and_uninstall_removes_it()
    {
        var community = Community();
        var source = Source();
        EfbPackage.Install(source, community, "0.7.0", 47811);
        File.WriteAllText(Path.Combine(EfbPackage.PackageFolder(community), "stale.txt"), "old");

        EfbPackage.Install(source, community, "0.7.1", 47811);
        Assert.False(File.Exists(Path.Combine(EfbPackage.PackageFolder(community), "stale.txt")));
        Assert.Equal("0.7.1", EfbPackage.ReadState(community).Version);

        EfbPackage.Uninstall(community);
        Assert.False(Directory.Exists(EfbPackage.PackageFolder(community)));
    }

    [Fact]
    public void The_shipped_shell_has_the_port_placeholder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SkyCareer.sln"))) dir = dir.Parent;
        var js = Path.Combine(AppDir(Path.Combine(dir!.FullName, "efb", "package")), EfbPackage.AppName + ".js");

        Assert.Contains("SKYCAREER_PORT=" + EfbPackage.PortPlaceholder, File.ReadAllText(js));
    }
}
