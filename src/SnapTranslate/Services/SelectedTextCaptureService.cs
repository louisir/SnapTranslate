using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using Point = System.Drawing.Point;

namespace SnapTranslate.Services;

public sealed class SelectedTextCaptureService
{
    internal const int MaxNativeSelectionLength = 12000;
    private static readonly SemaphoreSlim NativeReadSlots = new(2, 2);
    private static readonly int[] NativeRetryDelays = [30, 65, 120];
    private const int MaxScintillaParentDepth = 5;
    private const int ScintillaClassNameCapacity = 128;
    private const int MaxAutomationParentDepth = 6;
    private const uint GaRoot = 2;
    private const uint SciGetCharAt = 2007;
    private const uint SciGetCodePage = 2137;
    private const uint SciGetSelectionStart = 2143;
    private const uint SciGetSelectionEnd = 2145;

    internal sealed class SelectionTooLongException() :
        Exception($"所选文字超过 {MaxNativeSelectionLength} 个字符，请缩小选区或分段翻译。");

    public Task<string?> TryCaptureAtAsync(Point point, CancellationToken cancellationToken)
    {
        return TryCaptureAtAsync(point, cancellationToken, null);
    }

    public async Task<string?> TryCaptureAtAsync(Point point, CancellationToken cancellationToken, Point? dragStart)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Mouse capture belongs to the control where the drag started. Releasing
        // over the next pane must not translate that pane's previous selection.
        Point origin = dragStart ?? point;
        NativePoint location = new() { X = origin.X, Y = origin.Y };
        IntPtr? target = null;
        bool readable = true;
        return await ProbeAsync(Read, () =>
        {
            target ??= WindowFromPoint(location);
            return readable && IsCurrentTarget(target.Value, location);
        }, cancellationToken).ConfigureAwait(false);

