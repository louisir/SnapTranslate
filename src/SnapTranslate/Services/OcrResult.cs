using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace SnapTranslate.Services;

public sealed class OcrResult
{
    private const int MaxTokenDistance = 8;
    private const double MinConfidence = 20.0;
    private const double MinIsolatedCharacterConfidence = 95.0;

    public OcrResult(IReadOnlyList<OcrTextLine> lines, string? statusMessage = null)
    {
        Lines = lines;
        StatusMessage = statusMessage;
    }

    public IReadOnlyList<OcrTextLine> Lines { get; }
    public string? StatusMessage { get; }

    // Without surrounding text Tesseract can mistake punctuation for a single
    // letter. Keep highly confident one-character rows instead of dropping all.
    internal static bool IsUsefulTesseractLine(OcrTextLine line) =>
        TextSanitizer.IsUsefulForTranslation(line.Text) &&
        (line.Text.Length > 1 || line.Confidence >= MinIsolatedCharacterConfidence);

    public string GetRegionText()
    {
        // Paddle may return multiple boxes on one visual line. Allow slight vertical
        // shifts, then read those fragments from left to right before normalizing.
        List<string> rows = new();
        List<OcrTextLine> fragments = new();
        foreach (OcrTextLine line in Lines
                     .Where(line => line.Confidence >= MinConfidence && !string.IsNullOrWhiteSpace(line.Text))
                     .OrderBy(line => line.ScreenBounds.Top))
        {
            if (fragments.Count > 0 && !IsSameRow(fragments[0].ScreenBounds, line.ScreenBounds))
            {
                FlushRow();
            }

            fragments.Add(line);
        }

        FlushRow();
        return string.Join(Environment.NewLine, rows);

        void FlushRow()
        {
            string row = string.Join(" ", fragments.OrderBy(fragment => fragment.ScreenBounds.Left)
                .Select(fragment => fragment.Text));
            foreach (string part in row.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string text = TextSanitizer.NormalizeForTranslation(part);
                if (TextSanitizer.IsUsefulForTranslation(text))
                {
                    rows.Add(text);
                }
            }

            fragments.Clear();
        }

        static bool IsSameRow(Rectangle first, Rectangle next)
        {
            int overlap = Math.Min(first.Bottom, next.Bottom) - Math.Max(first.Top, next.Top);
            return overlap > 0 && overlap * 2 >= Math.Min(first.Height, next.Height);
        }
    }

    public OcrTextLine? FindNearestText(Point screenPoint) => FindHit(screenPoint).Word;

    public OcrTextLine? FindNearestLine(Point screenPoint) => FindHit(screenPoint).Line;

    private (OcrTextLine? Line, OcrTextLine? Word) FindHit(Point point)
    {
        OcrTextLine? bestLine = null;
        OcrTextLine? bestWord = null;
        int bestDistance = int.MaxValue;
        // A weak glyph or punctuation under the pointer is still evidence of
        // where the user pointed. Do not borrow a stronger neighbour or a
        // guessed token from an overlapping row when the real box is rejected.
        bool onWordBox = Lines.Any(line => line.ScreenBounds.Contains(point) &&
            line.Tokens?.Any(token => token.ScreenBounds.Contains(point)) == true);
        foreach (OcrTextLine line in Lines)
        {
            if (TextTokenSelector.HitDistanceSquared(point, line.ScreenBounds) == int.MaxValue)
            {
                continue;
            }

            // A row rectangle can span a blank gutter or overlap another row.
            // When real boxes exist, never replace a miss with a guessed word.
            if (line.Tokens is { Count: > 0 } tokens)
            {
                for (int i = 0; i < tokens.Count; i++)
                {
                    Rectangle box = tokens[i].ScreenBounds;
                    if (onWordBox ? box.Contains(point) : TextTokenSelector.HitDistanceSquared(point, box) != int.MaxValue)
                    {
                        Consider(line, CoalesceHan(tokens, i));
                    }
                }
            }
            else if (!onWordBox)
            {
                Consider(line, line);
            }
        }
        return (bestLine, bestWord);

        void Consider(OcrTextLine line, OcrTextLine candidate)
        {
            if (!double.IsFinite(candidate.Confidence) || candidate.Confidence < MinConfidence)
            {
                return;
            }

            OcrTextLine? word = TextTokenSelector.SelectNearestToken(candidate, point, MaxTokenDistance);
            if (word is null)
            {
                return;
            }

            int distance = TextTokenSelector.HitDistanceSquared(point, word.ScreenBounds);
            if (distance < bestDistance || (distance == bestDistance && word.Confidence > bestWord?.Confidence))
            {
                bestDistance = distance;
                bestLine = line;
                bestWord = word;
            }
        }
    }

    // Tesseract often returns one box per Han character. Join only consecutive
    // glyphs on the same baseline, respecting column gaps and weak detections.
    private static OcrTextLine CoalesceHan(IReadOnlyList<OcrTextLine> tokens, int index)
    {
        OcrTextLine token = tokens[index];
        if (!IsHanGlyph(token))
        {
            return token;
        }
        int first = index;
        int last = index;
        while (first > 0 && IsHanGlyph(tokens[first - 1]) && AreAdjacent(tokens[first - 1], tokens[first]))
        {
            first--;
        }
        while (last + 1 < tokens.Count && IsHanGlyph(tokens[last + 1]) && AreAdjacent(tokens[last], tokens[last + 1]))
        {
            last++;
        }
        if (first == last)
        {
            return token;
        }

        string text = string.Create(last - first + 1, (tokens, first), static (chars, state) =>
        {
            for (int i = 0; i < chars.Length; i++)
            {
                chars[i] = state.tokens[state.first + i].Text[0];
            }
        });
        // Preserve the true OCR glyph index. A narrow glyph or a larger gap
        // between two boxes can move the geometric estimate by a character.
        (int start, int end) = TextTokenSelector.HanSpan(text, index - first);
        Rectangle bounds = tokens[first + start].ScreenBounds;
        for (int i = first + start + 1; i < first + end; i++)
        {
            bounds = Rectangle.Union(bounds, tokens[i].ScreenBounds);
        }
        return new OcrTextLine(text[start..end], bounds, token.Confidence);

        static bool IsHanGlyph(OcrTextLine word) =>
            double.IsFinite(word.Confidence) && word.Confidence >= MinConfidence &&
            word.Text.Length == 1 && TextTokenSelector.IsHan(word.Text[0]);

        static bool AreAdjacent(OcrTextLine a, OcrTextLine b)
        {
            Rectangle left = a.ScreenBounds, right = b.ScreenBounds;
            int height = Math.Max(left.Height, right.Height);
            return right.Left > left.Left && right.Left - left.Right <= height / 2 &&
                   Math.Abs(left.Bottom - right.Bottom) <= height / 3;
        }
    }
}
