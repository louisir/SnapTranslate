using System.Diagnostics;
using System.Drawing.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using SnapTranslate.Configuration;
using SnapTranslate.Services;

// Only generated rasters and the supplied local models are used. No real screen,
// application settings, clipboard, mouse, Python runner or translation service.
if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: SnapTranslate.OcrBench <tessdata-dir> <report.json> [rounds=3]");
    return 2;
}
int rounds = args.Length > 2 ? int.Parse(args[2]) : 3;
if (rounds is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(rounds));
string directory = Path.GetFullPath(args[0]);
string output = Path.GetFullPath(args[1]);
string[] models = ["eng", "chi_sim"];
string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
var hashes = models.ToDictionary(name => name, name => Hash(Path.Combine(directory, $"{name}.traineddata")));
Environment.SetEnvironmentVariable("SNAPTRANSLATE_OCR_LANG", "eng+chi_sim");
Environment.SetEnvironmentVariable("SNAPTRANSLATE_TESSDATA_DIR", directory);
var options = new AppSettings().ToOptions();
var origin = new Point(-1150, -450);
var samples = new List<Sample>();
foreach (bool dark in new[] { false, true })
{
    foreach (int size in new[] { 12, 14, 16, 20 })
    {
        samples.Add(new("The quick brown fox", "quick", "Segoe UI", size, dark));
        samples.Add(new("Build and release", "release", "Arial", size, dark));
        samples.Add(new("Find local variable", "local", "Consolas", size, dark));
        samples.Add(new("打开 Network 设置", "Network", "Microsoft YaHei UI", size, dark));
        samples.Add(new("屏幕 Screen 翻译", "Screen", "Microsoft YaHei UI", size, dark));
        samples.Add(new("文件 保存 退出", "保存", "Microsoft YaHei UI", size, dark));
        samples.Add(new("文档 Preview 翻译", "翻译", "Microsoft YaHei UI", size, dark));
    }
}
var cold = new List<Reading>();
var warm = new List<Reading>();
var firstAfterPreload = new List<Reading>();
var firstSample = samples.First(sample => sample.Size == 14 && !sample.Dark);
// "Cold" measures first OCR on a new engine in this process (not OS cold boot).
for (int i = 0; i < 5; i++)
{
    IOcrEngine engine = new TesseractLibraryOcrEngine(options);
    using var cleanup = engine as IDisposable;
    cold.Add(await Measure(engine, firstSample, i + 1));
}
IOcrEngine reused = new TesseractLibraryOcrEngine(options);
using var dispose = reused as IDisposable;
_ = await Measure(reused, firstSample, 0);
for (int round = 1; round <= rounds; round++)
{
    foreach (var sample in samples)
    {
        warm.Add(await Measure(reused, sample, round));
    }
}
if (dispose is not null)
{
    // Keep concurrency checks outside the measured rounds. Each call owns
    // its own bitmap, just as two overlapping hover requests would.
    var parallel = Enumerable.Range(0, 6).Select(i => Measure(reused, firstSample, i)).ToArray();
    using var cts = new CancellationTokenSource();
    var queued = Measure(reused, firstSample, 0, cts.Token);
    cts.Cancel();
    if ((await queued).Actual is not null || (await Task.WhenAll(parallel)).Any(item => !item.Hit))
        throw new InvalidOperationException("Concurrent or cancelled recognition returned unexpected text.");

    var running = Measure(reused, firstSample, 0);
    dispose.Dispose();
    await running;
    if ((await Measure(reused, firstSample, 0)).Actual is not null)
        throw new InvalidOperationException("A disposed engine accepted a new request.");
    Console.WriteLine("Parallel, queue cancellation and disposal checks passed.");
}

