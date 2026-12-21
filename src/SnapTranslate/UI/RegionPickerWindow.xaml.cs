using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Forms = System.Windows.Forms;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;
using WpfPoint = System.Windows.Point;

namespace SnapTranslate.UI;

internal partial class RegionPickerWindow : Window
{
    private readonly PixelRect _desktop;
    private PixelPoint? _start;

    public RegionPickerWindow(PixelRect desktop)
    {
        InitializeComponent();
        _desktop = desktop;
        Loaded += (_, _) => UpdatePreview(Forms.Cursor.Position);
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && !IsActive)
            {
                Close();
            }
        });
    }

    public PixelRect? Selection { get; private set; }

    private void Canvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DesktopShape.Rect = new Rect(e.NewSize);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
        else
        {
            base.OnPreviewKeyDown(e);
        }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Right)
        {
            DialogResult = false;
        }
        else if (e.ChangedButton == MouseButton.Left && CaptureMouse())
        {
            _start = ToScreenPoint(e);
            UpdatePreview(_start.Value);
        }
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        UpdatePreview(ToScreenPoint(e));
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Left || _start is not { } start)
        {
            return;
        }

        Selection = RegionPicker.GetSelection(start, ToScreenPoint(e), _desktop);
        ReleaseMouseCapture();
        DialogResult = Selection.HasValue;
    }

    private PixelPoint ToScreenPoint(System.Windows.Input.MouseEventArgs e)
    {
        WpfPoint p = PointToScreen(e.GetPosition(this));
        return new PixelPoint((int)Math.Round(p.X), (int)Math.Round(p.Y));
    }

    private Rect ToLocalRect(PixelRect bounds)
    {
        return new Rect(
            PointFromScreen(new WpfPoint(bounds.Left, bounds.Top)),
            PointFromScreen(new WpfPoint(bounds.Right, bounds.Bottom)));
    }

    private void UpdatePreview(PixelPoint pointer)
    {
        if (_start is { } start && RegionPicker.GetSelection(start, pointer, _desktop) is { } area)
        {
            Rect box = ToLocalRect(area);
            SelectionHole.Rect = box;
            Frame.Visibility = Visibility.Visible;
            Canvas.SetLeft(Frame, box.Left);
            Canvas.SetTop(Frame, box.Top);
            Frame.Width = box.Width;
            Frame.Height = box.Height;
            GuideText.Text = $"{area.Width} × {area.Height} px   松开翻译 · Esc 取消";
        }
        else
        {
            SelectionHole.Rect = Rect.Empty;
            Frame.Visibility = Visibility.Collapsed;
            GuideText.Text = "拖动框选翻译区域 · 右键或 Esc 取消";
        }

        Rect screen = ToLocalRect(Forms.Screen.FromPoint(pointer).Bounds);
        WpfPoint p = PointFromScreen(new WpfPoint(pointer.X, pointer.Y));
        Guide.Measure(screen.Size);
        double width = Guide.DesiredSize.Width;
        double height = Guide.DesiredSize.Height;
        double left = Math.Min(p.X + 16, screen.Right - width - 8);
        double top = p.Y + height + 28 <= screen.Bottom ? p.Y + 20 : p.Y - height - 20;
        Canvas.SetLeft(Guide, Math.Max(screen.Left + 8, left));
        Canvas.SetTop(Guide, Math.Max(screen.Top + 8, top));
    }
}
