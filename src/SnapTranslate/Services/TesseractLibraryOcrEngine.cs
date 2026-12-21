using SnapTranslate.Configuration;
using System.IO;
using System.Runtime.InteropServices;
using Tesseract;

namespace SnapTranslate.Services;

public sealed class TesseractLibraryOcrEngine : IOcrEngine, IDisposable
{
  private readonly AppOptions _options;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private volatile bool _disposed;
  private TesseractEngine? _engine;
  private string? _activeDirectory;
  private string? _activeLanguage;

  public TesseractLibraryOcrEngine(AppOptions options)
  {
    _options = options;
  }

  public Task<OcrResult> RecognizeAsync(CaptureRegion capture, CancellationToken cancellationToken) =>
      RunAsync(capture, cancellationToken);

  // Model loading only. No screen access, synthetic keystrokes or translation.
  public async Task WarmUpAsync(CancellationToken token = default)
  {
    try
    {
      await RunAsync(null, token).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      // Startup is fire-and-forget. A later capture can retry the local model
      // and use the normal fallback chain if it is still unavailable.
      SelectionCaptureDiagnostics.Write($"ocr.warmup skipped={ex.GetType().Name}");
    }
  }

  private async Task<OcrResult> RunAsync(CaptureRegion? capture, CancellationToken cancellationToken)
  {
    // TesseractEngine owns the current Page. The previous page must be fully
    // disposed before another capture can use this engine.
    try
    {
      await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
      try
      {
        if (_disposed)
        {
          return CreateCanceledResult();
        }

        return await Task.Run(() => Process(capture, cancellationToken), cancellationToken).ConfigureAwait(false);
      }
      finally
      {
        _gate.Release();
        ReleaseIfDisposed();
      }
    }
    catch (OperationCanceledException)
    {
      return CreateCanceledResult();
    }
  }

  public void Dispose()
  {
    _disposed = true;
    ReleaseIfDisposed();
  }

  private void ReleaseIfDisposed()
  {
    // A settings reload or shutdown must never wait on a native recognition
    // call in the UI thread. If busy, the last worker performs cleanup above.
    if (_disposed && _gate.Wait(0))
    {
      try
      {
        ResetEngine();
      }
      finally
      {
        _gate.Release();
      }
    }
  }

  private void ResetEngine()
  {
    _engine?.Dispose();
    _engine = null;
  }

  private OcrResult Process(CaptureRegion? capture, CancellationToken cancellationToken)
  {
    try
    {
      string? tessDataDirectory = ResolveTessDataDirectory();
      if (tessDataDirectory is null)
      {
        return new OcrResult([], "未找到内置 OCR 语言数据，请检查 tessdata 目录。");
      }

      string language = ResolveLanguage(tessDataDirectory);
      if (string.IsNullOrWhiteSpace(language))
      {
        return new OcrResult([], "内置 OCR 语言数据不足，请检查 tessdata 目录。");
      }

      if (_disposed || cancellationToken.IsCancellationRequested)
      {
        return CreateCanceledResult();
      }

      if (_engine is null || _activeDirectory != tessDataDirectory || _activeLanguage != language)
      {
        ResetEngine();
        _engine = new TesseractEngine(tessDataDirectory, language, EngineMode.Default);
        _activeDirectory = tessDataDirectory;
        _activeLanguage = language;
      }

      if (capture is null || _disposed || cancellationToken.IsCancellationRequested)
      {
        return CreateCanceledResult();
      }

      using MemoryStream stream = new();
      capture.Bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
      using Pix image = Pix.LoadFromMemory(stream.ToArray());

      // Normalise only small UI crops. Light glyphs on a dark background
      // otherwise trigger a second recognition pass inside Tesseract.
      bool small = image.Width <= 600 && image.Height <= 220;
      float scale = small ? 1.25f : 1f;
      using Pix? gray = small && image.Depth == 32 ? image.ConvertRGBToGray() : null;
      using Pix? inverted = small && HasDarkBackground(capture.Bitmap) ? (gray ?? image).Invert() : null;
      using Pix? enlarged = small ? (inverted ?? gray ?? image).Scale(scale, scale) : null;
      using Page page = _engine.Process(enlarged ?? image, PageSegMode.SingleBlock);

      if (_disposed || cancellationToken.IsCancellationRequested)
      {
        return CreateCanceledResult();
      }

      IReadOnlyList<OcrTextLine> lines = ExtractLines(page, capture.Origin, scale, cancellationToken);
      if (_disposed || cancellationToken.IsCancellationRequested)
      {
        return CreateCanceledResult();
      }
      if (lines.Count == 0)
      {
        return new OcrResult(Array.Empty<OcrTextLine>());
      }

      string? status = language == _options.OcrLanguage
          ? null
          : "部分 OCR 语言模型缺失，已使用可用模型。简体中文需要 tessdata 目录中的 chi_sim.traineddata。";

      return new OcrResult(lines, status);
    }
    catch (OperationCanceledException)
    {
      return CreateCanceledResult();
    }
    catch (Exception ex)
    {
      ResetEngine();
      SelectionCaptureDiagnostics.Write($"ocr.builtin failed={ex.GetType().Name}");
      return new OcrResult([], "内置 OCR 失败，请检查语言模型和运行库。");
    }
  }

