using SkyCareer.Application;
using SkyCareer.Application.Logging;
using SkyCareer.Data;
using SkyCareer.Localization;
using SkyCareer.Sim;
using SkyCareer.Sim.Replay;
using SkyCareer.Sim.Tracking;

namespace SkyCareer.App.Services;

/// <summary>
/// App-wide owner of the data source and the current flight session. UI components subscribe to
/// <see cref="Changed"/> and re-render; they never talk to SimConnect directly.
/// </summary>
public sealed class FlightMonitorService : IFlightSessionHost, ISearchSceneHost, IAsyncDisposable
{
    private readonly Lock _sessionLock = new();
    private IFlightDataSource? _source;
    private FlightJournal? _journal;
    private ConnectionState _lastLoggedState = ConnectionState.Disconnected;
    /// <summary>False for a session settled from its journal alone: live telemetry belongs to another aircraft.</summary>
    private bool _live = true;

    /// <summary>Saved tracks and the running journals of career flights (next to the database).</summary>
    public static string TracksDirectory => Path.Combine(Path.GetDirectoryName(SkyCareerDb.DefaultPath)!, "tracks");

    public ConnectionState Connection => _source?.State ?? ConnectionState.Disconnected;
    public bool Connected => Connection == ConnectionState.Connected;
    /// <summary>When the current connection to the sim was made (null before the first one).</summary>
    public DateTime? ConnectedSinceUtc { get; private set; }
    public bool HasSession
    {
        get { lock (_sessionLock) return Session is not null; }
    }
    public IReadOnlyList<string> DepartureIssues { get; set; } = [];
    public string SourceName { get; private set; } = "none";
    public Telemetry? Latest { get; private set; }
    public FlightSession? Session { get; private set; }
    public List<string> EventLog { get; } = [];

    public event Action? Changed;

    public bool LiveAvailable => FlightDataSourceFactory.SimConnectAvailable;

    /// <summary>Payload/fuel write access; null unless connected to the live sim.</summary>
    public IAircraftLoader? Loader => Connection == ConnectionState.Connected ? _source as IAircraftLoader : null;
    public IAircraftInspector? Inspector => Connection == ConnectionState.Connected ? _source as IAircraftInspector : null;
    public IAirportFacilityReader? Facilities => Connection == ConnectionState.Connected ? _source as IAirportFacilityReader : null;

    public ISimObjectSpawner? Spawner => Connection == ConnectionState.Connected ? _source as ISimObjectSpawner : null;

    public Task ConnectLiveAsync() =>
        StartAsync(FlightDataSourceFactory.CreateLive()
            ?? throw new InvalidOperationException("This build has no SimConnect support. Install the MSFS 2024 SDK and rebuild."), "MSFS 2024");

    public Task StartReplayAsync(string path, double speed) => StartAsync(ReplaySource.FromFile(path, speed), Path.GetFileName(path));

    /// <summary>Contract the current session belongs to; null for free/test tracking.</summary>
    public Guid? ContractId { get; private set; }

    /// <summary>Begins tracking a new flight (armed automatically by the departure coordinator, or a test flight).</summary>
    /// <summary>Waypoints of the current round trip and the indices passed so far; empty without one.</summary>
    public (IReadOnlyList<Domain.World.TourWaypoint> Waypoints, IReadOnlyCollection<int> Passed) TourProgress
    {
        get
        {
            lock (_sessionLock)
                return Session is { } s ? (s.Waypoints, s.PassedWaypoints.ToList()) : ([], []);
        }
    }

    public void SetWaypoints(IReadOnlyList<Domain.World.TourWaypoint> waypoints)
    {
        lock (_sessionLock) Session?.SetWaypoints(waypoints);
    }

    public void SetSearch(Domain.World.SearchArea search)
    {
        lock (_sessionLock) Session?.SetSearch(search);
    }

    public Domain.World.SearchProgress? Search
    {
        get { lock (_sessionLock) return Session?.Search?.Progress; }
    }

    /// <summary>The current search for the display: area, progress and how far a pick-up has come (0–1); null without one.</summary>
    public (Domain.World.SearchArea Area, Domain.World.SearchProgress Progress, double RescueShare)? SearchStatus
    {
        get { lock (_sessionLock) return Session?.Search is { } s ? (s.Area, s.Progress, s.RescueShare) : null; }
    }

