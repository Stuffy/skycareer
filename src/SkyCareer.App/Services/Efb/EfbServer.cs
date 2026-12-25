using System.Net;
using System.Text;
using System.Text.Json;
using SkyCareer.Application.Logging;

namespace SkyCareer.App.Services.Efb;

/// <summary>
/// Local HTTP server for the EFB app in the sim (efb/package): serves the page from efb/web under <c>/efb/</c>,
/// the status snapshot under <c>/api/status</c>, the actions (<c>/api/event</c>, <c>/api/settle</c>) and the job's route
/// for the shell (<c>/api/route</c>, answered with <c>/api/route-result</c>).
/// Bound to 127.0.0.1 only (and localhost for browser tests), which http.sys allows without admin rights.
/// POST bodies arrive as text/plain, so the EFB's fetch needs no CORS preflight.
/// </summary>
public sealed class EfbServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly EfbStatusBuilder _status;
    private readonly DepartureCoordinator _departure;
    private readonly AppSettings _settings;
    private readonly string _webRoot = Path.Combine(AppContext.BaseDirectory, "efb", "web");
    private HttpListener? _listener;
    private Task? _loop;

    public EfbServer(EfbStatusBuilder status, DepartureCoordinator departure, AppSettings settings)
    {
        _status = status;
        _departure = departure;
        _settings = settings;
    }

    /// <summary>Port the server listens on; null while stopped.</summary>
    public int? Port { get; private set; }

    /// <summary>Why the server didn't start (e.g. port in use); null when running or switched off.</summary>
    public string? Error { get; private set; }

    public event Action? Changed;

    /// <summary>Starts (or restarts on another port) according to the settings.</summary>
    public void Apply()
    {
        int port = _settings.EfbPort;
        if (_listener is not null && Port == port) return;
        Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Prefixes.Add($"http://localhost:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            Error = ex.Message;
            AppLog.Warn("EFB", $"EFB server could not listen on port {port}: {ex.Message}");
            Changed?.Invoke();
            return;
        }
        _listener = listener;
        Port = port;
        Error = null;
        _loop = Task.Run(() => LoopAsync(listener));
        AppLog.Info("EFB", $"EFB server listening on http://127.0.0.1:{port}/efb/");
        Changed?.Invoke();
    }

    private void Stop()
    {
        var listener = _listener;
        _listener = null;
        Port = null;
        if (listener is null) return;
        try { listener.Stop(); listener.Close(); } catch (ObjectDisposedException) { }
    }

    private async Task LoopAsync(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return; // stopped
            }
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        try
        {
            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Cache-Control"] = "no-store";
            string path = request.Url?.AbsolutePath ?? "/";
            switch (request.HttpMethod, path)
            {
                case ("OPTIONS", _):
                    response.Headers["Access-Control-Allow-Methods"] = "GET, POST";
                    response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
                    response.StatusCode = 204;
                    break;
                case ("GET", "/api/ping"):
                    // The EFB shell's fallback confirmation that the page in its iframe came from this app.
                    response.StatusCode = 204;
                    break;
                case ("GET", "/api/status"):
                    await WriteJsonAsync(response, await _status.BuildAsync().ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                case ("GET", "/api/route"):
                    if (await _status.RouteAsync().ConfigureAwait(false) is { } route) await WriteJsonAsync(response, route).ConfigureAwait(false);
                    else response.StatusCode = 404;
                    break;
                case ("POST", "/api/route-result"):
                {
                    var body = await ReadBodyAsync<EfbRouteResult>(request).ConfigureAwait(false);
                    if (body is null)
                    {
                        response.StatusCode = 400;
                        break;
                    }
                    // The routes as MSFS holds them: the only way to see what became of the waypoints.
                    AppLog.Info("EFB", $"Route to {Trim(body.Target)}: {(body.Ok ? "accepted" : "failed")}, {body.Kept} of {body.Total} waypoints kept ({Trim(body.Method)}) {body.Error}".TrimEnd());
                    AppLog.Info("EFB", $"Route before: {Trim(body.Before, 4000)}");
                    AppLog.Info("EFB", $"Route after: {Trim(body.After, 4000)}");
                    _status.RouteHandedOver(body);
                    response.StatusCode = 204;
                    break;
                }
                case ("POST", "/api/event"):
                {
                    var body = await ReadBodyAsync<EventDecision>(request).ConfigureAwait(false);
                    if (body is null || _departure.Automation.PendingEvent is null)
                    {
                        response.StatusCode = 409;
                        break;
                    }
                    AppLog.Info("EFB", $"In-flight event {(body.Accept ? "accepted" : "declined")} on the EFB");
                    _departure.Automation.DecideEvent(body.Accept);
                    _departure.TickNow();
                    response.StatusCode = 204;
                    break;
                }
                case ("POST", "/api/settle"):
                {
                    var body = await ReadBodyAsync<SettleRequest>(request).ConfigureAwait(false);
                    if (body is null || body.ContractId == Guid.Empty)
                    {
                        response.StatusCode = 400;
                        break;
                    }
                    AppLog.Info("EFB", $"Settle now requested on the EFB for {body.ContractId}");
                    _departure.Automation.SettleNow(body.ContractId);
                    _departure.TickNow();
                    response.StatusCode = 204;
                    break;
                }
                case ("POST", "/api/tab"):
                {
                    var body = await ReadBodyAsync<TabRequest>(request).ConfigureAwait(false);
                    response.StatusCode = body is not null && _status.SelectTab(body.Tab) ? 204 : 400;
                    break;
                }
                case ("POST", "/api/hello"):
                {
                    // The page reports each (re)load with the reason the shell gave, so the log shows why it reloads.
                    var body = await ReadBodyAsync<HelloRequest>(request).ConfigureAwait(false);
                    AppLog.Info("EFB", $"EFB page loaded ({Trim(body?.Reason)}, {Trim(body?.Agent)})");
                    response.StatusCode = 204;
                    break;
                }
                case ("GET", "/" or "/efb"):
                    response.Redirect("/efb/");
                    break;
                case ("GET", _) when path.StartsWith("/efb/fonts/", StringComparison.Ordinal):
                    await WriteFontAsync(response, path["/efb/fonts/".Length..]).ConfigureAwait(false);
                    break;
                case ("GET", _) when path.StartsWith("/efb/", StringComparison.Ordinal):
                    await WriteFileAsync(response, path["/efb/".Length..]).ConfigureAwait(false);
                    break;
                default:
                    response.StatusCode = 404;
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("EFB", $"EFB request {request.HttpMethod} {request.Url?.AbsolutePath} failed: {ex.Message}");
            try { response.StatusCode = 500; } catch (InvalidOperationException) { }
        }
        finally
        {
            try { response.Close(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpListenerRequest request) where T : class
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        string text = await reader.ReadToEndAsync().ConfigureAwait(false);
        try { return JsonSerializer.Deserialize<T>(text, Json); }
        catch (JsonException) { return null; }
    }

    private async Task WriteFileAsync(HttpListenerResponse response, string relative)
    {
        if (relative.Length == 0) relative = "index.html";
        var full = Path.GetFullPath(Path.Combine(_webRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_webRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
        {
            response.StatusCode = 404;
            return;
        }
        response.ContentType = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            _ => "application/octet-stream"
        };
        var bytes = await File.ReadAllBytesAsync(full).ConfigureAwait(false);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    /// <summary>
    /// Coherent GT has no system font fallback, and MSFS' own Roboto lacks ·, →, °, € and –. The page therefore loads
    /// the user's Windows UI font from here (nothing is shipped; the font never leaves this PC).
    /// </summary>
    private static async Task WriteFontAsync(HttpListenerResponse response, string name)
    {
        string[] candidates = name switch
        {
            "regular.ttf" => ["segoeui.ttf", "arial.ttf"],
            "semibold.ttf" => ["seguisb.ttf", "segoeuib.ttf", "arialbd.ttf"],
            "bold.ttf" => ["segoeuib.ttf", "arialbd.ttf"],
            _ => []
        };
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        var file = candidates.Select(c => Path.Combine(fonts, c)).FirstOrDefault(File.Exists);
        if (file is null)
        {
            response.StatusCode = 404;
            return;
        }
        response.ContentType = "font/ttf";
        response.Headers["Cache-Control"] = "max-age=86400";
        var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static string Trim(string? text, int length = 120) =>
        string.IsNullOrWhiteSpace(text) ? "–" : (text.Length > length ? text[..length] : text).ReplaceLineEndings(" ");

    public async ValueTask DisposeAsync()
    {
        var loop = _loop;
        Stop();
        if (loop is not null) await Task.WhenAny(loop, Task.Delay(1000)).ConfigureAwait(false);
    }

    private sealed record EventDecision(bool Accept);

    private sealed record SettleRequest(Guid ContractId);

    private sealed record TabRequest(string? Tab);

    private sealed record HelloRequest(string? Reason, string? Agent);
}
