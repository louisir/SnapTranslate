using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using SnapTranslate.Configuration;
using SnapTranslate.Runtime;
using SnapTranslate.Services;
using SnapTranslate.UI;

if (OcrSafetyTests.TryRunWorker(args)) return;

// No windows, hooks, keyboard polling, clipboard access, screen reads or network requests.
int passed = 0;
void Check(bool result, string scenario)
{
    if (!result)
    {
        throw new Exception($"FAIL: {scenario}");
    }
    passed++;
    Console.WriteLine($"PASS: {scenario}");
}

var defaults = JsonSerializer.Deserialize<AppSettings>("""{"HoverDelayMs":750}""")!;
Check(new AppSettings().HoverDelayMs == 250, "new configurations use a 250 ms hover dwell time");
var logo = AppIcon.CreateSelectionImage();
Check(logo.IsFrozen && logo.PixelWidth == 96 && logo.PixelHeight == 96, "selection button decodes embedded icon without a window");
Check(TextSanitizer.IsUsefulForTranslation("𠮷") && !TextSanitizer.IsUsefulForTranslation("…"),
    "browser selection supports supplementary Han characters");
var options = defaults.ToOptions();
Check(defaults.HoverDelayMs == 750 && options.HoverEnabled && options.SelectionTrigger == SelectionMode.Automatic,
    "old configuration retains automatic hover and selection");
Check(!options.TranslateOnCopy && options.RegionHotkey == "Ctrl+Alt+S", "no automatic clipboard reads on upgrade");
var changed = defaults.Copy();
changed.HoverEnabled = false;
changed.SelectionTrigger = "DoubleCtrl";
changed.TranslateOnCopy = true;
var roundTrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(changed))!.ToOptions();
Check(!roundTrip.HoverEnabled && roundTrip.SelectionTrigger == SelectionMode.DoubleCtrl && roundTrip.TranslateOnCopy,
    "independent capture settings survive round-trip");
Check(defaults.HoverEnabled && !defaults.TranslateOnCopy, "editing a copy leaves live preferences unchanged");
Check(AppOptions.ParseSelectionMode("unknown") == SelectionMode.Disabled, "invalid mode cannot trigger translation");
Check(RegionShortcut.TryParse(" ctrl + Alt + s ", out var shortcut) && shortcut?.ToString() == "Ctrl+Alt+S",
    "shortcut normalizes case and spaces");
Check(RegionShortcut.TryParse("Ctrl+Shift+t", out shortcut) && shortcut!.UseShift && shortcut.Key == 'T',
    "alternate modifier supported");
Check(RegionShortcut.TryParse("", out shortcut) && shortcut is null, "empty shortcut disables registration");
Check(new[] { "Ctrl+C", "Ctrl+Alt+3", "Alt+Ctrl+X", "Ctrl+Alt+SS", "Ctrl++" }
    .All(s => !RegionShortcut.TryParse(s, out _)), "invalid shortcuts rejected");

Point anchor = new(-100, 600);
ScreenText words = new("selected text", anchor, null, "test");
SelectionSession Select(SelectionMode mode) => new(mode, anchor, 1000, (IntPtr)22);
var automatic = Select(SelectionMode.Automatic);
Check(!automatic.TryStartNativeRead(1059) && automatic.TryStartNativeRead(1060) && !automatic.TryStartNativeRead(1400),
    "one native read after DOM grace period");
var browserSession = new SelectionSession(SelectionMode.Automatic, anchor, 1000, 22, new Point(-280, 610), true);
Check(browserSession.DragStart == new Point(-280, 610) && browserSession.DomWaitRemaining(1060) == 55 &&
      browserSession.DomWaitRemaining(1125) == 0 && automatic.DomWaitRemaining(1060) == 0,
    "only browser selections reserve time for a late DOM event");
var delayedEvent = new BrowserSelectionReceivedEventArgs("late", anchor, null, 1050);
Check(delayedEvent.IsCurrent(1100, 1000) && !delayedEvent.IsCurrent(1100, 1070) && !delayedEvent.IsCurrent(2500, 1000),
    "ignore delayed browser messages after a new click or stale tab");
Check(HoverCaptureController.IsSameSelection("一行\r\nnext line", "一行 next line") &&
    !HoverCaptureController.IsSameSelection("item1", "item2"), "compare equivalent text from the DOM, UIA and clipboard");
Check(!HoverTiming.HasMoved(new(102, 99), new(100, 100)) && HoverTiming.HasMoved(new(103, 100), new(100, 100)),
    "two pixels of jitter do not restart the dwell interval, larger movements do");
Check(HoverTiming.KeepResult(CaptureKind.Hover, 1080, 1000, 1000) &&
    !HoverTiming.KeepResult(CaptureKind.Hover, 1130, 1000, 1000) &&
    HoverTiming.KeepResult(CaptureKind.Selection, 1130, 3000, 1000),
    "reach the hover card across the gap, allow the next word by 130 ms, protect explicit selections");
