using System.Drawing;

namespace SnapTranslate.Runtime;

public sealed record BrowserSelectionReceivedEventArgs(
    string Text, Point ScreenPoint, Rectangle? SelectionBounds, long? CapturedAt = null, bool TooLong = false)
{
    internal bool IsCurrent(long now, long lastInteraction) => CapturedAt is long stamp && stamp > 0 &&
        stamp >= lastInteraction && stamp >= now - 1000 && stamp <= now + 100;

    // Allow a backwards adjustment of the system clock without permanently
    // suppressing new gestures. Equal timestamps are replays of the same event.
    internal bool IsNewer(long now, long lastDelivered) =>
        IsCurrent(now, 0) && (lastDelivered > now + 100 || CapturedAt > lastDelivered);
}
