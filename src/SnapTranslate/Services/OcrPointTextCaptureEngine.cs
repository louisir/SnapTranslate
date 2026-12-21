using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnapTranslate.Services;

public sealed class OcrPointTextCaptureEngine : IPointTextCaptureEngine, IDisposable
{
    private readonly ScreenCaptureService _captureService;
    private readonly IOcrEngine _ocrEngine;

    public OcrPointTextCaptureEngine(ScreenCaptureService captureService, IOcrEngine ocrEngine)
    {
        _captureService = captureService;
        _ocrEngine = ocrEngine;
    }

    public void Dispose() => (_ocrEngine as IDisposable)?.Dispose();

    public async Task<PointTextCaptureResult> CaptureAsync(Point screenPoint, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new PointTextCaptureResult(null);
        }
        using CaptureRegion capture = await Task.Run(() => _captureService.CaptureAround(screenPoint),
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        SelectionCaptureDiagnostics.Write(
            $"point.ocr.capture point={screenPoint.X},{screenPoint.Y} origin={capture.Origin.X},{capture.Origin.Y} size={capture.Bitmap.Width}x{capture.Bitmap.Height}");
        OcrResult ocrResult = await _ocrEngine.RecognizeAsync(capture, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            return new PointTextCaptureResult(null);
        }

        OcrTextLine? line = ocrResult.FindNearestText(screenPoint);
        if (line is null || string.IsNullOrWhiteSpace(line.Text))
        {
            SelectionCaptureDiagnostics.Write(
                $"point.ocr.none lines={ocrResult.Lines.Count} status={SelectionCaptureDiagnostics.Text(ocrResult.StatusMessage)}");
            return new PointTextCaptureResult(null, ocrResult.StatusMessage);
        }

        string normalizedText = TextSanitizer.NormalizeForTranslation(line.Text);
        if (!TextSanitizer.IsUsefulForTranslation(normalizedText))
        {
            SelectionCaptureDiagnostics.Write(
                $"point.ocr.unusable text={SelectionCaptureDiagnostics.Text(normalizedText)} bounds={FormatRectangle(line.ScreenBounds)} confidence={line.Confidence:F1}");
            return new PointTextCaptureResult(null, ocrResult.StatusMessage);
        }

        SelectionCaptureDiagnostics.Write(
            $"point.ocr.hit text={SelectionCaptureDiagnostics.Text(normalizedText)} bounds={FormatRectangle(line.ScreenBounds)} confidence={line.Confidence:F1}");
        return new PointTextCaptureResult(
            normalizedText,
            CombineStatus("来自 OCR", ocrResult.StatusMessage));
    }

    private static string? CombineStatus(params string?[] statuses)
    {
        string[] parts = statuses
            .Where(status => !string.IsNullOrWhiteSpace(status))
            .Select(status => status!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return parts.Length == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private static string FormatRectangle(Rectangle rectangle)
    {
        return $"{rectangle.Left},{rectangle.Top},{rectangle.Width},{rectangle.Height}";
    }
}
