using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SnapTranslate.Configuration;
using SnapTranslate.Services;

namespace SnapTranslate.Runtime;

internal static class CaptureTestRunner
{
    private const int SuccessExitCode = 0;
    private const int UsageExitCode = 2;
    private const int RuntimeErrorExitCode = 3;
    private const int ExpectationFailedExitCode = 10;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(45);

    public static bool IsCaptureTest(string[] args)
    {
        return args.Any(arg => arg.Equals("--capture-test", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<int> RunAsync(string[] args)
    {
        string? outputPath = CaptureTestOptions.GetValue(args, "--out");
        try
        {
            CaptureTestOptions options = CaptureTestOptions.Parse(args);
            using CancellationTokenSource cts = new(options.Timeout);
            CaptureTestReport report = options.Mode == CaptureTestMode.Screen
                ? await RunScreenTestAsync(options, cts.Token)
                : await RunImageTestAsync(options, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(options.ExpectText))
            {
                report = report with
                {
                    ExpectText = options.ExpectText,
                    ExpectationPassed = ContainsExpectedText(report.Text, options.ExpectText)
                };
            }

            await WriteReportAsync(report, outputPath);
            return report.ExpectationPassed == false ? ExpectationFailedExitCode : SuccessExitCode;
        }
        catch (CaptureTestUsageException ex)
        {
            await WriteReportAsync(CaptureTestReport.Failed("usage", ex.Message), outputPath);
            return UsageExitCode;
        }
        catch (OperationCanceledException)
        {
            await WriteReportAsync(CaptureTestReport.Failed("timeout", "Capture test timed out."), outputPath);
            return RuntimeErrorExitCode;
        }
        catch (Exception ex)
        {
            await WriteReportAsync(CaptureTestReport.Failed("error", ex.Message), outputPath);
            return RuntimeErrorExitCode;
        }
    }

    private static async Task<CaptureTestReport> RunImageTestAsync(CaptureTestOptions options, CancellationToken cancellationToken)
    {
        // Image fixtures never need credentials or the user's saved desktop configuration.
        AppOptions appOptions = new AppSettings().ToOptions();
        using CaptureRegion capture = new(new Bitmap(options.ImagePath!), new Point(options.OriginX, options.OriginY));
        Point screenPoint = new(options.OriginX + options.X, options.OriginY + options.Y);
        Stopwatch stopwatch = Stopwatch.StartNew();

        IOcrEngine ocrEngine = options.BuiltInOcr
            ? new TesseractLibraryOcrEngine(appOptions)
            : CapturePipelineFactory.CreateOcrEngine(appOptions);
        using var ocrLifetime = ocrEngine as IDisposable;
        OcrResult result = await ocrEngine.RecognizeAsync(capture, cancellationToken);
        bool region = options.Mode == CaptureTestMode.Region;
        OcrTextLine? selectedLine = region ? null : result.FindNearestText(screenPoint);
        string selectedText = region
            ? result.GetRegionText()
            : TextSanitizer.NormalizeForTranslation(selectedLine?.Text ?? string.Empty);

        stopwatch.Stop();
        return new CaptureTestReport(
            Mode: region ? "region" : "image",
            Ok: true,
            HasText: TextSanitizer.IsUsefulForTranslation(selectedText),
            Text: string.IsNullOrWhiteSpace(selectedText) ? null : selectedText,
            StatusMessage: result.StatusMessage,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Point: region ? null : new CaptureTestPoint(options.X, options.Y),
            ScreenPoint: region ? null : new CaptureTestPoint(screenPoint.X, screenPoint.Y),
            ImagePath: options.ImagePath,
            CaptureOrigin: new CaptureTestPoint(capture.Origin.X, capture.Origin.Y),
            CaptureSize: new CaptureTestSize(capture.Bitmap.Width, capture.Bitmap.Height),
            SelectedBounds: selectedLine is null ? null : CaptureTestRectangle.FromRectangle(selectedLine.ScreenBounds),
            Lines: result.Lines.Select(CaptureTestLine.FromLine).ToArray(),
            Error: null,
            ExpectText: null,
            ExpectationPassed: null);
    }

    private static async Task<CaptureTestReport> RunScreenTestAsync(CaptureTestOptions options, CancellationToken cancellationToken)
    {
        AppOptions appOptions = new();
        Point screenPoint = new(options.X, options.Y);
        Stopwatch stopwatch = Stopwatch.StartNew();

        IPointTextCaptureEngine captureEngine = CapturePipelineFactory.CreatePointTextCaptureEngine(appOptions);
        using var captureLifetime = captureEngine as IDisposable;
        PointTextCaptureResult result = await captureEngine.CaptureAsync(screenPoint, cancellationToken);
        string? selectedText = string.IsNullOrWhiteSpace(result.Text)
            ? null
            : TextSanitizer.NormalizeForTranslation(result.Text);

        stopwatch.Stop();
        return new CaptureTestReport(
            Mode: "screen",
            Ok: true,
            HasText: TextSanitizer.IsUsefulForTranslation(selectedText ?? string.Empty),
            Text: selectedText,
            StatusMessage: result.StatusMessage,
            DurationMs: stopwatch.ElapsedMilliseconds,
            Point: new CaptureTestPoint(options.X, options.Y),
            ScreenPoint: new CaptureTestPoint(options.X, options.Y),
            ImagePath: null,
            CaptureOrigin: null,
            CaptureSize: null,
            SelectedBounds: null,
            Lines: null,
            Error: null,
            ExpectText: null,
            ExpectationPassed: null);
    }

    private static bool ContainsExpectedText(string? actualText, string expectedText)
    {
        if (string.IsNullOrWhiteSpace(actualText))
        {
            return false;
        }

        return actualText.ReplaceLineEndings().Contains(expectedText.ReplaceLineEndings(), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task WriteReportAsync(CaptureTestReport report, string? outputPath)
    {
        string resolvedOutputPath = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(Environment.CurrentDirectory, "snaptranslate-capture-test.json")
            : Path.GetFullPath(outputPath);
        report = report with { OutputPath = resolvedOutputPath };

        string? directory = Path.GetDirectoryName(resolvedOutputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(resolvedOutputPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Console.WriteLine(json);
    }

    private sealed record CaptureTestOptions(
        CaptureTestMode Mode,
        bool BuiltInOcr,
        string? ImagePath,
        int X,
        int Y,
        int OriginX,
        int OriginY,
        string? ExpectText,
        TimeSpan Timeout)
    {
        public static CaptureTestOptions Parse(string[] args)
        {
            string modeText = GetModeText(args);
            CaptureTestMode mode = ParseMode(modeText, args);
            int x = mode == CaptureTestMode.Region ? 0 : ParseRequiredInt(args, "--x");
            int y = mode == CaptureTestMode.Region ? 0 : ParseRequiredInt(args, "--y");
            string? imagePath = GetValue(args, "--image");
            if (mode is CaptureTestMode.Image or CaptureTestMode.Region)
            {
                if (string.IsNullOrWhiteSpace(imagePath))
                {
                    throw new CaptureTestUsageException("Image capture test requires --image <path>.");
                }

                imagePath = Path.GetFullPath(imagePath);
                if (!File.Exists(imagePath))
                {
                    throw new CaptureTestUsageException($"Image file does not exist: {imagePath}");
                }
            }

            int originX = ParseOptionalInt(args, "--origin-x", 0);
            int originY = ParseOptionalInt(args, "--origin-y", 0);
            int timeoutMs = ParseOptionalInt(args, "--timeout-ms", (int)DefaultTimeout.TotalMilliseconds);
            if (timeoutMs <= 0)
            {
                throw new CaptureTestUsageException("--timeout-ms must be greater than zero.");
            }

            return new CaptureTestOptions(
                mode,
                Has(args, "--builtin-ocr"),
                imagePath,
                x,
                y,
                originX,
                originY,
                GetValue(args, "--expect"),
                TimeSpan.FromMilliseconds(timeoutMs));
        }

        private static string GetModeText(string[] args)
        {
            for (int index = 0; index < args.Length; index++)
            {
                if (!args[index].Equals("--capture-test", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return args[index + 1];
                }

                break;
            }

            return string.Empty;
        }

        private static CaptureTestMode ParseMode(string modeText, string[] args)
        {
            if (modeText.Equals("region", StringComparison.OrdinalIgnoreCase))
            {
                return CaptureTestMode.Region;
            }

            if (modeText.Equals("image", StringComparison.OrdinalIgnoreCase) || Has(args, "--image"))
            {
                return CaptureTestMode.Image;
            }

            if (modeText.Equals("screen", StringComparison.OrdinalIgnoreCase) || Has(args, "--screen"))
            {
                return CaptureTestMode.Screen;
            }

            throw new CaptureTestUsageException("Usage: --capture-test region --image <path>, --capture-test image --image <path> --x <n> --y <n>, or --capture-test screen --x <n> --y <n>. For image/region, add --builtin-ocr to use only local Tesseract.");
        }

        private static bool Has(string[] args, string name)
        {
            return args.Any(arg => arg.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        public static string? GetValue(string[] args, string name)
        {
            for (int index = 0; index < args.Length - 1; index++)
            {
                if (args[index].Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return args[index + 1];
                }
            }

            return null;
        }

        private static int ParseRequiredInt(string[] args, string name)
        {
            string? value = GetValue(args, name);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new CaptureTestUsageException($"{name} is required.");
            }

            return ParseInt(name, value);
        }

        private static int ParseOptionalInt(string[] args, string name, int fallback)
        {
            string? value = GetValue(args, name);
            return string.IsNullOrWhiteSpace(value) ? fallback : ParseInt(name, value);
        }

        private static int ParseInt(string name, string value)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : throw new CaptureTestUsageException($"{name} must be an integer.");
        }
    }

    private enum CaptureTestMode
    {
        Image,
        Region,
        Screen
    }

    private sealed class CaptureTestUsageException : Exception
    {
        public CaptureTestUsageException(string message)
            : base(message)
        {
        }
    }

    private sealed record CaptureTestReport(
        string Mode,
        bool Ok,
        bool HasText,
        string? Text,
        string? StatusMessage,
        long DurationMs,
        CaptureTestPoint? Point,
        CaptureTestPoint? ScreenPoint,
        string? ImagePath,
        CaptureTestPoint? CaptureOrigin,
        CaptureTestSize? CaptureSize,
        CaptureTestRectangle? SelectedBounds,
        CaptureTestLine[]? Lines,
        string? Error,
        string? ExpectText,
        bool? ExpectationPassed)
    {
        public string? OutputPath { get; init; }

        public static CaptureTestReport Failed(string mode, string error)
        {
            return new CaptureTestReport(
                mode,
                Ok: false,
                HasText: false,
                Text: null,
                StatusMessage: null,
                DurationMs: 0,
                Point: null,
                ScreenPoint: null,
                ImagePath: null,
                CaptureOrigin: null,
                CaptureSize: null,
                SelectedBounds: null,
                Lines: null,
                Error: error,
                ExpectText: null,
                ExpectationPassed: null);
        }
    }

    private sealed record CaptureTestPoint(int X, int Y);

    private sealed record CaptureTestSize(int Width, int Height);

    private sealed record CaptureTestRectangle(int Left, int Top, int Width, int Height)
    {
        public static CaptureTestRectangle FromRectangle(Rectangle rectangle)
        {
            return new CaptureTestRectangle(rectangle.Left, rectangle.Top, rectangle.Width, rectangle.Height);
        }
    }

    private sealed record CaptureTestLine(
        string Text,
        CaptureTestRectangle Bounds,
        double Confidence,
        CaptureTestLine[]? Tokens)
    {
        public static CaptureTestLine FromLine(OcrTextLine line)
        {
            return new CaptureTestLine(
                line.Text,
                CaptureTestRectangle.FromRectangle(line.ScreenBounds),
                line.Confidence,
                line.Tokens?.Select(FromLine).ToArray());
        }
    }
}
