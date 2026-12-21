using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SnapTranslate.Services;

public sealed class FallbackOcrEngine : IOcrEngine, IDisposable
{
    private readonly IOcrEngine[] _engines;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _shutdownToken;
    private int _disposed;

    public FallbackOcrEngine(params IOcrEngine[] engines)
    {
        _engines = engines;
        _shutdownToken = _shutdown.Token;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _shutdown.Cancel();
        _shutdown.Dispose();
        foreach (IDisposable engine in _engines.OfType<IDisposable>())
        {
            engine.Dispose();
        }
    }

    public async Task<OcrResult> RecognizeAsync(CaptureRegion capture, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken, cancellationToken);
        cancellationToken = linked.Token;
        try
        {
            if (await Task.Run(() => ScreenCaptureService.IsUniform(capture.Bitmap, cancellationToken),
                cancellationToken).ConfigureAwait(false))
            {
                return new OcrResult([]);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new OcrResult([]);
        }

        List<string> errors = [];
        foreach (IOcrEngine engine in _engines)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new OcrResult(Array.Empty<OcrTextLine>());
            }

            OcrResult result = await engine.RecognizeAsync(capture, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return new OcrResult([]);
            }
            if (result.Lines.Any(line => (line.Confidence >= 20 || line.Tokens?.Any(token => token.Confidence >= 20) == true)
                                         && TextSanitizer.IsUsefulForTranslation(line.Text)))
            {
                return result;
            }

            if (!string.IsNullOrWhiteSpace(result.StatusMessage))
            {
                errors.Add(result.StatusMessage);
            }
        }

        string? status = errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
        return new OcrResult(Array.Empty<OcrTextLine>(), status);
    }
}
