using SkyCareer.Application.Efb;
using SkyCareer.Application.Logging;
using SkyCareer.Localization;

namespace SkyCareer.App.Services.Efb;

/// <summary>
/// Installs the EFB app into the MSFS 2024 Community folder (see <see cref="EfbPackage"/>). The Community folder
/// comes from the settings or from UserCfg.opt; the package is versioned with the app, so an installed package is
/// renewed at startup after an app update.
/// </summary>
public sealed class EfbInstaller(AppSettings settings)
{
    private static readonly string Source = Path.Combine(AppContext.BaseDirectory, "efb", "package");

    public static string AppVersion => typeof(EfbInstaller).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The package ships with the app (missing only in broken installs).</summary>
    public bool Available => Directory.Exists(Path.Combine(Source, "html_ui"));

    /// <summary>The Community folder to install into: the chosen one, else the first MSFS 2024 install found.</summary>
    public string? CommunityFolder => settings.CommunityFolder is { } chosen ? chosen : EfbPackage.FindCommunityFolders().FirstOrDefault();

    public EfbInstallState State => CommunityFolder is { } community && Directory.Exists(community) ? EfbPackage.ReadState(community, Available ? Source : null) : EfbInstallState.None;

    public bool Outdated => State.Outdated(AppVersion, settings.EfbPort);

    public void Install()
    {
        var community = CommunityFolder ?? throw new InvalidOperationException(L.T("No MSFS 2024 Community folder found. Choose it manually."));
        EfbPackage.Install(Source, community, AppVersion, settings.EfbPort);
        AppLog.Info("EFB", $"EFB app {AppVersion} installed in {community} (port {settings.EfbPort})");
    }

    public void Uninstall()
    {
        if (CommunityFolder is not { } community) return;
        EfbPackage.Uninstall(community);
        AppLog.Info("EFB", $"EFB app removed from {community}");
    }

    /// <summary>Renews an installed package after an app update or port change; never installs on its own.</summary>
    public void UpdateIfInstalled()
    {
        try
        {
            if (Available && Outdated) Install();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // MSFS keeps package files open while it runs; the settings page offers the update again.
            AppLog.Warn("EFB", $"EFB app could not be updated: {ex.Message}");
        }
    }
}
