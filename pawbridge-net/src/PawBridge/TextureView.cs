using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace PawBridge.App;

/// <summary>A texture to look at: wheel zooms at the pointer, drag pans, double-click fits.</summary>
public sealed class TextureView : Control
{
    Bitmap? bitmap;
    double scale = 1;
    Point offset;
    Point? dragFrom;
    bool fitted;

    public TextureView()
    {
        ClipToBounds = true;
        Focusable = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    public Bitmap? Image => bitmap;

    public void SetImage(Bitmap img)
    {
        bool sizeChanged = bitmap == null || bitmap.PixelSize != img.PixelSize;
        var old = bitmap;
        bitmap = img;
        if (sizeChanged) fitted = false;   // another texture size: fit it again
        if (!fitted && Bounds.Width > 0) Fit();
        InvalidateVisual();
        if (!ReferenceEquals(old, img)) old?.Dispose();
    }

    public void Fit()
    {
        if (bitmap == null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var (w, h) = (bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        scale = Math.Min(Bounds.Width / w, Bounds.Height / h);
        offset = new Point((Bounds.Width - w * scale) / 2, (Bounds.Height - h * scale) / 2);
        fitted = true;
        InvalidateVisual();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (!fitted) Fit();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Look.ViewBack, new Rect(Bounds.Size));
        if (bitmap == null) return;
        var dest = new Rect(offset.X, offset.Y, bitmap.PixelSize.Width * scale, bitmap.PixelSize.Height * scale);
        context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), dest);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var p = e.GetPosition(this);
        double f = Math.Pow(1.15, e.Delta.Y);
        double ns = Math.Clamp(scale * f, 0.02, 64);
        offset = new Point(p.X - (p.X - offset.X) * ns / scale, p.Y - (p.Y - offset.Y) * ns / scale);
        scale = ns;
        fitted = true;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.ClickCount == 2) { Fit(); return; }
        dragFrom = e.GetPosition(this);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (dragFrom is not { } from) return;
        var p = e.GetPosition(this);
        offset += p - from;
        dragFrom = p;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        dragFrom = null;
        e.Pointer.Capture(null);
    }
}
