using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using SnapTranslate.Services;

if (args.Contains("--guards"))
{
    await GuardTests.CheckAsync();
    return 0;
}

// A point-selection benchmark after OCR: serve identical, correctly transcribed
// rows to both versions. No screen reads, UI Automation providers or network.
List<Case> cases = [];
void Add(string group, string label, string? expected, Point point, params OcrTextLine[] rows)
{
    cases.Add(new Case(group, label, expected, point, rows));
}

OcrTextLine Word(string text, int x, int y, int width, int height = 16, double score = 95)
    => new(text, new Rectangle(x, y, width, height), score);
OcrTextLine Row(params OcrTextLine[] tokens)
    => new(string.Join(' ', tokens.Select(t => t.Text)),
        tokens.Select(t => t.ScreenBounds).Aggregate(Rectangle.Union), 95, tokens);

// The label's true begin/end points come from GDI+ font metrics, independent
// of the application's width estimator. Labels between | markers are targets.
using Bitmap bitmap = new(1200, 140);
using Graphics canvas = Graphics.FromImage(bitmap);
canvas.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
using StringFormat format = (StringFormat)StringFormat.GenericTypographic.Clone();
void Measure(string group, string fontFace, int pixels, string marked)
{
    string[] parts = marked.Split('|');
    string line = string.Concat(parts);
    string target = parts[1];
    using Font font = new(fontFace, pixels, GraphicsUnit.Pixel);
    format.SetMeasurableCharacterRanges([new(0, line.Length), new(parts[0].Length, target.Length)]);
    Region[] ranges = canvas.MeasureCharacterRanges(line, font, new RectangleF(0, 0, 1200, 140), format);
    using Region bounds = ranges[0], selection = ranges[1];
    Rectangle row = Rectangle.Round(bounds.GetBounds(canvas));
    Rectangle word = Rectangle.Round(selection.GetBounds(canvas));
    foreach (int percentile in new[] { 20, 50, 80 })
    {
        Point p = new(word.Left + word.Width * percentile / 100, word.Top + word.Height / 2);
        Add(group, $"{fontFace} {pixels}px {marked} @{percentile}%", target, p, new OcrTextLine(line, row, 96));
    }
}

foreach (string family in new[] { "Segoe UI", "Arial", "Consolas" })
{
    foreach (int pixels in new[] { 14, 24 })
    {
        Measure("latin", family, pixels, "alpha |beta| gamma");
        Measure("latin", family, pixels, "|integration| testing");
        Measure("latin", family, pixels, "Open |Recent| Files");
        Measure("latin", family, pixels, "Welcome to |Settings|");
        Measure("width", family, pixels, "WWW |ill| window");
        Measure("width", family, pixels, "minimum |width| MW");
        Measure("width", family, pixels, "iii |max| WWW");
        Measure("width", family, pixels, "WIDE |list| Display");
        Measure("width", family, pixels, "file |view| www");
        Measure("width", family, pixels, "Width |in| pixels");
        Measure("width", family, pixels, "Install |CLI| now");
        Measure("width", family, pixels, "www |minimal| title");
    }
}
foreach (string marked in new[]
{
    "请打开|浏览器|查看网页", "我正在调试|计算机|程序", "今天|天气|非常晴朗",
    "这是一个|科学|实验", "这个|系统|支持中文识别", "他正在阅读|新闻|报道"
})
{
    Measure("han-sentence", "Microsoft YaHei UI", 20, marked);
}
foreach (int pixels in new[] { 14, 24 })
{
    foreach (string text in new[]
    {
        "打开 |Network| 设置", "查看|Windows|设置", "使用.NET|翻译|", "|工作区|Workspace",
        "下载|OpenAI|应用", "切换 |UI| 模式", "你好，|世界|！", "版本|v2.0|已发布",
        "Screen |翻译| Options", "屏幕 Screen |翻译|"
    })
    {
        Measure("mixed", "Microsoft YaHei UI", pixels, text);
    }
}

foreach ((string raw, string expected) in new[]
{
    ("example.", "example"), ("“quoted”", "quoted"), ("[Network]", "Network"),
    ("don't", "don't"), ("state-of-the-art", "state-of-the-art"), ("user_name", "user_name"),
    ("C++", "C++"), ("C#", "C#"), (".NET", ".NET"), ("Node.js", "Node.js"),
    ("v3.1.", "v3.1"), ("hello!", "hello"), ("résumé", "résumé"), ("(OK)", "OK"),
    ("邮箱：", "邮箱"), ("file.txt,", "file.txt"), ("user@example.com", "user@example.com"),
    ("API_KEY", "API_KEY"), ("‘can’t’", "can’t"), ("UTF-8", "UTF-8")
})
{
    OcrTextLine token = Word(raw, -90, 30, 80);
    Add("token", raw, expected, new(-50, 36), token);
    Add("word-box", raw, expected, new(-50, 36), Row(Word("left", -138, 30, 36), token, Word("right", 0, 30, 35)));
}

