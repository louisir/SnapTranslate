using SelectionMode = SnapTranslate.Configuration.SelectionMode;
using System.Drawing;

namespace SnapTranslate.Runtime;

internal sealed record ScreenText(string Text, Point Anchor, Rectangle? Bounds, string? Source);

/// <summary>One mouse selection or browser selection. No translation until the chosen gesture is complete.</summary>
internal sealed class SelectionSession(SelectionMode mode, Point point, long startedAt, IntPtr foreground,
    Point? dragStart = null, bool browser = false)
{
    internal const int NativeDelayMs = 60;
    private const int BrowserPriorityMs = 115;
    private const int LifetimeMs = 8000;
    private readonly DoubleCtrlGesture _gesture = new();
    private bool _confirmed = mode == SelectionMode.Automatic;
    private bool _reading;

    public Point Point { get; } = point;
    public Point? DragStart { get; } = dragStart;
    public int DomWaitRemaining(long now) =>
        browser ? (int)Math.Clamp(BrowserPriorityMs - (now - startedAt), 0, BrowserPriorityMs) : 0;
    public ScreenText? Content { get; set; }
    public bool NeedsIcon => mode == SelectionMode.Icon && Content is not null;
    public bool Ready => Content is not null && _confirmed;
    public bool IsExpired(long now) => now - startedAt >= LifetimeMs;
    public bool IsValid(long now, IntPtr activeWindow) =>
        foreground != IntPtr.Zero && foreground == activeWindow && !IsExpired(now);

    public bool TryStartNativeRead(long now)
    {
        if (_reading || Content is not null || mode == SelectionMode.Disabled ||
            now - startedAt < NativeDelayMs || IsExpired(now))
        {
            return false;
        }

        _reading = true;
        return true;
    }

    public void ClickIcon()
    {
        if (NeedsIcon)
        {
            _confirmed = true;
        }
    }

    public void ObserveCtrl(long now, bool ctrl, bool otherModifier, uint lastInputTime)
    {
        if (mode == SelectionMode.DoubleCtrl && _gesture.Update(now, ctrl, otherModifier, lastInputTime))
        {
            _confirmed = true;
        }
    }
}

internal sealed class DoubleCtrlGesture
{
    private const int MaxPressMs = 350;
    private const int MaxGapMs = 450;
    private bool _down;
    private bool _interrupted;
    private long _pressedAt;
    private long? _firstRelease;
    private uint _lastInput;

    public bool Update(long now, bool ctrl, bool otherModifier, uint lastInputTime)
    {
        // While the key state is unchanged, additional input means a chord or
        // intervening action. We need only the timestamp, never the typed keys.
        bool changed = ctrl != _down;
        if (otherModifier || (!changed && lastInputTime != _lastInput))
        {
            _firstRelease = null;
            _interrupted = true;
        }
        _lastInput = lastInputTime;
        if (!changed)
        {
            return false;
        }

        _down = ctrl;
        if (ctrl)
        {
            _pressedAt = now;
            _interrupted = otherModifier;
            return false;
        }

        if (_interrupted || now - _pressedAt > MaxPressMs)
        {
            _firstRelease = null;
            return false;
        }

        if (_firstRelease is long first && _pressedAt - first <= MaxGapMs)
        {
            _firstRelease = null;
            return true;
        }

        _firstRelease = now;
        return false;
    }
}
