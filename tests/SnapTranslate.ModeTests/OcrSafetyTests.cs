using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SnapTranslate.Configuration;
using SnapTranslate.Runtime;
using SnapTranslate.Services;

internal static class OcrSafetyTests
{
    private const string TestLanguage = "test --literal 中文";
    private const string Secret = @"C:\private\do-not-display.txt";
    private const string AzureKey = "SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY";
    private const string LibreKey = "SNAPTRANSLATE_LIBRETRANSLATE_API_KEY";
    private static string Worker => Path.ChangeExtension(typeof(OcrSafetyTests).Assembly.Location, ".exe");

    // Only the current test apphost is launched. No shell, interpreter, actual
    // OCR executable or arbitrary script is used. All images are synthetic.
    public static bool TryRunWorker(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("stdin" or "--image" or "--ocr-wait"))
        {
            return false;
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        if (Environment.GetEnvironmentVariable(AzureKey) is not null ||
            Environment.GetEnvironmentVariable(LibreKey) is not null)
        {
            Environment.ExitCode = 9;
            return true;
        }
        if (args is ["--ocr-wait", string name])
        {
            using var ready = EventWaitHandle.OpenExisting(name);
            ready.Set();
            Thread.Sleep(10000); // hard limit in case the lifetime test itself fails
            return true;
        }
        if (args is ["stdin", "stdout", "-l", TestLanguage, "--psm", "6", .., "tsv"])
        {
            using Stream stream = Console.OpenStandardInput();
            if (ReadPng(stream))
            {
                Console.WriteLine("header\n5\t1\t1\t1\t1\t1\t3\t4\t16\t8\t96\tHello");
                Console.WriteLine("5\t1\t1\t1\t1\t2\t3\t4\t16\t8\tNaN\tinvalid");
                Console.WriteLine("5\t1\t1\t1\t1\t3\t-9\t4\t16\t8\t98\tinvalid");
            }
            return true;
        }
        if (args is ["--image", string path, "--lang", string language] &&
            Path.GetDirectoryName(path) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
            Path.GetFileName(path).StartsWith("snaptranslate-", StringComparison.Ordinal))
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            var acl = new FileInfo(path).GetAccessControl();
            if (!acl.AreAccessRulesProtected ||
                acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .Any(rule => rule.IdentityReference != identity.User))
            {
                Environment.ExitCode = 8;
                return true;
            }
            using var image = File.OpenRead(path);
            if (ReadPng(image))
            {
                if (language == TestLanguage)
                {
                    Console.WriteLine("""{"lines":[null,{"text":"ignored","box":null,"score":1},{"text":"weak","box":[1,1,5,5],"score":0.1},{"text":"你好","box":[3,4,16,8],"score":0.99}],"status":"private"}""");
                    return true;
                }
                if (language == "status")
                {
                    Console.WriteLine("""{"lines":[],"status":"private"}""");
                    return true;
                }
                if (language.StartsWith("hang-", StringComparison.Ordinal))
                {
                    // Keep a descendant alive and a lock on the PNG.
                    using var child = Process.Start(WaitWorker(language));
                    Thread.Sleep(10000);
                    return true;
                }
            }
        }
        Console.Error.WriteLine(new string('x', 150000) + Secret);
        Environment.ExitCode = 7;
        return true;