automatic.Content = words;
Check(automatic.Ready && !automatic.NeedsIcon, "automatic mode is ready when text arrives");
var dom = Select(SelectionMode.Icon);
dom.Content = words;
Check(!dom.TryStartNativeRead(1600) && dom.NeedsIcon && !dom.Ready, "DOM text supersedes native read and waits for click");
dom.ClickIcon();
Check(dom.Ready, "icon confirms selected text");
Check(dom.IsValid(8999, 22) && !dom.IsValid(9000, 22) && !dom.IsValid(1300, 23),
    "expired and background selections are rejected");
var disabled = Select(SelectionMode.Disabled);
disabled.Content = words;
disabled.ClickIcon();
Check(!disabled.Ready && !disabled.NeedsIcon && !disabled.TryStartNativeRead(1500), "disabled mode ignores selections");

var ctrl = Select(SelectionMode.DoubleCtrl);
ctrl.ObserveCtrl(1050, true, false, 1050);
ctrl.ObserveCtrl(1090, false, false, 1090);
ctrl.ObserveCtrl(1180, true, false, 1180);
ctrl.ObserveCtrl(1220, false, false, 1220);
Check(!ctrl.Ready, "early double Ctrl cannot translate before local read");
ctrl.Content = words;
Check(ctrl.Ready, "double Ctrl before completion of the native read is preserved");
var gesture = new DoubleCtrlGesture();
bool Key(uint time, bool down, bool shift = false) => gesture.Update(time, down, shift, time);
Check(!Key(1, true) && !Key(41, false) && !Key(500, true) && !Key(550, false), "two slow Ctrl taps ignored");
Check(!Key(600, true, true) && !Key(635, false) && !Key(681, true) && !Key(710, false), "modifier chord ignored");
Check(!Key(760, true) && !Key(800, true) && !Key(820, false), "activity during a Ctrl chord rejects confirmation");
Check(!Key(1000, true) && !Key(1380, false), "held Ctrl is not a tap");

var lifetime = new CaptureLifetime();
using var hover = lifetime.Begin(CaptureKind.Hover);
using var selection = lifetime.Begin(CaptureKind.Selection);
Check(hover.IsCancellationRequested && !lifetime.Complete(hover) && lifetime.Active == CaptureKind.Selection,
    "delayed hover result cannot clear a newer selection");
using var region = lifetime.Begin(CaptureKind.Region);
Check(selection.IsCancellationRequested && !lifetime.Complete(selection) && lifetime.Active == CaptureKind.Region,
    "region request preempts selection");
int generation = lifetime.Generation;
lifetime.Cancel();
Check(lifetime.Active == null && lifetime.Generation != generation && region.IsCancellationRequested && !lifetime.Complete(region),
    "dismissal invalidates pending OCR and clipboard retries");
using var copy = lifetime.Begin(CaptureKind.Clipboard);
Check(lifetime.Complete(copy) && !lifetime.Complete(copy), "only one completion per request");
Check(ClipboardText.ShouldRead(23, 23, 22) && !ClipboardText.ShouldRead(22, 23, 21) &&
    !ClipboardText.ShouldRead(23, 23, 23) && !ClipboardText.ShouldRead(0, 0, 22),
    "automatic clipboard mode rejects stale, own and unknown notifications");
Check(ClipboardText.ShouldRead(null, 23, 23), "manual clipboard command remains independent");
Check(BrowserSelectionServer.IsAllowedOrigin("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") &&
    !BrowserSelectionServer.IsAllowedOrigin("https://example.org") && !BrowserSelectionServer.IsAllowedOrigin("null"),
    "local browser bridge rejects ordinary web origins");
Check(SelectionCaptureDiagnostics.Text("private") == "<length=7>", "diagnostics contain lengths only");

var desktop = new Rectangle(-1920, -200, 3840, 1280);
Check(RegionPicker.GetSelection(new(60, 100), new(-250, -50), desktop) == new Rectangle(-250, -50, 310, 150),
    "reverse, cross-monitor drag with negative coordinates");
Check(RegionPicker.GetSelection(new(-2000, -222), new(-1800, -100), desktop) == new Rectangle(-1920, -200, 120, 100),
    "selection clipped to virtual desktop");
Check(RegionPicker.GetSelection(new(0, 10), new(5, 80), desktop) == null &&
    RegionPicker.GetSelection(new(0, 0), new(6, 6), desktop) != null, "accidental short drags ignored");
var work = new Rectangle(-1920, -100, 1920, 1080);
var card = new Size(570, 420);
Check(BubbleWindow.ClampDrag(new(-1900, -90), new(90, 24), work, card) == new Point(-1920, -100) &&
    BubbleWindow.ClampDrag(new(-10, 970), new(90, 24), work, card) == new Point(-570, 560),
    "dragged cards stay on the target monitor with negative coordinates");
