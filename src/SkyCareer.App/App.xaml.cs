using System.Windows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using SkyCareer.App.Services;
using SkyCareer.App.Services.Efb;
using Microsoft.Extensions.Logging;
using SkyCareer.Application;
using SkyCareer.Application.Logging;
using SkyCareer.Data;
using SkyCareer.Integrations.SimBrief;
using SkyCareer.Localization;
using SkyCareer.Missions;
using SkyCareer.Missions.Generation;
using SkyCareer.Sim;

namespace SkyCareer.App;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _services;

    /// <summary>Daily log files next to the database (so SKYCAREER_DB test setups log separately).</summary>
    public static string LogDirectory => Path.Combine(Path.GetDirectoryName(SkyCareerDb.DefaultPath)!, "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // The language applies to all threads, so it is set before anything else runs.
        var settings = new AppSettings();
        L.SetLanguage(settings.Language);

        var log = new FileLogger(LogDirectory);
        AppLog.Initialize(log);
        AppLog.Info("App", $"SkyCareer {typeof(App).Assembly.GetName().Version?.ToString(3)} started – {Environment.OSVersion}, " +
                           $"DB {SkyCareerDb.DefaultPath}, SimConnect {(FlightDataSourceFactory.SimConnectAvailable ? "yes" : "no")}, language {L.Language}");
        DispatcherUnhandledException += (_, args) =>
        {
            if (WebViewDisplayRecovery.IsDisplayChangeFailure(args.Exception))
            {
                // A WebView2 bug, not ours: retried quietly instead of a message box over the sim.
                WebViewDisplayRecovery.Recover(Dispatcher, args.Exception);
                args.Handled = true;
                return;
            }
            AppLog.Error("App", "Unhandled error (UI)", args.Exception);
            MessageBox.Show(L.F("An unexpected error occurred:\n\n{0}\n\nDetails are in the error log ({1}). The app keeps running.",
                args.Exception.Message, LogDirectory), "SkyCareer", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error("App", $"Unhandled error (terminating: {args.IsTerminating})", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("App", "Unobserved error in background task", args.Exception);
            args.SetObserved();
        };

        // WebView2 paints white until the page loads; this makes it start in the app's dark background
        // (ARGB hex, read when the WebView2 environment is created, so it must be set before the window).
        Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF32333D");

        var services = new ServiceCollection();
        // Framework chatter (e.g. every SQL command of EF Core) stays out; warnings and component errors are kept.
        services.AddLogging(b => b.AddProvider(log).SetMinimumLevel(LogLevel.Information).AddFilter("Microsoft", LogLevel.Warning));
        services.AddWpfBlazorWebView();
#if DEBUG
        services.AddBlazorWebViewDeveloperTools();
#endif
        services.AddMudServices();

        services.AddSingleton(new ContentStore(Path.Combine(AppContext.BaseDirectory, "content"), ContentStore.DefaultUserRoot));
        // Pages that only read content get the current snapshot when they are created.
        services.AddTransient(sp => sp.GetRequiredService<ContentStore>().Current);
        services.AddSingleton<IMissionGenerator, StandardMissionGenerator>();
        services.AddSingleton<IMissionGenerator, SightseeingMissionGenerator>();
        services.AddSingleton<IMissionGenerator>(new SearchMissionGenerator());
        services.AddSingleton<MissionGeneratorRegistry>();
        services.AddSingleton<FlightMonitorService>();
        services.AddSingleton<GsxCoordinator>();
        services.AddSingleton<GsxReceiptWatcher>();
        services.AddSingleton<DepartureCoordinator>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<ChangelogService>();
        services.AddSingleton(settings);
        services.AddSingleton<Diagnostics>();
        services.AddSingleton<IAirportIlsLookup, SimIlsLookup>();
        services.AddSingleton<MarketFilter>();
        services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromSeconds(60) });
        services.AddSingleton<SimBriefClient>();
        services.AddSingleton<SimBriefCatalogService>();
        services.AddSingleton<EfbStatusBuilder>();
        services.AddSingleton<EfbServer>();
        services.AddSingleton<EfbInstaller>();

        var dbPath = SkyCareerDb.DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        services.AddDbContextFactory<SkyCareerDb>(o => o.UseSqlite($"Data Source={dbPath}"));
        services.AddSingleton<CareerService>();

        _services = services.BuildServiceProvider();
        using (var db = _services.GetRequiredService<IDbContextFactory<SkyCareerDb>>().CreateDbContext())
            db.Database.Migrate();
        var career = _services.GetRequiredService<CareerService>();
        _services.GetRequiredService<ContentStore>().Changed += career.NotifyContentChanged;
        // No career is preselected: the app opens on the career selection screen.
        // Created eagerly so flights are armed, started and settled whichever page is open.
        _services.GetRequiredService<DepartureCoordinator>();
        _services.GetRequiredService<GsxReceiptWatcher>();
        // The EFB app in the sim reads the flight status from this local server.
        _services.GetRequiredService<EfbServer>().Apply();
        var efb = _services.GetRequiredService<EfbInstaller>();
        _ = Task.Run(efb.UpdateIfInstalled);

        // Closing the main window ends the app even if another window (e.g. WebView dev tools) is still open.
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new MainWindow(_services);
        MainWindow.Show();

        // Connect to MSFS right away; the SimConnect source keeps retrying in the background until the sim runs.
        var monitor = _services.GetRequiredService<FlightMonitorService>();
        if (monitor.LiveAvailable) _ = monitor.ConnectLiveAsync();

        _services.GetRequiredService<UpdateService>().Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Tells a normal close apart from a crash in the log.
        AppLog.Info("App", $"SkyCareer exiting (exit code {e.ApplicationExitCode})");
        // Dispose on the thread pool: blocking the UI thread on async cleanup deadlocks as soon as any
        // continuation wants the UI context (that kept the process alive after closing the window while
        // connected to MSFS). The timeout guarantees the app exits even if the simulator doesn't respond.
        if (_services is { } services)
        {
            // A downloaded update is installed by Velopack's updater once this process has exited.
            services.GetRequiredService<UpdateService>().ApplyOnExit();
            Task.Run(() => services.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5));
        }
        base.OnExit(e);
    }
}
