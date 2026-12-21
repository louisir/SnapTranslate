using System.Drawing;

namespace SnapTranslate.Runtime;

internal static class HoverTiming
{
    public const int CardCrossingMs = 105;

    // Compare against the original anchor, so small movements cannot drift
    // across a word boundary without eventually triggering a fresh lookup.
    public static bool HasMoved(Point point, Point anchor) =>
        Math.Abs(point.X - anchor.X) > 2 || Math.Abs(point.Y - anchor.Y) > 2;

    public static bool KeepResult(CaptureKind? kind, long now, long protectedUntil, long lastMovementAt) =>
        now < protectedUntil ||
        (kind == CaptureKind.Hover && now - lastMovementAt < CardCrossingMs);
}
