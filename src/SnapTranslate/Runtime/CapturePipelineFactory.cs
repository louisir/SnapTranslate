using SnapTranslate.Configuration;
using SnapTranslate.Services;

namespace SnapTranslate.Runtime;

internal static class CapturePipelineFactory
{
    public static IOcrEngine CreateOcrEngine(AppOptions options)
    {
        return new FallbackOcrEngine(
            new PaddleOcrProcessEngine(options),
            new TesseractLibraryOcrEngine(options),
            new TesseractCliOcrEngine(options));
    }

    public static IPointTextCaptureEngine CreatePointTextCaptureEngine(AppOptions options)
    {
        ScreenCaptureService captureService = new(options);
        return new FallbackPointTextCaptureEngine(
            new UiAutomationPointTextCaptureEngine(),
            new OcrPointTextCaptureEngine(captureService, CreateHoverOcrEngine(options)));
    }

    internal static IOcrEngine CreateHoverOcrEngine(AppOptions options)
    {
        var local = new TesseractLibraryOcrEngine(options);
        if (options.HoverEnabled)
        {
            // Loading the model in the background does not acquire screen pixels.
            _ = local.WarmUpAsync();
        }
        // Both pipelines use the same lazy runner resolution. Never probe
        // interpreter paths or load external runtimes on the UI thread.
        return new FallbackOcrEngine(
            local,
            new PaddleOcrProcessEngine(options),
            new TesseractCliOcrEngine(options));
    }
}
