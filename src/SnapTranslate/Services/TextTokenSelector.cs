using System.Drawing;
using System.Text.RegularExpressions;

namespace SnapTranslate.Services;

public static partial class TextTokenSelector
{
    // Keep CJK runs separate from touching Latin text and version numbers. Only
    // internal punctuation belongs to a word, except for .NET-style names and C++/C#.
    private const string Cjk = @"\u2E80-\u2FDF\u3040-\u30FF\u3400-\u4DBF\u4E00-\u9FFF\uAC00-\uD7AF\uF900-\uFAFF";
    private const string Letter = @"[\p{L}\p{N}\p{M}_-[" + Cjk + "]]";
    [GeneratedRegex("[" + Cjk + @"]+|(?:\.(?=\p{Lu}))?" + Letter + @"+(?:[.@'’+-]" + Letter + @"+)*(?:\+\+?|#)?",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    public static OcrTextLine? SelectNearestToken(OcrTextLine line, Point screenPoint, int maxDistance)
    {
        Rectangle bounds = line.ScreenBounds;
        if (HitDistanceSquared(screenPoint, bounds, maxDistance) == int.MaxValue)
        {
            return null;
        }

        ReadOnlySpan<char> text = line.Text;
        if (text.ContainsAny('\r', '\n'))
        {
            // A single rectangle cannot locate a token across multiple rows.
            return null;
        }
        int totalWidth = 0;
        int consumed = 0;
        int offset = 0;
        int nearest = int.MaxValue;
        OcrTextLine? best = null;
        foreach (ValueMatch match in TokenRegex().EnumerateMatches(text))
        {
            if (match.Length == text.Length)
            {
                return RefineWord(line, screenPoint);
            }

            if (totalWidth == 0)
            {
                totalWidth = Width(text);
            }
            consumed += Width(text[offset..match.Index]);
            int left = bounds.Left + (int)Math.Round(bounds.Width * (consumed / (double)totalWidth));
            consumed += Width(text.Slice(match.Index, match.Length));
            int right = bounds.Left + (int)Math.Round(bounds.Width * (consumed / (double)totalWidth));
            offset = match.Index + match.Length;
            Rectangle tokenBounds = Rectangle.FromLTRB(left, bounds.Top, right, bounds.Bottom);
            int distance = HitDistanceSquared(screenPoint, tokenBounds, maxDistance);
            if (distance < nearest)
            {
                string token = line.Text.Substring(match.Index, match.Length);
                if (!TextSanitizer.IsUsefulForTranslation(token))
                {
                    continue;
                }

                best = new OcrTextLine(token, tokenBounds, line.Confidence);
                nearest = distance;
            }
        }

        return best is null ? null : RefineWord(best, screenPoint);
    }

    public static string SelectNearestTokenText(string text, Rectangle bounds, Point screenPoint, int maxDistance)
        => SelectNearestToken(new OcrTextLine(text, bounds, 100), screenPoint, maxDistance)?.Text ?? string.Empty;

    public static bool HasMultipleTokens(string text) => TokenRegex().Count(text) > 1;

    // Never bridge a large inter-column or inter-line gap. A small tolerance
    // proportional to the glyph height accounts for whitespace around the ink.
    internal static int HitDistanceSquared(Point point, Rectangle bounds, int maxDistance = 8)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return int.MaxValue;
        }
        int dx = Math.Max(0, Math.Max(bounds.Left - point.X, point.X - bounds.Right + 1));
        int dy = Math.Max(0, Math.Max(bounds.Top - point.Y, point.Y - bounds.Bottom + 1));
        if (dx > Math.Min(maxDistance, Math.Clamp(bounds.Height / 3, 2, 8)) ||
            dy > Math.Min(maxDistance, Math.Clamp(bounds.Height / 6, 2, 6)))
        {
            return int.MaxValue;
        }

        return dx * dx + dy * dy;
    }

    internal static bool IsHan(char c) => c is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF';

    internal static (int Start, int End) HanSpan(string text, int index)
    {
        if (text.Length > 6 && HanWordBoundary.TryFind(text, index, out int start, out int end))
        {
            return (start, end);
        }
        return (0, text.Length);
    }

    private static OcrTextLine? RefineWord(OcrTextLine word, Point point)
    {
        if (!TextSanitizer.IsUsefulForTranslation(word.Text))
        {
            return null;
        }
        if (word.Text.Length <= 6 || !IsHan(word.Text[0]))
        {
            return word;
        }

        // Keep compact labels intact, but ask Windows to segment longer Chinese
        // sentences locally. Full-width Han glyph boxes are approximately uniform.
        Rectangle bounds = word.ScreenBounds;
        int index = Math.Clamp((int)((long)(point.X - bounds.Left) * word.Text.Length / bounds.Width), 0, word.Text.Length - 1);
        (int start, int end) = HanSpan(word.Text, index);
        if (start == 0 && end == word.Text.Length)
        {
            return word;
        }
        return new OcrTextLine(word.Text[start..end], Rectangle.FromLTRB(
            bounds.Left + start * bounds.Width / word.Text.Length, bounds.Top,
            bounds.Left + end * bounds.Width / word.Text.Length, bounds.Bottom), word.Confidence);
    }

    // Only used where no individual word boxes were supplied. Approximate the
    // varying advances of UI fonts, including narrow spaces and full-width Han.
    private static int Width(ReadOnlySpan<char> text)
    {
        int width = 0;
        foreach (char c in text)
        {
            width += c switch
            {
                >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7AF' or >= '\uF900' and <= '\uFF60' => 18,
                'i' or 'l' or 'I' or '!' or '|' or '.' or ',' or '\'' or '’' or ':' or ';' => 6,
                ' ' or '\u00A0' => 8,
                'W' or 'M' or 'w' or 'm' or '@' => 13,
                >= 'A' and <= 'Z' => 12,
                _ => 10
            };
        }
        return width;
    }
}
