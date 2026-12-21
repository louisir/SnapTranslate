using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SnapTranslate.Services;

internal static class GuardTests
{
    // Test the real budget code with a synthetic blocking delegate, never a
    // desktop provider. Reflection keeps the fixture project buildable against
    // older binaries which did not expose the helpers.
    internal static async Task CheckAsync()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        Type type = typeof(UiAutomationPointTextCaptureEngine);
        var probe = type.GetMethod("ProbeAsync", flags)!.CreateDelegate<
            Func<Func<CancellationToken, PointTextCaptureResult>, CancellationToken, Task<PointTextCaptureResult>>>();
        var read = type.GetMethod("ReadWord", flags)!.CreateDelegate<Func<string, Rectangle, Point, string?>>();
        var han = type.GetMethod("HanWordAt", flags)!.CreateDelegate<Func<string, int, string, string>>();
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
            Console.WriteLine($"PASS: {message}");
        }

        Rectangle box = new(10, 10, 180, 22);
        Check(read("Open Settings", box, new Point(128, 18)) == "Settings", "label splits at the point");
        Check(read("Open Settings", box, new Point(40, 50)) == null, "distant row rejected");
        Check(read("Document", new(0, 0, 1600, 18), new(30, 10)) == null, "oversized control rejected");
        Check(read("first\nsecond", box, new(120, 14)) == null, "unmapped multiline value rejected");
        Check(han("Open 浏览器，关闭", 6, "览") == "浏览器", "single UIA glyph expands only within its Han run");
        Check(han("Open 浏览器，关闭", 7, "览") == "览", "inconsistent UIA offsets preserve the original glyph");
        Check((await probe(_ => throw new InvalidOperationException(), default)).SuppressFallback,
            "unreadable provider blocks screenshots");

        OcrTextLine left = new("left", new(10, 10, 35, 18), 98);
        OcrTextLine weak = new("uncertain", new(45, 10, 80, 18), 5);
        OcrTextLine row = new("left uncertain", new(10, 10, 115, 18), 90, [left, weak]);
        Check(new OcrResult([row]).FindNearestText(new(45, 19)) is null,
            "low confidence cannot snap to an adjacent strong box");
        Check(new OcrResult([row with { Tokens = [left, weak with { Text = "!", Confidence = 95 }] }])
                .FindNearestText(new(45, 19)) is null,
            "punctuation cannot snap to an adjacent strong box");
        Check(new OcrResult([row, row with { Tokens = null }]).FindNearestText(new(46, 19)) is null,
            "overlapping estimated row cannot override a rejected real box");
        Check(new OcrResult([row]).FindNearestText(new(44, 19))?.Text == "left",
            "direct high confidence hit at shared boundary remains valid");
        Check(new OcrResult([left with { Confidence = double.NaN }]).FindNearestText(new(30, 19)) is null,
            "non-finite confidence rejected");
        Check(new OcrResult([left with { Text = "one\ntwo" }]).FindNearestText(new(30, 19)) is null,
            "multiline OCR without row geometry is ambiguous");

        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(4, workers), io);
        using var release = new ManualResetEventSlim();
        using var started = new CountdownEvent(2);
        PointTextCaptureResult Delayed(CancellationToken token)
        {
            started.Signal();
            release.Wait(TimeSpan.FromSeconds(5));
            return new("late");
        }
        try
        {
            Stopwatch timer = Stopwatch.StartNew();
            var first = probe(Delayed, default);
            var second = probe(Delayed, default);
            Check(started.Wait(TimeSpan.FromSeconds(1)), "two workers started");
            var results = await Task.WhenAll(first, second);
            Check(results.All(r => r.SuppressFallback && !r.HasText) && timer.ElapsedMilliseconds < 1500,
                $"deadline suppresses late reads in {timer.ElapsedMilliseconds}ms");
            Check((await probe(_ => new("queued"), default)).SuppressFallback, "blocked provider cannot build up workers");
        }
        finally
        {
            release.Set();
        }

        for (int i = 0; i < 100 && !(await probe(_ => new("ready"), default)).HasText; i++)
        {
            await Task.Delay(10);
        }
        Check((await probe(_ => new("ready"), default)).Text == "ready", "worker capacity is restored");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await probe(_ => new("unexpected"), canceled.Token);
            throw new Exception("pre-canceled read completed");
        }
        catch (OperationCanceledException)
        {
            Check(true, "canceled hover does not enter the provider");
        }

        // Run in its own process because native import resolution is per assembly.
        NativeLibrary.SetDllImportResolver(type.Assembly, (name, _, _) =>
            name == "icu.dll" ? throw new DllNotFoundException(name) : IntPtr.Zero);
        const string sentence = "没有分词组件时保留短句";
        OcrResult result = new([new(sentence, new(0, 0, 220, 22), 100)]);
        Check(result.FindNearestText(new(50, 10))?.Text == sentence, "missing ICU keeps the original run");
    }
}