    /// <summary>The searched part of the circle for drawing (see <see cref="SearchTracker.SearchedMap"/>); null without a search.</summary>
    public string? SearchedMap
    {
        get { lock (_sessionLock) return Session?.Search?.SearchedMap(); }
    }

    public bool MoveSearchTarget(Domain.GeoPosition position)
    {
        lock (_sessionLock) return Session?.Search?.MoveTarget(position) ?? false;
    }

    public void BeginFlight(Guid? contractId = null)
    {
        var session = new FlightSession();
        AttachLog(session);
        lock (_sessionLock)
        {
            CloseJournal(delete: true);
            Session = session;
            ContractId = contractId;
            _live = true;
            DepartureIssues = [];
            if (contractId is { } id)
            {
                // A stale journal of an earlier attempt at this job must not be continued.
                OpenJournal(id, fresh: true);
            }
        }
        Log(contractId is null ? "Flight tracking started" : "Flight tracking started for contract");
        Changed?.Invoke();
    }

    /// <summary>
    /// Continues tracking a job that is already flying (after an app restart): replays its journal into a new session
    /// and keeps recording. Without a journal the session is picked up from the current state (times estimated from
    /// <paramref name="startedAt"/>). Returns false when there is neither a journal nor live telemetry.
    /// </summary>
    public bool ResumeFlight(Guid contractId, DateTimeOffset startedAt, double? fuelAtBlockOffKg = null, bool live = true,
        Domain.World.SearchArea? search = null, Domain.World.SearchProgress? searchSoFar = null)
    {
        var history = FlightJournal.Read(TracksDirectory, contractId);
        var current = Latest;
        if (history.Count == 0 && (current is null || !live)) return false;

        var session = new FlightSession();
        // The recording tells the search's progress itself; the stored one only stands in when it is missing.
        if (search is not null) session.SetSearch(search, history.Count == 0 ? searchSoFar : null);
        foreach (var t in history) session.Process(t);
        if (history.Count == 0) session.Resume(current!, startedAt, fuelAtBlockOffKg);
        else session.ContinueAfterRestart(startedAt);
        AttachLog(session);
        lock (_sessionLock)
        {
            CloseJournal(delete: false);
            Session = session;
            ContractId = contractId;
            _live = live;
            // Opened even when not live, so ending the session removes the journal.
            OpenJournal(contractId, fresh: false);
        }
        Log(!live ? $"Flight settled from its journal ({history.Count} samples, phase {session.Phases.Phase}), live data ignored"
            : history.Count > 0
            ? $"Flight tracking resumed from journal ({history.Count} samples, phase {session.Phases.Phase})"
            : $"Flight tracking resumed without journal (phase {session.Phases.Phase}, times estimated)");
        Changed?.Invoke();
        return true;
    }

    public void EndFlight()
    {
        lock (_sessionLock)
        {
            CloseJournal(delete: true);
            Session = null;
            ContractId = null;
            _live = true;
        }
        Changed?.Invoke();
    }

    public JournalEnd? ReadJournalEnd(Guid contractId, Domain.World.SearchArea? search = null)
    {
        var history = FlightJournal.Read(TracksDirectory, contractId);
        if (history.Count == 0) return null;
        var session = new FlightSession();
        if (search is not null) session.SetSearch(search);
        foreach (var t in history) session.Process(t);
        return new JournalEnd(history[^1], session.Phases.Phase);
    }

    private void AttachLog(FlightSession session)
    {
        session.Phases.PhaseChanged += (_, c) => Log($"Phase {c.From} → {c.To}");
        session.Phases.TouchedDown += (_, t) => Log($"Touchdown {t.VerticalSpeedFpm:N0} fpm, {t.GForce:N2} G");
        session.Integrity.ViolationDetected += (_, v) => Log($"⚠ {v.Kind}: {v.Detail}");
    }