// Reflection keeps the same executable usable with snapshots predating preload.
var preload = typeof(TesseractLibraryOcrEngine).GetMethod("WarmUpAsync", [typeof(CancellationToken)]);
if (preload is not null)
{
    Task Prime(IOcrEngine engine, CancellationToken token = default) =>
        (Task)preload.Invoke(engine, [token])!;
    for (int i = 0; i < 5; i++)
    {
        IOcrEngine engine = new TesseractLibraryOcrEngine(options);
        using var cleanup = engine as IDisposable;
        await Prime(engine);
        firstAfterPreload.Add(await Measure(engine, firstSample, i + 1));
    }

    IOcrEngine concurrent = new TesseractLibraryOcrEngine(options);
    using var stop = concurrent as IDisposable;
    await Prime(concurrent, new CancellationToken(true));
    var loading = Prime(concurrent);
    if (!(await Measure(concurrent, firstSample, 0)).Hit)
        throw new InvalidOperationException("A capture during preload was lost.");
    await loading;
    IOcrEngine closing = new TesseractLibraryOcrEngine(options);
    var starting = Prime(closing);
    (closing as IDisposable)?.Dispose();
    await starting;
    await Prime(closing);

    var empty = Directory.CreateTempSubdirectory("snaptranslate-empty-models-");
    try
    {
        Environment.SetEnvironmentVariable("SNAPTRANSLATE_TESSDATA_DIR", empty.FullName);
        IOcrEngine missing = new TesseractLibraryOcrEngine(new AppSettings().ToOptions());
        using var cleanup = missing as IDisposable;
        await Prime(missing);
    }
    finally
    {
        Environment.SetEnvironmentVariable("SNAPTRANSLATE_TESSDATA_DIR", directory);
        empty.Delete();
    }
    Console.WriteLine($"First after model preload {Summary(firstAfterPreload)}");
    Console.WriteLine("Preload, early cancellation, capture during load, shutdown and missing models passed.");
}

var summary = new
{
    Assembly = Hash(typeof(TesseractLibraryOcrEngine).Assembly.Location),
    Models = hashes,
    Rounds = rounds,
    Cold = Summary(cold),
    Warm = Summary(warm),
    FirstAfterPreload = firstAfterPreload.Count == 0 ? null : Summary(firstAfterPreload),
    PerGroup = warm.GroupBy(r => (r.Sample.Dark, r.Sample.Size))
        .Select(group => new { group.Key.Dark, group.Key.Size, Stats = Summary(group) }),
    ColdSamples = cold,
    FirstAfterPreloadSamples = firstAfterPreload,
    WarmSamples = warm
};
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
File.WriteAllText(output, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"Cold {summary.Cold}");
Console.WriteLine($"Warm {summary.Warm}");
Console.WriteLine(output);
return 0;

async Task<Reading> Measure(IOcrEngine engine, Sample sample, int round, CancellationToken token = default)
{
    using var capture = new CaptureRegion(new Bitmap(360, 140), origin);
    Point point;
    using (var canvas = Graphics.FromImage(capture.Bitmap))
    using (var font = new Font(sample.Font, sample.Size, FontStyle.Regular, GraphicsUnit.Pixel))
    using (var format = StringFormat.GenericTypographic)
    {
        canvas.Clear(sample.Dark ? Color.FromArgb(30, 30, 30) : Color.White);
        canvas.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        var area = new RectangleF(20, 55, 320, 75);
        format.SetMeasurableCharacterRanges([new(sample.Text.IndexOf(sample.Expected, StringComparison.Ordinal), sample.Expected.Length)]);
        using var region = canvas.MeasureCharacterRanges(sample.Text, font, area, format)[0];
        var target = region.GetBounds(canvas);
        point = Point.Round(new PointF(target.Left + target.Width / 2, target.Top + target.Height / 2));
        point.Offset(origin);
        canvas.DrawString(sample.Text, font, sample.Dark ? Brushes.WhiteSmoke : Brushes.Black, area, format);
    }

    long began = Stopwatch.GetTimestamp();
    var result = await engine.RecognizeAsync(capture, token);
    var text = result.FindNearestText(point)?.Text;
    var elapsed = Stopwatch.GetElapsedTime(began).TotalMilliseconds;
    if (result.StatusMessage != null) throw new InvalidOperationException(result.StatusMessage);
    return new Reading(sample, round, point.X, point.Y, text, text == sample.Expected, Math.Round(elapsed, 3));
}

static object Summary(IEnumerable<Reading> values)
{
    var items = values.ToArray();
    double[] durations = items.Select(x => x.Milliseconds).Order().ToArray();
    double Percentile(double fraction) => durations[(int)Math.Ceiling(durations.Length * fraction) - 1];
    return new { Total = items.Length, Exact = items.Count(x => x.Hit), MedianMs = Percentile(0.5), P95Ms = Percentile(0.95) };
}

sealed record Sample(string Text, string Expected, string Font, int Size, bool Dark);
sealed record Reading(Sample Sample, int Round, int X, int Y, string? Actual, bool Hit, double Milliseconds);
