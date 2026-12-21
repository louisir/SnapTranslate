using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SnapTranslate.Configuration;

namespace SnapTranslate.Services;

public sealed class PaddleOcrProcessEngine : IOcrEngine
{
    private readonly AppOptions _options;
    private readonly Lazy<string?> _runner;
    private readonly bool _configured;

    public PaddleOcrProcessEngine(AppOptions options)
    {
        _options = options;
        _configured = options.PaddleOcrRunnerPath is not null || HasCustomPython(options.PythonPath);
        _runner = new(() => ResolveRunner(AppContext.BaseDirectory, options.PaddleOcrRunnerPath, options.PythonPath));
    }

    public Task<OcrResult> RecognizeAsync(CaptureRegion capture, CancellationToken cancellationToken) =>
        ExternalOcrEngine.RunAsync(capture, "PaddleOCR", _options.OcrProcessTimeout, cancellationToken,
            useStdin: false, _configured, CreateStartInfo, output => Parse(output, capture));

    private static bool HasCustomPython(string? python) =>
        !string.IsNullOrWhiteSpace(python) && !string.Equals(python.Trim(), "python", StringComparison.OrdinalIgnoreCase);

    internal static string? ResolveRunner(string baseDirectory, string? runnerPath, string? python)
    {
        if (!string.IsNullOrWhiteSpace(runnerPath))
        {
            return File.Exists(runnerPath) ? runnerPath : null;
        }

        // The development script ships with every installation. Its presence
        // does not imply that Python, Paddle or the user's models are installed.
        string directory = Path.Combine(baseDirectory, "ocr", "paddle");
        if (HasCustomPython(python))
        {
            string script = Path.Combine(directory, "runner.py");
            if (File.Exists(script))
            {
                return script;
            }
        }

        return new[] { Path.Combine(directory, "paddleocr-runner.exe"), Path.Combine(baseDirectory, "paddleocr-runner.exe") }
            .FirstOrDefault(File.Exists);
    }

    private ProcessStartInfo? CreateStartInfo(string imagePath)
    {
        if (_runner.Value is not { } runner)
        {
            return null;
        }

        bool script = Path.GetExtension(runner).Equals(".py", StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo(script ? _options.PythonPath : runner);
        if (script)
        {
            info.ArgumentList.Add(runner);
            info.Environment["PYTHONIOENCODING"] = "utf-8";
        }
        info.ArgumentList.Add("--image");
        info.ArgumentList.Add(imagePath);
        info.ArgumentList.Add("--lang");
        info.ArgumentList.Add(_options.PaddleOcrLanguage);
        return info;
    }

    private static OcrResult Parse(string output, CaptureRegion capture)
    {
        PaddleOcrResponse? response = JsonSerializer.Deserialize<PaddleOcrResponse>(output);
        if (response?.Lines is null)
        {
            throw new JsonException();
        }

        List<OcrTextLine> lines = [];
        foreach (PaddleOcrLine? line in response.Lines)
        {
            if (line?.Box is not [int x, int y, int width, int height, ..] ||
                string.IsNullOrWhiteSpace(line.Text) || line.Score is < 0.2 or > 1 ||
                !double.IsFinite(line.Score) || x < 0 || y < 0 || width < 1 || height < 1 ||
                x > capture.Bitmap.Width - width || y > capture.Bitmap.Height - height)
            {
                continue;
            }

            Rectangle bounds = new(capture.Origin.X + x, capture.Origin.Y + y, width, height);
            lines.Add(new OcrTextLine(line.Text.Trim(), bounds, line.Score * 100.0));
        }
        // Do not pass exception text from the Python runner through to the UI.
        return new OcrResult(lines, lines.Count == 0 && !string.IsNullOrWhiteSpace(response.Status)
            ? "PaddleOCR 未识别到文字，请检查 OCR 设置。" : null);
    }

    private sealed record PaddleOcrResponse(
        [property: JsonPropertyName("lines")] List<PaddleOcrLine?>? Lines,
        [property: JsonPropertyName("status")] string? Status);

    private sealed record PaddleOcrLine(
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("box")] int[]? Box,
        [property: JsonPropertyName("score")] double Score);
}
