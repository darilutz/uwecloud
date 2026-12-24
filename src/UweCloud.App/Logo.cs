using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace UweCloud.App;

/// <summary>
/// Das UC-Logo: eine Wolke aus den Buchstaben U und C. Beide sind dieselbe Hufeisenform, nur gegeneinander verdreht.
/// Gezeichnet wird in einem Feld von 100 x 100 Einheiten.
/// </summary>
public static class Logo
{
    static Geometry Horseshoe(double cx, double cy, double r, double arm, double rotationDeg)
    {
        var g = new StreamGeometry();
        using (var x = g.Open())
        {
            x.BeginFigure(new Point(-r, -arm), false);
            x.LineTo(new Point(-r, 0));
            x.ArcTo(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.CounterClockwise);
            x.LineTo(new Point(r, -arm));
            x.EndFigure(false);
        }
        g.Transform = new MatrixTransform(Matrix.CreateRotation(rotationDeg * Math.PI / 180) * Matrix.CreateTranslation(cx, cy));
        return g;
    }

    static IBrush Gradient(string from, string to) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
    };

    static readonly IBrush UBrush = Gradient("#4C6EF5", "#27348B");
    static readonly IBrush CBrush = Gradient("#3BC9F5", "#1877D2");
    static readonly IBrush RestBrush = new SolidColorBrush(Color.Parse("#B9D6F8"));

    // Die ganze Wolke ist eine Kontur in einer Strichstärke. U und C sind Stücke dieser Kontur
    // und dieselbe Hufeisenform, nur um 90 Grad gegeneinander gedreht.
    const double Radius = 15, Arm = 16, Stroke = 9.5;

    static Pen Line(IBrush brush) => new(brush, Stroke, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    public static void Draw(DrawingContext ctx, Rect bounds)
    {
        var scale = Math.Min(bounds.Width, bounds.Height) / 100.0;
        var ox = bounds.X + (bounds.Width - 100 * scale) / 2;
        var oy = bounds.Y + (bounds.Height - 100 * scale) / 2;
        using var _ = ctx.PushTransform(Matrix.CreateTranslation(-3, 9) * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(ox, oy));

        // Rest der Kontur: kleine Kuppe links, große Kuppe oben. Von der Spitze des U bis zur Spitze des C.
        var rest = new StreamGeometry();
        using (var x = rest.Open())
        {
            x.BeginFigure(new Point(18, 44), false);
            x.ArcTo(new Point(34, 27), new Size(12, 12), 0, false, SweepDirection.Clockwise);
            x.ArcTo(new Point(57, 37), new Size(16.5, 16.5), 0, true, SweepDirection.Clockwise);
            x.EndFigure(false);
        }
        ctx.DrawGeometry(null, Line(RestBrush), rest);

        ctx.DrawGeometry(null, Line(UBrush), Horseshoe(33, 60, Radius, Arm, 0));    // U: Bauch der Wolke unten links
        ctx.DrawGeometry(null, Line(CBrush), Horseshoe(73, 52, Radius, Arm, -90));  // C: dasselbe U gedreht, rechter Wolkenrand
    }

    static WindowIcon? _icon;

    /// <summary>Das Logo als Fenstersymbol.</summary>
    public static WindowIcon Icon => _icon ??= new WindowIcon(Render(64));

    public static RenderTargetBitmap Render(int pixels)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(pixels, pixels));
        using (var ctx = bitmap.CreateDrawingContext()) Draw(ctx, new Rect(0, 0, pixels, pixels));
        return bitmap;
    }
}

/// <summary>Zeigt das Logo in beliebiger Größe.</summary>
public sealed class LogoView : Control
{
    public override void Render(DrawingContext context) => Logo.Draw(context, new Rect(Bounds.Size));
}
