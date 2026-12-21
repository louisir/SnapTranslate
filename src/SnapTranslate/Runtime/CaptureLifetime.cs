namespace SnapTranslate.Runtime;

internal enum CaptureKind { Hover, Selection, Region, Clipboard }

// Each operation owns its cancellation source. Only the latest may finish the
// current operation, even when an old OCR process takes time to stop.
internal sealed class CaptureLifetime
{
    private CancellationTokenSource? _current;

    public int Generation { get; private set; }
    public CaptureKind? Active { get; private set; }

    public CancellationTokenSource Begin(CaptureKind kind)
    {
        Cancel();
        Active = kind;
        return _current = new CancellationTokenSource();
    }

    public void Cancel()
    {
        Generation++;
        CancellationTokenSource? previous = _current;
        _current = null;
        Active = null;
        previous?.Cancel();
    }

    public bool Complete(CancellationTokenSource request)
    {
        if (!ReferenceEquals(_current, request))
        {
            return false;
        }

        _current = null;
        Active = null;
        return true;
    }
}
