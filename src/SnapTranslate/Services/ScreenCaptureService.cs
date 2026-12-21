using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;
using SnapTranslate.Configuration;

namespace SnapTranslate.Services;

public sealed class ScreenCaptureService
{
    private readonly AppOptions _options;

    public ScreenCaptureService(AppOptions options)
    {
        _options = options;
    }

    public CaptureRegion CaptureAround(Point center)
    {
        Forms.Screen screen = Forms.Screen.FromPoint(center);
        Rectangle bounds = screen.Bounds;
        Size size = new(Math.Clamp(_options.CaptureSize.Width, 1, bounds.Width), Math.Clamp(_options.CaptureSize.Height, 1, bounds.Height));
        int left = Clamp(center.X - size.Width / 2, bounds.Left, bounds.Right - size.Width);
        int top = Clamp(center.Y - size.Height / 2, bounds.Top, bounds.Bottom - size.Height);
        return CaptureRectangle(new Rectangle(left, top, size.Width, size.Height));
    }

    public static Task<CaptureRegion> CaptureRectangleAsync(Rectangle captureRect, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            var capture = CaptureRectangle(captureRect);
            if (cancellationToken.IsCancellationRequested)
            {
                capture.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return capture;
        }, cancellationToken);

    public static CaptureRegion CaptureRectangle(Rectangle captureRect)
    {
        Bitmap bitmap = new(captureRect.Width, captureRect.Height);
        try
        {
            using Graphics graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(captureRect.Location, Point.Empty, captureRect.Size);
            return new CaptureRegion(bitmap, captureRect.Location);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    // A grid of probes can miss an entire small label on a large background.
    // Scan just until the first different pixel. A uniform image needs no OCR.
    internal static bool IsUniform(Bitmap bitmap, CancellationToken token)
    {
        if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
        {
            return false;
        }

        Rectangle area = new(Point.Empty, bitmap.Size);
        BitmapData data = bitmap.LockBits(area, ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try
        {
            int first = Marshal.ReadInt32(data.Scan0);
            var row = new int[area.Width];
            for (int y = 0; y < area.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.Copy(data.Scan0 + data.Stride * y, row, 0, row.Length);
                if (row.AsSpan().ContainsAnyExcept(first))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static int Clamp(int value, int min, int max)
    {
        return max < min ? min : value < min ? min : value > max ? max : value;
    }
}
