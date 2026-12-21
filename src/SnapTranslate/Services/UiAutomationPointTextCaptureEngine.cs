using System.Drawing;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace SnapTranslate.Services;

public sealed class UiAutomationPointTextCaptureEngine : IPointTextCaptureEngine
{
    private const int MaxElementTextLength = 160;
    private const int MaxParentDepth = 5;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly SemaphoreSlim Probes = new(2, 2);
    private static readonly PointTextCaptureResult Suppressed = new(null, SuppressFallback: true);

    public Task<PointTextCaptureResult> CaptureAsync(Point screenPoint, CancellationToken cancellationToken)
        => ProbeAsync(token => Capture(screenPoint, token), cancellationToken);

    // Abandoning the wait cannot interrupt an in-progress call to another
    // process's accessibility provider. Hold its slot until the worker actually
    // exits, including across settings reloads, and do not screenshot on timeout.
    private static async Task<PointTextCaptureResult> ProbeAsync(
        Func<CancellationToken, PointTextCaptureResult> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Probes.Wait(0))
        {
            return Suppressed;
        }

        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ProbeTimeout);
        CancellationToken token = budget.Token;
        Task<PointTextCaptureResult> work = Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return read(token);
            }
            catch (Exception)
            {
                // We cannot tell if an unresponsive or inaccessible element is a password field.
                return Suppressed;
            }
            finally
            {
                Probes.Release();
            }
        });

        try
        {
            PointTextCaptureResult result = await work.WaitAsync(token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return token.IsCancellationRequested ? Suppressed : result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Suppressed;
        }
    }

    private static PointTextCaptureResult Capture(Point point, CancellationToken token)
    {
        AutomationElement? element = AutomationElement.FromPoint(new WpfPoint(point.X, point.Y));
        if (element is null)
        {
            return Suppressed;
        }

        AutomationElement[] candidates = GetReadableElements(element, MaxParentDepth, token);
        if (candidates.Length == 0)
        {
            return Suppressed;
        }

        // RangeFromPoint can snap to a word on another row even on whitespace.
        // In that case the enclosing document name is not a substitute for the word.
        bool hasTextPattern = false;
        foreach (AutomationElement candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!candidate.TryGetCurrentPattern(TextPattern.Pattern, out object pattern) || pattern is not TextPattern provider)
            {
                continue;
            }

            hasTextPattern = true;
            try
            {
                TextPatternRange range = provider.RangeFromPoint(new WpfPoint(point.X, point.Y));
                range.ExpandToEnclosingUnit(TextUnit.Word);
                WpfRect[] rectangles = range.GetBoundingRectangles();
                if (rectangles.Length != 1)
                {
                    continue;
                }

                Rectangle bounds = ToRectangle(rectangles[0]);
                if (TextTokenSelector.HitDistanceSquared(point, bounds) == int.MaxValue)
                {
                    continue;
                }

                token.ThrowIfCancellationRequested();
                string? text = ReadWord(range.GetText(MaxElementTextLength + 1), bounds, point);
                if (text is not null)
                {
                    if (text.Length == 1 && TextTokenSelector.IsHan(text[0]))
                    {
                        text = ExpandHanWord(range, text, token);
                    }
                    return Hit("textpattern", text, bounds);
                }
            }
            catch (InvalidOperationException)
            {
                // Some providers advertise TextPattern but cannot map this point.
            }
            catch (NotSupportedException)
            {
                // Continue with an enclosing provider if the inner one lacks word units.
            }
        }

        foreach (AutomationElement candidate in candidates.Take(2))
        {
            token.ThrowIfCancellationRequested();
            Rectangle bounds = ToRectangle(candidate.Current.BoundingRectangle);
            if (!bounds.Contains(point) || bounds.Height > 96)
            {
                continue;
            }

            ControlType type = candidate.Current.ControlType;
            if (!CanReadLabel(type) ||
                (hasTextPattern && (type == ControlType.Edit || !ReferenceEquals(element, candidate))))
            {
                continue;
            }

            // An edit control's Name is often its associated form label.
            string raw = type == ControlType.Edit
                ? candidate.TryGetCurrentPattern(ValuePattern.Pattern, out object value) && value is ValuePattern edit
                    ? edit.Current.Value
                    : string.Empty
                : candidate.Current.Name;
            string? text = ReadWord(raw, bounds, point);
            if (text is not null)
            {
                return Hit("element", text, bounds);
            }
        }
        return new PointTextCaptureResult(null);
    }

    private static string ExpandHanWord(TextPatternRange word, string original, CancellationToken token)
    {
        // Some providers implement Word as a single Han character. Use the
        // provider's range endpoints, not a guessed pixel width, to locate it.
        try
        {
            token.ThrowIfCancellationRequested();
            TextPatternRange line = word.Clone();
            line.ExpandToEnclosingUnit(TextUnit.Line);
            string text = line.GetText(MaxElementTextLength + 1);
            if (text.Length <= 1 || text.Length > MaxElementTextLength)
            {
                return original;
            }
            token.ThrowIfCancellationRequested();
            line.MoveEndpointByRange(TextPatternRangeEndpoint.End, word, TextPatternRangeEndpoint.Start);
            int offset = line.GetText(MaxElementTextLength + 1).Length;
            return HanWordAt(text, offset, original);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return original;
        }
    }

    private static string HanWordAt(string text, int offset, string original)
    {
        if (offset >= text.Length || text[offset] != original[0])
        {
            return original;
        }
        int first = offset;
        int last = offset + 1;
        while (first > 0 && TextTokenSelector.IsHan(text[first - 1]))
        {
            first--;
        }
        while (last < text.Length && TextTokenSelector.IsHan(text[last]))
        {
            last++;
        }
        string run = text[first..last];
        (int start, int end) = TextTokenSelector.HanSpan(run, offset - first);
        return run[start..end];
    }

    private static bool CanReadLabel(ControlType type)
        => type == ControlType.Text || type == ControlType.Edit || type == ControlType.Button ||
           type == ControlType.Hyperlink || type == ControlType.MenuItem || type == ControlType.ListItem ||
           type == ControlType.TabItem || type == ControlType.DataItem || type == ControlType.CheckBox ||
           type == ControlType.RadioButton;

    private static string? ReadWord(string raw, Rectangle bounds, Point point)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxElementTextLength ||
            bounds.Width > Math.Max(140, (raw.Length + 1) * bounds.Height))
        {
            return null;
        }
        // Preserve spaces for geometry. Normalize only after selecting the token.
        raw = raw.TrimEnd('\r', '\n');
        if (raw.AsSpan().ContainsAny('\r', '\n'))
        {
            return null;
        }

        OcrTextLine? word = TextTokenSelector.SelectNearestToken(new OcrTextLine(raw, bounds, 100), point, 8);
        if (word is null)
        {
            return null;
        }
        string normalized = TextSanitizer.NormalizeForTranslation(word.Text);
        return TextSanitizer.IsUsefulForTranslation(normalized) ? normalized : null;
    }

    private static PointTextCaptureResult Hit(string kind, string text, Rectangle bounds)
    {
        SelectionCaptureDiagnostics.Write(
            $"point.uia.{kind} text={SelectionCaptureDiagnostics.Text(text)} bounds={bounds.Left},{bounds.Top},{bounds.Width},{bounds.Height}");
        return new PointTextCaptureResult(text, "来自 UI Automation");
    }

    internal static AutomationElement[] GetReadableElements(
        AutomationElement element, int maxDepth = MaxParentDepth, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int processId = element.Current.ProcessId;
        if (processId <= 0 || processId == Environment.ProcessId)
        {
            return [];
        }
        // A hit can be a child of a password editor. Inspect its ancestors
        // before requesting any text pattern, name or value.
        List<AutomationElement> elements = new(maxDepth);
        AutomationElement? current = element;
        for (int depth = 0; current is not null && depth < maxDepth; depth++)
        {
            token.ThrowIfCancellationRequested();
            object password = current.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, ignoreDefaultValue: true);
            if (password is not false)
            {
                // Many static labels have no IsPassword property. Unknown
                // status on a potential input field must block both text
                // retrieval and the screenshot fallback.
                if (password != AutomationElement.NotSupported)
                {
                    return [];
                }
                ControlType type = current.Current.ControlType;
                if (type is null || type == ControlType.Edit || type == ControlType.ComboBox ||
                    type == ControlType.Spinner || (type == ControlType.Custom &&
                    current.GetCurrentPropertyValue(AutomationElement.IsValuePatternAvailableProperty) is true))
                {
                    return [];
                }
            }
            elements.Add(current);
            if (depth + 1 < maxDepth)
            {
                current = TreeWalker.ControlViewWalker.GetParent(current);
            }
        }
        return elements.ToArray();
    }

    private static Rectangle ToRectangle(WpfRect rect)
    {
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0 ||
            !double.IsFinite(rect.Left) || !double.IsFinite(rect.Top) ||
            !double.IsFinite(rect.Right) || !double.IsFinite(rect.Bottom) ||
            rect.Left < int.MinValue || rect.Top < int.MinValue ||
            rect.Right > int.MaxValue || rect.Bottom > int.MaxValue)
        {
            return Rectangle.Empty;
        }

        return Rectangle.FromLTRB((int)Math.Floor(rect.Left), (int)Math.Floor(rect.Top),
            (int)Math.Ceiling(rect.Right), (int)Math.Ceiling(rect.Bottom));
    }
}