        string? Read(CancellationToken token)
        {
            // Inspect the hit and its ancestors first, including for editors
            // with a native Scintilla window. An uncertain check is terminal.
            readable = false;
            try
            {
                var element = AutomationElement.FromPoint(new WpfPoint(origin.X, origin.Y));
                if (element is null)
                {
                    return null;
                }

                var candidates = UiAutomationPointTextCaptureEngine.GetReadableElements(
                    element, MaxAutomationParentDepth, token);
                token.ThrowIfCancellationRequested();
                if (candidates.Length == 0 || target is not { } handle || !IsCurrentTarget(handle, location))
                {
                    return null;
                }

                readable = true;
                IntPtr root = GetAncestor(handle, GaRoot);
                IntPtr window = handle;
                for (int depth = 0; window != IntPtr.Zero && depth < MaxScintillaParentDepth; depth++)
                {
                    token.ThrowIfCancellationRequested();
                    if (IsScintillaWindow(window))
                    {
                        string? selection = TryReadExactScintillaSelection(window, root, token);
                        SelectionCaptureDiagnostics.Write($"direct.scintilla {SelectionCaptureDiagnostics.Text(selection)}");
                        return selection;
                    }

                    if (window == root)
                    {
                        break;
                    }
                    window = GetParent(window);
                }

                string? text = TryCaptureAutomationSelectedText(element, candidates, origin, point, token);
                SelectionCaptureDiagnostics.Write($"direct.uia {SelectionCaptureDiagnostics.Text(text)}");
                return text;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or SelectionTooLongException))
            {
                readable = false;
                return null;
            }
        }
    }

    internal static async Task<string?> ProbeAsync(
        Func<CancellationToken, string?> read, Func<bool> targetIsCurrent, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(900);
        CancellationToken token = deadline.Token;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (!NativeReadSlots.Wait(0))
                {
                    return null;
                }

                // UI Automation providers can hang inside a synchronous COM
                // call. A cancelled request releases its caller immediately,
                // but the worker keeps a slot until the provider really returns.
                var worker = Task.Run(() =>
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        if (!targetIsCurrent())
                        {
                            return (Current: false, Text: (string?)null);
                        }

                        token.ThrowIfCancellationRequested();
                        string? text = read(token);
                        token.ThrowIfCancellationRequested();
                        return (Current: targetIsCurrent(), Text: text);
                    }
                    finally
                    {
                        NativeReadSlots.Release();
                    }
                });
                var (current, text) = await worker.WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!current)
                {
                    return null;
                }
                if (!string.IsNullOrWhiteSpace(text) || attempt == NativeRetryDelays.Length)
                {
                    return text;
                }

                await Task.Delay(NativeRetryDelays[attempt], token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static string NormalizeSelection(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Native selection is authoritative. Keep line breaks, hyphenation,
        // CJK punctuation and whitespace between words, unlike OCR cleanup.
        StringBuilder result = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsSurrogate(c))
            {
                if (!char.IsSurrogatePair(text, i))
                {
                    return string.Empty;
                }
                result.Append(c).Append(text[++i]);
                continue;
            }
            if (c is '\u200B' or '\uFEFF' || (char.IsControl(c) && c is not ('\t' or '\n' or '\r' or '\u0085')))
            {
                continue;
            }
            result.Append(c == '\u00A0' ? ' ' : c);
        }

        return result.ToString().Trim().ReplaceLineEndings(Environment.NewLine);
    }

    private static bool IsCurrentTarget(IntPtr target, NativePoint location)
    {
        IntPtr foreground = GetForegroundWindow();
        if (target == IntPtr.Zero || foreground == IntPtr.Zero ||
            WindowFromPoint(location) != target || GetAncestor(target, GaRoot) != foreground)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(target, out uint processId);
        return processId != 0 && processId != Environment.ProcessId;
    }

    private static string? TryCaptureAutomationSelectedText(
        AutomationElement element, AutomationElement[] candidates, Point origin, Point release, CancellationToken token)
    {
        foreach (AutomationElement candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!candidate.TryGetCurrentPattern(TextPattern.Pattern, out object patternObject) ||
                patternObject is not TextPattern textPattern)
            {
                continue;
            }

            foreach (TextPatternRange range in textPattern.GetSelection())
            {
                token.ThrowIfCancellationRequested();
                if (range.CompareEndpoints(TextPatternRangeEndpoint.Start, range, TextPatternRangeEndpoint.End) == 0)
                {
                    continue;
                }

                WpfRect[] boxes;
                try
                {
                    boxes = range.GetBoundingRectangles();
                }
                catch (NotSupportedException)
                {
                    boxes = [];
                }

                // An editor can retain a selection after the user drags a
                // scrollbar or another paragraph. Focus alone is not a hit.
                if (!MatchesGesture(boxes, origin, release,
                    boxes.Length == 0 && candidate == element && candidate.Current.HasKeyboardFocus))
                {
                    continue;
                }

                token.ThrowIfCancellationRequested();
                string? text = ValidateSelection(range.GetText(MaxNativeSelectionLength + 1));
                if (text is not null)
                {
                    return text;
                }
            }
        }

        return null;
    }

    internal static bool MatchesGesture(WpfRect[] boxes, Point start, Point end, bool focusedDirectHit)
    {
        if (boxes.Length == 0)
        {
            return focusedDirectHit;
        }
        foreach (WpfRect box in boxes)
        {
            if (box.IsEmpty || box.Width <= 0 || box.Height <= 0 ||
                !double.IsFinite(box.Right) || !double.IsFinite(box.Bottom))
            {
                continue;
            }
            // Allow for a trailing space and slight vertical drift, without
            // reaching the next line in a densely spaced text editor.
            WpfRect hitArea = WpfRect.Inflate(box, Math.Clamp(box.Height * 0.65, 5, 20),
                Math.Clamp(box.Height * 0.25, 2, 8));
            if (hitArea.Contains(start.X, start.Y) || hitArea.Contains(end.X, end.Y))
            {
                return true;
            }
        }
        return false;
    }

    internal static string? ValidateSelection(string text)
    {
        if (text.Length > MaxNativeSelectionLength)
        {
            throw new SelectionTooLongException();
        }
        string normalized = NormalizeSelection(text);
        return normalized.EnumerateRunes().Any(Rune.IsLetterOrDigit) ? normalized : null;
    }

    private static string? TryReadExactScintillaSelection(IntPtr window, IntPtr root, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long start = ReadScintillaValue(window, SciGetSelectionStart);
        cancellationToken.ThrowIfCancellationRequested();
        long end = ReadScintillaValue(window, SciGetSelectionEnd);
        if (start < 0 || end <= start)
        {
            return null;
        }
        if (end - start > MaxNativeSelectionLength * 4L)
        {
            throw new SelectionTooLongException();
        }

        // Read the exact selected bytes only. Never allocate a remote buffer
        // or copy text surrounding the selection. Check for a change of focus
        // during long reads as well as for selection changes at the end.
        byte[] buffer = new byte[checked((int)(end - start))];
        for (int i = 0; i < buffer.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((i & 127) == 0 && GetForegroundWindow() != root)
            {
                return null;
            }
            buffer[i] = (byte)(ReadScintillaValue(window, SciGetCharAt, start + i) & 0xff);
        }

        cancellationToken.ThrowIfCancellationRequested();
        int codePage = checked((int)ReadScintillaValue(window, SciGetCodePage));
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadScintillaValue(window, SciGetSelectionStart) != start ||
            ReadScintillaValue(window, SciGetSelectionEnd) != end)
        {
            return null;
        }
        return ValidateSelection(DecodeScintillaText(buffer, buffer.Length, codePage));
    }

    internal static string DecodeScintillaText(byte[] buffer, int length, int codePage)
    {
        if (length <= 0 || length > buffer.Length)
        {
            return string.Empty;
        }
        try
        {
            // The code page belongs to the editor. Guessing an alternate one
            // can turn an incomplete multi-byte character into plausible text.
            Encoding? encoding = codePage switch
            {
                65001 => new UTF8Encoding(false, true),
                1200 => new UnicodeEncoding(false, false, true),
                1201 => new UnicodeEncoding(true, false, true),
                _ => CodePagesEncodingProvider.Instance.GetEncoding(
                    codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            };
            string? text = encoding?.GetString(buffer, 0, length);
            return text is null || text.Contains('\0') ? string.Empty : text;
        }
        catch (ArgumentException)
        {
            // Unknown code page, invalid byte sequence or partial character.
            return string.Empty;
        }
    }

    private static long ReadScintillaValue(IntPtr window, uint message, long position = 0)
    {
        const uint SmtoAbortIfHung = 0x0002;
        const uint SmtoErrorOnExit = 0x0020;
        if (SendMessageTimeout(window, message, new IntPtr(position), IntPtr.Zero,
                SmtoAbortIfHung | SmtoErrorOnExit, 150, out IntPtr result) == IntPtr.Zero)
        {
            throw new TimeoutException();
        }

        return result.ToInt64();
    }

    private static bool IsScintillaWindow(IntPtr window)
    {
        string className = GetWindowClassName(window);
        return className.Equals("Scintilla", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetWindowClassName(IntPtr window)
    {
        StringBuilder className = new(ScintillaClassNameCapacity);
        int length = GetClassName(window, className, className.Capacity);
        return length > 0 ? className.ToString() : string.Empty;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