OcrTextLine columns = Row(Word("left", 8, 20, 30), Word("right", 160, 20, 46));
OcrTextLine upper = Word("above", 10, 42, 50);
OcrTextLine lower = Word("below", 10, 72, 50);
OcrTextLine chinese = Row(Word("中", 2, 40, 16), Word("文", 20, 40, 15), Word("翻", 36, 40, 15),
    Word("译", 52, 40, 16), Word("Screen", 80, 40, 58));
Add("geometry", "column left", "left", new(28, 28), columns);
Add("geometry", "column right", "right", new(164, 28), columns);
Add("geometry", "another text box inside column gap", "center", new(95, 28),
    columns, Word("center", 75, 20, 44, 16, 91));
Add("geometry", "upper", "above", new(31, 56), upper, lower);
Add("geometry", "lower", "below", new(42, 74), upper, lower);
Add("geometry", "at lower edge", "below", new(42, 88), upper, lower);
Add("geometry", "2px to left of glyph", "above", new(8, 50), upper);
Add("geometry", "negative monitor", "left", new(-600, -28), Word("left", -640, -40, 68));
Add("geometry", "adjacent Chinese boxes", "中文翻译", new(22, 46), chinese);
Add("geometry", "English after Chinese boxes", "Screen", new(99, 51), chinese);
Add("geometry", "separate Chinese labels", "应用", new(46, 31),
    Row(Word("首", 0, 22, 15), Word("页", 16, 22, 15), Word("应", 46, 22, 15), Word("用", 62, 22, 14)));
foreach (int x in new[] { 50, 70, 93, 112, 140, 152 })
{
    Add("blank", $"column gap {x}", null, new(x, 28), columns);
}
foreach (int y in new[] { 5, 32, 62, 65, 68, 100, 130, 155 })
{
    Add("blank", $"row gap {y}", null, new(24, y), upper, lower);
}
Add("blank", "wide gap without word boxes", null, new(118, 48), Word("back                   forward", 10, 42, 230));
Add("blank", "low confidence at pointer", null, new(24, 48), Word("noise", 10, 40, 60, 18, 8));
Add("blank", "weak token in good row", null, new(98, 48),
    Row(Word("a", 10, 42, 12), Word("noise", 70, 42, 45, 16, 6), Word("b", 170, 42, 12)));
Add("blank", "single word far off to right", null, new(111, 48), upper);
Add("blank", "single word far off to left", null, new(-30, 48), upper);
Add("blank", "punctuation", null, new(28, 28), Word("!!!", 22, 20, 16));

// Report separately from the fixed regression cases. These short labels and
// varied point sizes deliberately stress the limitations of line-only boxes.
bool survey = args.Contains("--survey");
if (survey)
{
    cases.Clear();
    foreach (string face in new[] { "Segoe UI", "Tahoma", "Consolas", "Times New Roman" })
    {
        foreach (int size in new[] { 12, 16, 18, 22 })
        {
            foreach (string sample in new[]
            {
                "Open |in| Terminal", "Save |as| PDF", "Show |all| downloads", "Switch |to| another window",
                "Enable |automatic| updates", "What’s |new| in this release?", "Move |up| one level",
                "Clear |browsing| history", "Click |here| to retry", "Send |an| invitation",
                "Welcome |back|, Alex", "Published |on| Monday", "|File| Edit View Help",
                "Display |HTML| source", "Zoom |out| to fit", "Visual |Studio| Code", "Play |all| tracks",
                "Paste |without| formatting", "Unable |to| connect to the server", "Try |it| again"
            })
            {
                Measure(face, face, size, sample);
            }
        }
    }
}

var results = cases.Select(c =>
{
    var match = new OcrResult(c.Rows).FindNearestText(c.Point);
    string? actual = match is null ? null : TextSanitizer.NormalizeForTranslation(match.Text);
    if (!TextSanitizer.IsUsefulForTranslation(actual ?? ""))
    {
        actual = null;
    }
    return new { c.Group, c.Label, c.Point, c.Expected, Actual = actual, Correct = actual == c.Expected };
}).ToArray();
foreach (var g in results.GroupBy(r => r.Group))
{
    Console.WriteLine($"{g.Key}: {g.Count(r => r.Correct)}/{g.Count()}");
}
int positive = results.Count(r => r.Expected is not null);
int hits = results.Count(r => r.Expected is not null && r.Correct);
int misses = results.Count(r => r.Expected is not null && r.Actual is null);
int falseTriggers = results.Count(r => r.Expected is null && !r.Correct);
Console.WriteLine($"Hits={hits}/{positive}, missed={misses}, wrong={positive - hits - misses}, false triggers={falseTriggers}/{results.Length - positive}");
if (args.Length > 0 && !args[0].StartsWith("--"))
{
    File.WriteAllText(args[0], JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
}
return survey || results.All(r => r.Correct) ? 0 : 1;

sealed record Case(string Group, string Label, string? Expected, Point Point, OcrTextLine[] Rows);