    /// <summary>Starts (or continues) recording; tracking goes on without a journal if the file can't be written.</summary>
    private void OpenJournal(Guid contractId, bool fresh)
    {
        try
        {
            Directory.CreateDirectory(TracksDirectory);
            if (fresh) File.Delete(FlightJournal.PathFor(TracksDirectory, contractId));
            _journal = new FlightJournal(TracksDirectory, contractId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("Flight", "Could not create the flight journal – after a restart the flight will be resumed with estimated values", ex);
            _journal = null;
        }
    }

    private void CloseJournal(bool delete)
    {
        if (delete) _journal?.Delete();
        else _journal?.Dispose();
        _journal = null;
    }

    /// <summary>Thread-safe summary: telemetry is processed on the SimConnect thread while the UI reads.</summary>
    public FlightSummary? Summarize()
    {
        lock (_sessionLock) return Session?.Summarize();
    }

    /// <summary>The sim's wear components, or null without a connection or when the read fails (never fails a flight).</summary>
    public async Task<SkyCareer.Domain.Aircraft.AircraftWear?> ReadWearAsync()
    {
        if (Inspector is not { } inspector) return null;
        try
        {
            var wear = await WearReader.ReadAsync(inspector).ConfigureAwait(false);
            return wear.IsEmpty ? null : wear;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            AppLog.Warn("Wear", $"Could not read MSFS wear: {ex.Message}", ex);
            return null;
        }
    }

    public FlightPhase? Phase
    {
        get { lock (_sessionLock) return Session?.Phases.Phase; }
    }

    /// <summary>True while a debug override holds the phase against the telemetry.</summary>
    public bool PhaseFrozen
    {
        get { lock (_sessionLock) return Session?.Phases.Frozen ?? false; }
    }

    /// <summary>Debug mode: sets the current flight's phase by hand; the flight automation reacts as to a detected change.</summary>
    public void ForcePhase(FlightPhase phase, bool freeze)
    {
        FlightPhase? from;
        lock (_sessionLock)
        {
            if (Session is null) throw new InvalidOperationException(L.T("No flight is in progress."));
            from = Session.Phases.Phase;
            Session.ForcePhase(phase, Latest ?? new Telemetry { Timestamp = DateTimeOffset.Now }, freeze);
        }
        Log(from == phase
            ? (freeze ? L.F("Debug: phase {0} frozen", phase) : L.F("Debug: phase {0} released", phase))
            : L.F("Debug: phase set manually {0} → {1}", from, phase) + (freeze ? " " + L.T("(frozen)") : ""));
        Changed?.Invoke();
    }

    /// <summary>Writes the recorded samples as JSON Lines (replayable) and returns the file path.</summary>
    public async Task<string?> SaveTrackAsync(string name)
    {
        Telemetry[] samples;
        lock (_sessionLock) samples = Session?.Samples.ToArray() ?? [];
        if (samples.Length == 0) return null;

        Directory.CreateDirectory(TracksDirectory);
        var path = Path.Combine(TracksDirectory, $"{name}.jsonl");
        await using var writer = new StreamWriter(path);
        foreach (var t in samples) await FlightLogFile.AppendAsync(writer, t);
        return path;
    }

    private async Task StartAsync(IFlightDataSource source, string name)
    {
        await StopAsync();
        _source = source;
        SourceName = name;
        _source.StateChanged += (_, s) =>
        {
            // While MSFS isn't running the source retries every few seconds; only real connects/disconnects are worth a line.
            if (s == ConnectionState.Connected && _lastLoggedState != ConnectionState.Connected) ConnectedSinceUtc = DateTime.UtcNow;
            if (s == ConnectionState.Connected || _lastLoggedState == ConnectionState.Connected) Log($"Connection: {s}");
            _lastLoggedState = s;
            Changed?.Invoke();
        };
        _source.TelemetryReceived += OnTelemetry;
        await _source.StartAsync();
        Changed?.Invoke();
    }

    private void OnTelemetry(object? sender, Telemetry t)
    {
        Latest = t;
        lock (_sessionLock)
        {
            if (_live) Record(t);
        }
        Changed?.Invoke();
    }

    private void Record(Telemetry t)
    {
        Session?.Process(t);
        try
        {
            _journal?.Append(t);
        }
        catch (IOException ex)
        {
            // Losing the journal only matters after a crash; keep tracking.
            AppLog.Warn("Flight", "Could not write the flight journal", ex);
            CloseJournal(delete: false);
        }
    }

    public async Task StopAsync()
    {
        if (_source is null) return;
        _source.TelemetryReceived -= OnTelemetry;
        await _source.DisposeAsync().ConfigureAwait(false);
        _source = null;
        Changed?.Invoke();
    }

    public void Log(string message)
    {
        lock (EventLog) EventLog.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        AppLog.Info("Flight", message);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        // Keep the journal on exit: the next start resumes the flight from it.
        lock (_sessionLock) CloseJournal(delete: false);
    }
}