  private static bool HasDarkBackground(Bitmap bitmap)
  {
    int darkPixels = 0;
    for (int y = 1; y < 10; y += 2)
    {
      for (int x = 1; x < 10; x += 2)
      {
        Color color = bitmap.GetPixel(x * bitmap.Width / 10, y * bitmap.Height / 10);
        if (color.R * 299 + color.G * 587 + color.B * 114 < 100_000)
        {
          darkPixels++;
        }
      }
    }

    return darkPixels >= 19;
  }

  private static IReadOnlyList<OcrTextLine> ExtractLines(Page page, Point origin, float scale, CancellationToken token)
  {
    using ResultIterator iterator = page.GetIterator();
    iterator.Begin();

    List<OcrWord> words = new();
    do
    {
      token.ThrowIfCancellationRequested();
      string? text = iterator.GetText(PageIteratorLevel.Word)?.Trim();
      if (string.IsNullOrWhiteSpace(text))
      {
        continue;
      }

      if (!iterator.TryGetBoundingBox(PageIteratorLevel.Word, out Rect bounds))
      {
        continue;
      }

      double confidence = iterator.GetConfidence(PageIteratorLevel.Word);
      if (confidence < 15)
      {
        continue;
      }

      var word = new OcrWord(text, Rectangle.FromLTRB(bounds.X1, bounds.Y1, bounds.X2, bounds.Y2), confidence);
      if (scale == 1 || !TrySplitJoinedWords(iterator, word, words))
      {
        words.Add(word);
      }
    }
    while (iterator.Next(PageIteratorLevel.Word));

    // Floor the leading edge and round the trailing edge outwards before
    // adding the (possibly negative) physical monitor origin.
    return BuildLines(words.Select(word => word with
    {
      Bounds = Rectangle.FromLTRB(
          origin.X + (int)(word.Bounds.Left / scale),
          origin.Y + (int)(word.Bounds.Top / scale),
          origin.X + (int)Math.Ceiling(word.Bounds.Right / scale),
          origin.Y + (int)Math.Ceiling(word.Bounds.Bottom / scale))
    }).ToArray());
  }

  private static bool TrySplitJoinedWords(ResultIterator iterator, OcrWord word, List<OcrWord> words)
  {
    // A small-font caption can be emitted as one long Latin word. Only split
    // when repeated, unusually large gaps agree with the OCR symbol centres.
    if (word.Text.Length < 9 || !word.Text.All(char.IsAsciiLetter) || iterator.GetWordIsFromDictionary())
    {
      return false;
    }

    using Pix? binary = iterator.GetBinaryImage(PageIteratorLevel.Word);
    if (binary is null || binary.Depth != 1 || binary.Width != word.Bounds.Width)
    {
      return false;
    }

    // Leptonica 1bpp rows are 32-bit words, most-significant bit first.
    // Combine the rows to find fully blank columns between glyphs.
    PixData data = binary.GetData();
    uint[] columns = new uint[data.WordsPerLine];
    for (int i = 0; i < binary.Height * columns.Length; i++)
    {
      columns[i % columns.Length] |= (uint)Marshal.ReadInt32(data.Data, i * sizeof(int));
    }
    var gaps = new List<(int Start, int End)>();
    int start = 0;
    for (int x = 0; x < binary.Width; x++)
    {
      if ((columns[x / 32] & (0x80000000u >> (x % 32))) == 0) continue;
      if (start > 0 && start < x) gaps.Add((start, x));
      start = x + 1;
    }
    if (gaps.Count < 3) return false;
    int typical = gaps.Select(gap => gap.End - gap.Start).Order().ElementAt(gaps.Count / 2);
    int threshold = Math.Max((binary.Height + 3) / 4, Math.Max(3, (typical * 3 + 1) / 2));
    gaps.RemoveAll(gap => gap.End - gap.Start < threshold);
    if (gaps.Count < 2) return false;

    var centres = new List<int>();
    do
    {
      if (!iterator.TryGetBoundingBox(PageIteratorLevel.Symbol, out Rect symbol)) return false;
      centres.Add((symbol.X1 + symbol.X2) / 2 - word.Bounds.Left);
    } while (iterator.Next(PageIteratorLevel.Word, PageIteratorLevel.Symbol));
    if (centres.Count != word.Text.Length) return false;

    int first = 0, left = 0;
    var parts = new List<OcrWord>();
    foreach (var gap in gaps.Append((Start: binary.Width, End: binary.Width)))
    {
      int next = first;
      // A narrow glyph's inferred box can overlap the whitespace. Assign
      // its centre to the nearest side, while keeping single glyphs intact.
      int midpoint = (gap.Start + gap.End) / 2;
      while (next < centres.Count && centres[next] < midpoint) next++;
      if (next - first < 2) return false;
      parts.Add(new OcrWord(word.Text[first..next],
          new Rectangle(word.Bounds.X + left, word.Bounds.Y, gap.Start - left, word.Bounds.Height), word.Confidence));
      first = next;
      left = gap.End;
    }

    if (first != word.Text.Length) return false;
    words.AddRange(parts);
    return true;
  }

