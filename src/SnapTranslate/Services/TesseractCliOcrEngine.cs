using System.Diagnostics;
using System.Globalization;
using System.IO;
using SnapTranslate.Configuration;

namespace SnapTranslate.Services;

public sealed class TesseractCliOcrEngine : IOcrEngine
{
    private readonly AppOptions _options;
    private readonly Lazy<TesseractRuntime?> _runtime;

    public TesseractCliOcrEngine(AppOptions options)
    {
        _options = options;
        _runtime = new(ResolveRuntime);
    }

    public Task<OcrResult> RecognizeAsync(CaptureRegion capture, CancellationToken cancellationToken) =>
        ExternalOcrEngine.RunAsync(capture, "Tesseract CLI", _options.OcrProcessTimeout, cancellationToken,
            useStdin: true, _options.TesseractPath is not null, CreateStartInfo,
            output => new OcrResult(ParseTsv(output, capture)));

    private ProcessStartInfo? CreateStartInfo(string input)
    {
        if (_runtime.Value is not { } runtime)
        {
            return null;
        }

        var info = new ProcessStartInfo(runtime.ExecutablePath);
        info.ArgumentList.Add(input);
        info.ArgumentList.Add("stdout");
        info.ArgumentList.Add("-l");
        info.ArgumentList.Add(_options.OcrLanguage);
        info.ArgumentList.Add("--psm");
        info.ArgumentList.Add("6");
        if (!string.IsNullOrWhiteSpace(runtime.TessDataDirectory))
        {
            info.ArgumentList.Add("--tessdata-dir");
            info.ArgumentList.Add(runtime.TessDataDirectory);
        }
        info.ArgumentList.Add("tsv");
        return info;
    }

    private TesseractRuntime? ResolveRuntime()
    {
        if (!string.IsNullOrWhiteSpace(_options.TesseractPath))
        {
            return File.Exists(_options.TesseractPath) ? CreateRuntime(_options.TesseractPath) : null;
        }

        string baseDirectory = AppContext.BaseDirectory;
        foreach (string relativePath in new[]
                 {
                     Path.Combine("ocr", "tesseract", "tesseract.exe"),
                     Path.Combine("tesseract", "tesseract.exe"),
                     Path.Combine("tools", "tesseract", "tesseract.exe")
                 })
        {
            string candidate = Path.Combine(baseDirectory, relativePath);
            if (File.Exists(candidate))
            {
                return CreateRuntime(candidate);
            }
        }

        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (string directory in path.Split(Path.PathSeparator))
        {
            string folder = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder))
            {
                continue;
            }
            string candidate = Path.Combine(folder, "tesseract.exe");
            if (File.Exists(candidate))
            {
                return CreateRuntime(candidate);
            }
        }

        return null;
    }

    private TesseractRuntime CreateRuntime(string executablePath)
    {
        string? tessDataDirectory = ResolveTessDataDirectory(executablePath);
        return new TesseractRuntime(executablePath, tessDataDirectory);
    }

    private string? ResolveTessDataDirectory(string executablePath)
    {
        if (!string.IsNullOrWhiteSpace(_options.TessDataDirectory) &&
            Directory.Exists(_options.TessDataDirectory))
        {
            return _options.TessDataDirectory;
        }

        string executableDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory;
        foreach (string candidate in new[]
                 {
                     Path.Combine(executableDirectory, "tessdata"),
                     Path.Combine(AppContext.BaseDirectory, "ocr", "tesseract", "tessdata"),
                     Path.Combine(AppContext.BaseDirectory, "tessdata")
                 })
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<OcrTextLine> ParseTsv(string tsv, CaptureRegion capture)
    {
        List<TsvWord> words = new();
        string[] rows = tsv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string row in rows.Skip(1))
        {
            string[] columns = row.Split('\t');
            if (columns.Length < 12 || columns[0] != "5")
            {
                continue;
            }

            string text = columns[11].Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (!TryParseInt(columns[6], out int left) ||
                !TryParseInt(columns[7], out int top) ||
                !TryParseInt(columns[8], out int width) ||
                !TryParseInt(columns[9], out int height) ||
                left < 0 || top < 0 || width < 1 || height < 1 ||
                left > capture.Bitmap.Width - width || top > capture.Bitmap.Height - height)
            {
                continue;
            }

            if (!TryParseDouble(columns[10], out double confidence) || !double.IsFinite(confidence) || confidence is < 0 or > 100)
            {
                continue;
            }
            string key = string.Join(':', columns[1], columns[2], columns[3], columns[4]);
            words.Add(new TsvWord(key, text, new Rectangle(capture.Origin.X + left, capture.Origin.Y + top, width, height), confidence));
        }

        return words
            .GroupBy(word => word.LineKey)
            .Select(group =>
            {
                TsvWord[] lineWords = group.OrderBy(word => word.Bounds.Left).ToArray();
                string text = string.Join(" ", lineWords.Select(word => word.Text));
                Rectangle bounds = lineWords.Select(word => word.Bounds).Aggregate(Rectangle.Union);
                double confidence = lineWords.Average(word => word.Confidence);
                OcrTextLine[] tokens = lineWords
                    .Select(word => new OcrTextLine(word.Text, word.Bounds, word.Confidence))
                    .ToArray();
                return new OcrTextLine(text, bounds, confidence, tokens);
            })
            .Where(line => line.Confidence >= 15)
            .Where(OcrResult.IsUsefulTesseractLine)
            .ToArray();
    }

    private static bool TryParseInt(string value, out int result) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    private static bool TryParseDouble(string value, out double result) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    private sealed record TsvWord(string LineKey, string Text, Rectangle Bounds, double Confidence);

    private sealed record TesseractRuntime(string ExecutablePath, string? TessDataDirectory);
}