        static bool ReadPng(Stream stream)
        {
            Span<byte> header = stackalloc byte[8];
            stream.ReadExactly(header);
            stream.CopyTo(Stream.Null);
            return header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        }
    }

    private static ProcessStartInfo WaitWorker(string name) => new(Worker)
    {
        ArgumentList = { "--ocr-wait", name },
        UseShellExecute = false,
        CreateNoWindow = true
    };

    public static async Task RunAsync(Action<bool, string> check)
    {
        string[] variables = ["TMP", "TEMP", AzureKey, LibreKey, "SNAPTRANSLATE_TESSERACT_PATH", "SNAPTRANSLATE_TESSDATA_DIR",
            "SNAPTRANSLATE_PADDLEOCR_RUNNER", "SNAPTRANSLATE_PYTHON", "SNAPTRANSLATE_OCR_LANG", "SNAPTRANSLATE_PADDLEOCR_LANG"];
        var original = variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        var directory = Directory.CreateTempSubdirectory("ocr-safety-");
        try
        {
            foreach (string variable in variables)
                Environment.SetEnvironmentVariable(variable, variable is "TEMP" or "TMP" ? directory.FullName : null);
            Environment.SetEnvironmentVariable(AzureKey, "synthetic-azure-secret");
            Environment.SetEnvironmentVariable(LibreKey, "synthetic-libre-secret");
            await RunIsolatedAsync(directory, check);
        }
        finally
        {
            foreach (var pair in original)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            directory.Delete();
        }
    }

    private static async Task RunIsolatedAsync(DirectoryInfo directory, Action<bool, string> check)
    {
        string root = AppContext.BaseDirectory;
        string script = Path.Combine(root, "ocr", "paddle", "runner.py");
        check(File.Exists(script) && PaddleOcrProcessEngine.ResolveRunner(root, null, "python") != script,
            "shipping a development script does not opt into Python");
        check(PaddleOcrProcessEngine.ResolveRunner(root, script, "python") == script &&
              PaddleOcrProcessEngine.ResolveRunner(root, null, "custom-python.exe") == script,
            "explicit runner or Python environment enables Paddle");

        // Exercise the actual English model copied by NuGet. Guard against a
        // developer's packaged Paddle binary and never probe the machine's CLI.
        if (PaddleOcrProcessEngine.ResolveRunner(root, null, "python") is null)
        {
            var options = new AppSettings { TesseractPath = Path.Combine(directory.FullName, "disabled.exe") }.ToOptions();
            var region = CapturePipelineFactory.CreateOcrEngine(options);
            using var release = region as IDisposable;
            using var label = new CaptureRegion(new Bitmap(360, 140), Point.Empty);
            using (Graphics graphics = Graphics.FromImage(label.Bitmap))
            using (Font font = new("Segoe UI", 24, GraphicsUnit.Pixel))
            {
                graphics.Clear(Color.White);
                graphics.DrawString("Screen translation", font, Brushes.Black, 20, 50);
            }
            var english = await region.RecognizeAsync(label, default);
            check(english.GetRegionText() == "Screen translation" && !directory.EnumerateFiles("*.png").Any(),
                "clean install reads English with the bundled model without a CLI or Python");
        }

        using var capture = new CaptureRegion(new Bitmap(32, 20), new Point(-100, 5));
        using var pipeline = new FallbackOcrEngine(new Stub("…", 90), new Stub("weak", 10), new Stub("OK", 98));
        check((await pipeline.RecognizeAsync(capture, default)).Lines.Count == 0, "uniform image bypasses all OCR");
        capture.Bitmap.SetPixel(31, 19, Color.Black);
        check((await pipeline.RecognizeAsync(capture, default)).GetRegionText() == "OK",
            "one changed pixel prevents a false blank, weak and unusable rows trigger fallback");
        check((await pipeline.RecognizeAsync(capture, new CancellationToken(true))).Lines.Count == 0,
            "cancelled image does not enter OCR");
        try
        {
            await ScreenCaptureService.CaptureRectangleAsync(Rectangle.Empty, new CancellationToken(true));
            throw new Exception("pre-cancelled capture unexpectedly ran");
        }
        catch (OperationCanceledException)
        {
            check(true, "pre-cancelled region never reaches the screen API");
        }

        var settings = new AppSettings { PaddleOcrRunnerPath = Worker, TesseractPath = Worker,
            OcrLanguage = TestLanguage, PaddleOcrLanguage = TestLanguage };
        var cli = new TesseractCliOcrEngine(settings.ToOptions());
        var viaStdin = await cli.RecognizeAsync(capture, default);
        check(viaStdin.Lines is [{ Text: "Hello" }] && viaStdin.Lines[0].ScreenBounds == new Rectangle(-97, 9, 16, 8),
            "CLI receives PNG over stdin, one language argument and valid TSV coordinates");
        Task<OcrResult> Paddle(string language, CancellationToken token = default)
        {
            settings.PaddleOcrLanguage = language;
            return new PaddleOcrProcessEngine(settings.ToOptions()).RecognizeAsync(capture, token);
        }
        var viaPath = await Paddle(TestLanguage);
        check(viaStdin.Lines.Count == 1 && viaPath.Lines.Count == 1 &&
            Environment.GetEnvironmentVariable(AzureKey) == "synthetic-azure-secret" &&
            Environment.GetEnvironmentVariable(LibreKey) == "synthetic-libre-secret",
            "neither OCR child inherits translation keys and the parent environment is unchanged");
        check(viaPath.Lines is [{ Text: "你好" }] && viaPath.StatusMessage is null &&
            !directory.EnumerateFiles("snaptranslate-*.png").Any(), "Paddle reads user-only PNG, decodes UTF-8, filters bad boxes and removes image");
        foreach (string test in new[] { "status", "failure" })
        {
            var error = await Paddle(test);
            check(error.Lines.Count == 0 && error.StatusMessage?.Contains("private") == false &&
                !directory.EnumerateFiles("snaptranslate-*.png").Any(), $"runner {test} hides private output and cleans image");
        }

        string name = "hang-" + Guid.NewGuid().ToString("N");
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name))
        using (var stop = new CancellationTokenSource())
        {
            var work = Paddle(name, stop.Token);
            check(ready.WaitOne(5000), "runner and descendant started in background");
            stop.Cancel();
            var cancelled = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(cancelled.Lines.Count == 0 && cancelled.StatusMessage is null &&
                !directory.EnumerateFiles("snaptranslate-*.png").Any(), "cancellation closes locked image and returns quietly");
        }
        check(WorkerStopped(name), "no surviving child process after cancellation");

        name = "hang-" + Guid.NewGuid().ToString("N");
        settings.PaddleOcrLanguage = name;
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name))
        using (var running = new FallbackOcrEngine(new PaddleOcrProcessEngine(settings.ToOptions()), new Stub("late", 98)))
        {
            var work = running.RecognizeAsync(capture, default);
            check(ready.WaitOne(5000), "runner started before settings reload");
            running.Dispose();
            var cancelled = await work.WaitAsync(TimeSpan.FromSeconds(3));
            check(cancelled.Lines.Count == 0 && (await running.RecognizeAsync(capture, default)).Lines.Count == 0 &&
                !directory.EnumerateFiles("snaptranslate-*.png").Any(), "pipeline disposal stops fallback and rejects new work");
        }
        check(WorkerStopped(name), "disposal also terminates child processes");

        name = "hang-" + Guid.NewGuid().ToString("N");
        using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name))
        {
            // A PNG larger than the pipe capacity forces a pending stdin write
            // while the fake worker keeps both output streams open.
            using var noise = new CaptureRegion(new Bitmap(256, 256), Point.Empty);
            var random = new Random(1);
            for (int y = 0; y < 256; y++)
                for (int x = 0; x < 256; x++)
                    noise.Bitmap.SetPixel(x, y, Color.FromArgb(random.Next()));
            var result = await ExternalOcrEngine.RunAsync(noise, "fixture", TimeSpan.FromSeconds(1.5), default,
                useStdin: true, configured: true, _ => WaitWorker(name), _ => new OcrResult([]))
                .WaitAsync(TimeSpan.FromSeconds(4));
            check(ready.WaitOne(0) && result.StatusMessage?.Contains("超时") == true, "hung runner times out despite blocked input and open output pipes");
        }
        check(WorkerStopped(name), "timed-out runner was terminated");
    }

    private static bool WorkerStopped(string name) => SpinWait.SpinUntil(() =>
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var handle))
            return true;
        handle.Dispose();
        return false;
    }, 1000);

    private sealed class Stub(string text, double confidence) : IOcrEngine
    {
        public Task<OcrResult> RecognizeAsync(CaptureRegion capture, CancellationToken cancellationToken) =>
            Task.FromResult(new OcrResult([new OcrTextLine(text, new Rectangle(3, 4, 16, 8), confidence)]));
    }
}