Check(new[] { new Point(-1919, -99), new Point(-2, 979), new Point(-800, 400) }
    .All(p => work.Contains(new Rectangle(BubbleWindow.GetPosition(p, null, work, card, 21), card))),
    "scaled bubble stays within the monitor at either edge");
var result = new OcrResult([
    new("world", new Rectangle(90, -10, 40, 24), 92),
    new("Hello", new Rectangle(-20, -8, 40, 22), 96),
    new("下 一 行", new Rectangle(-50, 35, 112, 28), 94),
    new("noise", new Rectangle(-50, 85, 60, 22), 8)
]);
Check(result.GetRegionText() == "Hello world" + Environment.NewLine + "下一行",
    "region extraction orders fragments and preserves lines");

var ocr = new StubPointEngine(new("fallback"));
var protectedChain = new FallbackPointTextCaptureEngine(new StubPointEngine(new(null, SuppressFallback: true)), ocr);
Check(!(await protectedChain.CaptureAsync(anchor, default)).HasText && ocr.Calls == 0,
    "protected UI Automation control suppresses even fallback screenshots");
var ordinaryChain = new FallbackPointTextCaptureEngine(new StubPointEngine(new(null)), ocr);
Check((await ordinaryChain.CaptureAsync(anchor, default)).Text == "fallback" && ocr.Calls == 1,
    "ordinary empty accessibility result falls back to OCR");

var provider = new StubTranslator();
var cached = new CachedTranslationService(provider);
await cached.TranslateAsync("same", default);
await cached.TranslateAsync("same", default);
Check(provider.Calls == 1, "repeated successful translation uses cache");
await cached.TranslateAsync("fail", default);
await cached.TranslateAsync("fail", default);
Check(provider.Calls == 3, "failure does not poison retry");
try
{
    await cached.TranslateAsync("same", new CancellationToken(true));
    throw new Exception("cached request did not cancel");
}
catch (OperationCanceledException)
{
    Check(provider.Calls == 3, "cancellation honored even on cache hit");
}
// Use an in-memory HTTP transport with no network fallback, including for errors.
var serviceOptions = new AppSettings
{
    MicrosoftTranslatorKey = "offline-test",
    MicrosoftTranslatorEndpoint = "https://provider.invalid",
    LibreTranslateUrl = "https://provider.invalid"
}.ToOptions();
string source = "First line\r\nSecond line";
string expected = "第一行\r\n第二行";
using var microsoft = new HttpClient(new FakeTransport(payload =>
{
    Check(payload[0].GetProperty("Text").GetString() == source, "Azure receives intact multi-line input");
    return """[{"translations":[{"text":"第一行\r\n第二行","to":"zh-Hans"}]}]""";
}));
var azureService = new CachedTranslationService(new MicrosoftTranslatorService(serviceOptions, microsoft));
Check((await azureService.TranslateAsync(source, default)).TranslatedText == expected, "Azure multi-line result decoded");
using var libre = new HttpClient(new FakeTransport(payload =>
{
    Check(payload.GetProperty("q").GetString() == source, "LibreTranslate receives intact multi-line input");
    return """{"translatedText":"第一行\r\n第二行"}""";
}));
var libreService = new CachedTranslationService(new LibreTranslateService(serviceOptions, libre));
Check((await libreService.TranslateAsync(source, default)).TranslatedText == expected, "LibreTranslate multi-line result decoded");
foreach (string outcome in new[] { "offline", "empty", "malformed", "timeout" })
{
    using var failure = new HttpClient(new FakeTransport(_ => outcome switch
    {
        "offline" => throw new HttpRequestException(),
        "timeout" => throw new TaskCanceledException(),
        "empty" => "[]",
        _ => "not JSON"
    }));
    var service = new CachedTranslationService(new MicrosoftTranslatorService(serviceOptions, failure));
    var response = await service.TranslateAsync(source, default);
    Check(response.TranslatedText == source && !string.IsNullOrWhiteSpace(response.StatusMessage),
        $"translation error preserves source for copying ({outcome})");
}
await NativeSelectionReplay.RunAsync(Check);
BrowserBridgeTests.Run(Check);
await DeliveryTests.RunAsync(Check);
await OcrSafetyTests.RunAsync(Check);
await ClipboardTests.RunAsync(Check);
Console.WriteLine($"Passed {passed} offline checks.");

sealed class FakeTransport(Func<JsonElement, string> respond) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respond(json.RootElement), Encoding.UTF8, "application/json")
        };
    }
}

sealed class StubPointEngine(PointTextCaptureResult result) : IPointTextCaptureEngine
{
    public int Calls { get; private set; }
    public Task<PointTextCaptureResult> CaptureAsync(Point point, CancellationToken token)
    {
        Calls++;
        return Task.FromResult(result);
    }
}

sealed class StubTranslator : ITranslationService
{
    public int Calls { get; private set; }
    public Task<TranslationResult> TranslateAsync(string text, CancellationToken token)
    {
        Calls++;
        return Task.FromResult(text == "fail" ? new TranslationResult(text, "failed") : new TranslationResult("译文"));
    }
}