  private static IReadOnlyList<OcrTextLine> BuildLines(IReadOnlyList<OcrWord> words)
  {
    if (words.Count == 0)
    {
      return Array.Empty<OcrTextLine>();
    }

    List<List<OcrWord>> lines = new();
    foreach (OcrWord word in words.OrderBy(word => word.Bounds.Top).ThenBy(word => word.Bounds.Left))
    {
      List<OcrWord>? line = lines.FirstOrDefault(existing =>
          Math.Abs(GetCenterY(existing[0].Bounds) - GetCenterY(word.Bounds)) <=
          Math.Max(8, Math.Min(existing[0].Bounds.Height, word.Bounds.Height) / 2));

      if (line is null)
      {
        lines.Add(new List<OcrWord> { word });
      }
      else
      {
        line.Add(word);
      }
    }

    return lines
        .Select(line =>
        {
          OcrWord[] orderedWords = line.OrderBy(word => word.Bounds.Left).ToArray();
          string text = string.Join(" ", orderedWords.Select(word => word.Text));
          Rectangle bounds = orderedWords.Select(word => word.Bounds).Aggregate(Rectangle.Union);
          double confidence = orderedWords.Average(word => word.Confidence);
          OcrTextLine[] tokens = orderedWords
              .Select(word => new OcrTextLine(word.Text, word.Bounds, word.Confidence))
              .ToArray();
          return new OcrTextLine(text, bounds, confidence, tokens);
        })
        .Where(OcrResult.IsUsefulTesseractLine)
        .ToArray();
  }

  private static int GetCenterY(Rectangle rectangle) => rectangle.Top + rectangle.Height / 2;

  private string? ResolveTessDataDirectory()
  {
    foreach (string? candidate in new[]
             {
                     _options.TessDataDirectory,
                     Path.Combine(AppContext.BaseDirectory, "tessdata"),
                     Path.Combine(AppContext.BaseDirectory, "ocr", "tesseract", "tessdata"),
                     Path.Combine(AppContext.BaseDirectory, "ocr", "tessdata")
                 })
    {
      if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
      {
        return candidate;
      }
    }

    return null;
  }

  private string ResolveLanguage(string tessDataDirectory)
  {
    string[] requestedLanguages = _options.OcrLanguage
        .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    string[] availableLanguages = requestedLanguages
        .Where(language => File.Exists(Path.Combine(tessDataDirectory, $"{language}.traineddata")))
        .ToArray();

    if (availableLanguages.Length > 0)
    {
      return string.Join('+', availableLanguages);
    }

    string? firstLanguage = Directory
        .EnumerateFiles(tessDataDirectory, "*.traineddata")
        .Select(Path.GetFileNameWithoutExtension)
        .FirstOrDefault();

    return firstLanguage ?? string.Empty;
  }

  private static OcrResult CreateCanceledResult()
  {
    return new OcrResult(Array.Empty<OcrTextLine>());
  }

  private sealed record OcrWord(string Text, Rectangle Bounds, double Confidence);
}
