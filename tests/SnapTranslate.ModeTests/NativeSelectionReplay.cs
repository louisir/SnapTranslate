using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Native = SnapTranslate.Services.SelectedTextCaptureService;
using Point = System.Drawing.Point;

// Replays synthetic rectangles and provider values. Never queries Windows
// controls, the real pointer, keyboard, foreground window or clipboard.
internal static class NativeSelectionReplay
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        Rect line = new(100, 100, 160, 16);
        Point hit = new(120, 108);
        Point away = new(490, 175);
        check(Native.MatchesGesture([line], hit, away, false),
            "mouse released past line end retains drag origin");
        check(Native.MatchesGesture([line], away, hit, false),
            "reverse selection matches release point");
        check(!Native.MatchesGesture([line], new(120, 127), new(230, 127), true),
            "focused document cannot return stale text from adjacent line");
        check(!Native.MatchesGesture([line], away, away, true),
            "direct document hit is insufficient when selected rectangle is elsewhere");
        check(Native.MatchesGesture([line], new(269, 108), away, false),
            "trailing space at end of selected line is tolerated");
        check(Native.MatchesGesture([line, new Rect(-430, -41, 112, 26)], new(-332, -22), away, false),
            "multi-line rectangle on negative screen coordinates");
        check(!Native.MatchesGesture([], hit, hit, false) && Native.MatchesGesture([], hit, hit, true),
            "only a directly hit focused control can omit selection geometry");
        check(!Native.MatchesGesture([Rect.Empty, new Rect(100, 100, 0, 16)], hit, hit, true),
            "empty and zero-width geometry is not a visible selection");

        string[] selections = [
            "one two", "中文，English！", "一  二", "UTF-8\r\nline two", "a-\r\nb",
            "C#\tC++", "拾译 👩‍💻", "𠀀", new string('x', 3999) + "😀 tail",
            new string('中', 5000), new string('a', Native.MaxNativeSelectionLength)
        ];
        foreach (string selected in selections)
        {
            check(Native.ValidateSelection(selected) == selected,
                $"native selection keeps punctuation and boundaries, UTF-16 length {selected.Length}");
        }
        check(Native.ValidateSelection("  a\u200B\u0001\u00a0b\nc  ") == "a b\r\nc",
            "selection cleanup removes control noise, keeps line breaks");
        check(Native.ValidateSelection("a\ud83d") is null && Native.ValidateSelection("\udc00b") is null,
            "broken UTF-16 is rejected before translation");
        check(Native.ValidateSelection(" \r\n!!! ") is null, "no punctuation-only selection");
        bool overflowDetected = false;
        try
        {
            Native.ValidateSelection(new string('x', Native.MaxNativeSelectionLength + 1));
        }
        catch (Native.SelectionTooLongException)
        {
            overflowDetected = true;
        }
        check(overflowDetected, "too-long selection is reported instead of silently clipped");

        foreach (Encoding encoding in new[] { Encoding.Unicode, Encoding.UTF8 })
        {
            const string text = "A一段 C++\r\n再见 🌍";
            byte[] bytes = encoding.GetBytes(text);
            check(Native.DecodeScintillaText(bytes, bytes.Length, encoding.CodePage) == text,
                $"Scintilla full range survives {encoding.WebName} decoding");
        }

        check(Native.DecodeScintillaText([0xd6, 0xd0, 0xce, 0xc4], 4, 936) == "中文",
            "Scintilla GBK codepage decodes both characters");
        check(Native.DecodeScintillaText([0x61, 0xe4, 0xb8], 3, 65001) == string.Empty &&
            Native.DecodeScintillaText([0x61, 0, 0x62], 3, 1200) == string.Empty &&
            Native.DecodeScintillaText([0x61, 0xd6], 2, 936) == string.Empty,
            "partial UTF-8, UTF-16 and GBK selections cannot become replacement text");
        check(Native.DecodeScintillaText([0x61, 0, 0x62], 3, 65001) == string.Empty &&
            Native.DecodeScintillaText([0x61], 2, 65001) == string.Empty &&
            Native.DecodeScintillaText([0x61], 1, 999999) == string.Empty,
            "binary, invalid range and unknown code page cannot become selections");
        check(Native.DecodeScintillaText([0x61, 0x62, 0x63], 2, 65001) == "ab",
            "decoder only consumes the specified byte range");

        var imports = typeof(Native).GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Select(method => method.GetCustomAttribute<DllImportAttribute>()).OfType<DllImportAttribute>();
        check(imports.All(import => import.Value == "user32.dll" && import.EntryPoint is
            "WindowFromPoint" or "GetAncestor" or "GetForegroundWindow" or "GetParent" or
            "GetClassName" or "SendMessageTimeout" or "GetWindowThreadProcessId"),
            "selection service imports only bounded window queries, no keyboard, clipboard or process memory APIs");

        int reads = 0;
        string? immediate = await Native.ProbeAsync(_ => { reads++; return "ready"; }, () => true, default);
        check(reads == 1 && immediate == "ready", "settled provider returns on first read");
        reads = 0;
        string? settled = await Native.ProbeAsync(_ => ++reads == 2 ? "ready" : null, () => true, default);
        check(reads == 2 && settled == "ready", "late selection retried only until it becomes valid");
        bool sameTarget = true;
        string? stale = await Native.ProbeAsync(_ => { sameTarget = false; return "stale"; }, () => sameTarget, default);
        check(stale is null, "window changed during provider call invalidates result");

        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 4), io);
        using var stalled = new CountdownEvent(2);
        using var unblock = new ManualResetEventSlim();
        string? Delayed(CancellationToken token)
        {
            stalled.Signal();
            unblock.Wait(TimeSpan.FromSeconds(5));
            return "late";
        }
        try
        {
            var timer = Stopwatch.StartNew();
            var first = Native.ProbeAsync(Delayed, () => true, default);
            var second = Native.ProbeAsync(Delayed, () => true, default);
            check(stalled.Wait(TimeSpan.FromSeconds(2)), "two native providers can run concurrently");
            var results = await Task.WhenAll(first, second);
            check(results.All(value => value is null) && timer.ElapsedMilliseconds < 2500,
                "deadline stops waiting for two blocked providers");
            int unexpectedCalls = 0;
            string? saturated = await Native.ProbeAsync(_ => "queued", () => ++unexpectedCalls > 0, default);
            check(saturated is null && unexpectedCalls == 0,
                "a timed-out worker retains its slot until the provider actually exits");
        }
        finally
        {
            unblock.Set();
        }
        string? recovered = null;
        for (int i = 0; i < 100 && recovered is null; i++)
        {
            await Task.Delay(10);
            recovered = await Native.ProbeAsync(_ => "ready", () => true, default);
        }
        check(recovered == "ready", "released native providers restore capacity");

        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Native.ProbeAsync(_ =>
        {
            started.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(3));
            return "late";
        }, () => true, stop.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            stop.Cancel();
            bool cancelled = false;
            try
            {
                await blocked.WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            check(cancelled, "cancellation stops waiting even when provider has not returned");
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
