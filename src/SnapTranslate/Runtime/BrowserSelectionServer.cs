using System;
using System.Drawing;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SnapTranslate.Services;

namespace SnapTranslate.Runtime;

public sealed class BrowserSelectionServer : IDisposable
{
    public const int Port = 49387;
    public const string SelectionEndpoint = "selection";

    private const int MaxRequestBytes = 80 * 1024;
    private const string ExtensionHeader = "X-SnapTranslate-Extension";
    private static readonly JsonSerializerOptions PayloadOptions = new() { AllowDuplicateProperties = false };
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _serverCts = new();
    private readonly object _gate = new();
    private long _lastDelivered;
    private bool _disposed;
    private Task? _serverTask;

    public BrowserSelectionServer()
    {
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
    }

    public event EventHandler<BrowserSelectionReceivedEventArgs>? SelectionReceived;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_serverTask is not null)
            {
                return;
            }

            _listener.Start();
            CancellationToken token = _serverCts.Token;
            // A partial upload should neither block a fresh gesture nor start
            // an unbounded number of readers on the local port.
            _serverTask = Task.Run(() => Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(token))));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        _serverCts.Cancel();
        _listener.Close();
        _serverCts.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                await HandleRequestAsync(context, cancellationToken);
            }
            catch when (cancellationToken.IsCancellationRequested || !_listener.IsListening)
            {
                break;
            }
            catch (HttpListenerException)
            {
                // Avoid spinning on repeated HTTP.sys accept failures.
                await Task.Delay(100);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(1000);
        // HttpListener body reads do not always observe cancellation on Windows.
        using CancellationTokenRegistration registration = timeout.Token.Register(() => Abort(context.Response));
        try
        {
            HttpListenerRequest request = context.Request;
            string? origin = request.Headers["Origin"];
            bool preflight = request.HttpMethod == "OPTIONS";
            if (request.RemoteEndPoint is not { Address: var address } || !IPAddress.IsLoopback(address) ||
                !IsAllowedRequest(origin, request.Headers[ExtensionHeader], preflight))
            {
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                return;
            }
            if (request.RawUrl != "/" + SelectionEndpoint || (!preflight && request.HttpMethod != "POST"))
            {
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                return;
            }
            if (origin is not null)
            {
                AddCorsHeaders(context.Response, origin);
            }
            if (preflight)
            {
                context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                return;
            }

            if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json",
                StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = (int)HttpStatusCode.UnsupportedMediaType;
                return;
            }
            if (request.ContentLength64 is < 0 or > MaxRequestBytes)
            {
                context.Response.StatusCode = (int)HttpStatusCode.RequestEntityTooLarge;
                return;
            }

            byte[] body = new byte[(int)request.ContentLength64];
            await request.InputStream.ReadExactlyAsync(body, timeout.Token);
            BrowserSelectionReceivedEventArgs? selection = ParseSelection(body);
            if (selection is null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                return;
            }

            lock (_gate)
            {
                if (_disposed || timeout.IsCancellationRequested ||
                    !selection.IsNewer(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastDelivered))
                {
                    context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                    return;
                }
                _lastDelivered = selection.CapturedAt!.Value;
                SelectionReceived?.Invoke(this, selection);
            }

            context.Response.StatusCode = (int)HttpStatusCode.OK;
            await WriteJsonAsync(context.Response, "{\"ok\":true}", timeout.Token);
        }
        catch
        {
            // The client may have cancelled an older selection mid-request.
            Abort(context.Response);
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
            }
        }
    }

    private static void Abort(HttpListenerResponse response)
    {
        try { response.Abort(); }
        catch (ObjectDisposedException) { }
        catch (HttpListenerException) { }
    }

    internal static BrowserSelectionReceivedEventArgs? ParseSelection(ReadOnlySpan<byte> body)
    {
        if (body.Length > MaxRequestBytes)
        {
            return null;
        }
        BrowserSelectionPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<BrowserSelectionPayload>(body, PayloadOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        if (payload?.CapturedAt is not > 0 || !IsCoordinate(payload.ScreenX) || !IsCoordinate(payload.ScreenY))
        {
            return null;
        }
        bool tooLong = payload.TooLong || payload.Text?.Length > SelectedTextCaptureService.MaxNativeSelectionLength;
        string text = tooLong ? string.Empty : SelectedTextCaptureService.NormalizeSelection(payload.Text);
        if (text.Length > SelectedTextCaptureService.MaxNativeSelectionLength)
        {
            // Windows CRLF normalization can expand a selection sent with LF.
            text = string.Empty;
            tooLong = true;
        }
        if (!tooLong && !TextSanitizer.IsUsefulForTranslation(text))
        {
            return null;
        }
        return new BrowserSelectionReceivedEventArgs(text, new Point(payload.ScreenX!.Value, payload.ScreenY!.Value),
            CreateSelectionBounds(payload), payload.CapturedAt, tooLong);
    }

    // These checks block requests from web pages. They do not authenticate
    // local processes or restrict users to one hard-coded unpacked extension ID.
    internal static bool IsAllowedRequest(string? origin, string? extensionId, bool preflight)
    {
        if (origin is null)
        {
            return !preflight && IsChromeId(extensionId);
        }
        return IsAllowedOrigin(origin) && (extensionId is null || origin == "chrome-extension://" + extensionId);
    }

    internal static bool IsAllowedOrigin(string? origin) => origin is not null &&
        ((origin.StartsWith("chrome-extension://", StringComparison.Ordinal) &&
            IsChromeId(origin["chrome-extension://".Length..])) ||
         (origin.Length == "moz-extension://".Length + 36 && origin.StartsWith("moz-extension://", StringComparison.Ordinal) &&
            Guid.TryParseExact(origin["moz-extension://".Length..], "D", out _)));

    private static bool IsChromeId(string? id) => id is { Length: 32 } && id.All(c => c is >= 'a' and <= 'p');

    private static void AddCorsHeaders(HttpListenerResponse response, string origin)
    {
        response.Headers["Access-Control-Allow-Origin"] = origin;
        response.Headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type, " + ExtensionHeader;
        response.Headers["Access-Control-Max-Age"] = "86400";
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json, CancellationToken cancellationToken)
    {
        response.ContentType = "application/json; charset=utf-8";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes, cancellationToken);
    }

    private static bool IsCoordinate(int? value) => value is >= -1_000_000 and <= 1_000_000;

    private static Rectangle? CreateSelectionBounds(BrowserSelectionPayload payload)
    {
        if (payload.RectLeft is not int x1 || payload.RectTop is not int y1 ||
            payload.RectRight is not int x2 || payload.RectBottom is not int y2 ||
            !IsCoordinate(x1) || !IsCoordinate(y1) || !IsCoordinate(x2) || !IsCoordinate(y2))
        {
            return null;
        }

        int left = Math.Min(x1, x2);
        int top = Math.Min(y1, y2);
        int right = Math.Max(x1, x2);
        int bottom = Math.Max(y1, y2);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        return new Rectangle(left, top, right - left, bottom - top);
    }

    private sealed record BrowserSelectionPayload(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("capturedAt")] long? CapturedAt,
        [property: JsonPropertyName("tooLong")] bool TooLong,
        [property: JsonPropertyName("screenX")] int? ScreenX,
        [property: JsonPropertyName("screenY")] int? ScreenY,
        [property: JsonPropertyName("rectLeft")] int? RectLeft,
        [property: JsonPropertyName("rectTop")] int? RectTop,
        [property: JsonPropertyName("rectRight")] int? RectRight,
        [property: JsonPropertyName("rectBottom")] int? RectBottom);
}
