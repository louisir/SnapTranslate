using System.IO;
using System.Windows.Media.Imaging;

namespace SnapTranslate.UI;

internal static class AppIcon
{
    internal static Stream Open() => typeof(AppIcon).Assembly.GetManifestResourceStream("SnapTranslate.ico")
        ?? throw new InvalidOperationException("缺少内嵌的拾译图标。");

    internal static BitmapFrame CreateSelectionImage()
    {
        using var stream = Open();
        var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 96)).First();
        frame.Freeze();
        return frame;
    }
}
