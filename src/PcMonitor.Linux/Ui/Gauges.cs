using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PcMonitor.App.ViewModels;
using PcMonitor.Core.Curves;

namespace PcMonitor.Linux.Ui;

static class Ink
{
    public static IBrush Of(string hex) => new SolidColorBrush(Color.Parse(hex)).ToImmutable();
    public static readonly IBrush Mint = Of("#3DDC97"), Warm = Of("#FFC46B"), Hot = Of("#FF7B72"), Track = Of("#2EFFFFFF"), Grey = Of("#9AA3A8"), Text = Of("#E6E9EB");

    /// <summary>Mint until 80% of the limit, warm until 95%, then hot.</summary>
    public static IBrush For(double fraction) => fraction >= 0.95 ? Hot : fraction >= 0.8 ? Warm : Mint;
}

/// <summary>Round gauge that fills clockwise from the top toward <see cref="Max"/> (the trigger temperature).</summary>
public sealed class Ring : Control
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<Ring, double?>(nameof(Value));
    public static readonly StyledProperty<double> MaxProperty = AvaloniaProperty.Register<Ring, double>(nameof(Max), 60);
    static Ring() => AffectsRender<Ring>(ValueProperty, MaxProperty);
    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Max { get => GetValue(MaxProperty); set => SetValue(MaxProperty, value); }

    public override void Render(DrawingContext dc)
    {
        const double thick = 11;
        double r = Math.Min(Bounds.Width, Bounds.Height) / 2 - thick / 2;
        if (r <= 0) return;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        dc.DrawEllipse(null, new Pen(Ink.Track, thick), c, r, r);
        if (Value is not { } v || !double.IsFinite(v) || Max <= 0) return;
        var f = Math.Clamp(v / Max, 0, 1);
        var pen = new Pen(Ink.For(f), thick, lineCap: PenLineCap.Round);
        if (f >= 0.999) { dc.DrawEllipse(null, pen, c, r, r); return; }
        if (f <= 0.001) return;
        var a = f * 2 * Math.PI;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(c.X, c.Y - r), false);
            ctx.ArcTo(new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a)), new Size(r, r), 0, f > 0.5, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }
        dc.DrawGeometry(null, pen, g);
    }
}

/// <summary>Rounded 0-100% bar.</summary>
public sealed class Bar : Control
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<Bar, double?>(nameof(Value));
    static Bar() => AffectsRender<Bar>(ValueProperty);
    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public override void Render(DrawingContext dc)
    {
        double h = Bounds.Height, rad = h / 2;
        dc.DrawRectangle(Ink.Track, null, new Rect(0, 0, Bounds.Width, h), rad, rad);
        if (Value is not { } v || !double.IsFinite(v) || v <= 0) return;
        dc.DrawRectangle(Ink.For(v / 100), null, new Rect(0, 0, Math.Max(h, Bounds.Width * Math.Clamp(v / 100, 0, 1)), h), rad, rad);
    }
}

/// <summary>Calls <see cref="Step"/> with the seconds passed, only while it is on screen: no work while the window is closed or minimized.</summary>
public abstract class Animated : Control
{
    private TopLevel? _top;
    private bool _running;
    private TimeSpan _last;

    protected abstract bool Wants { get; }
    protected abstract void Step(double seconds);

    protected void Sync()
    {
        if (_running || _top is null || !Wants || !Shown) return;
        _running = true; _last = TimeSpan.Zero;
        _top.RequestAnimationFrame(Frame);
    }

    private bool Shown => IsEffectivelyVisible && _top is not Window { WindowState: WindowState.Minimized };

    private void Frame(TimeSpan now)
    {
        if (_top is null || !Wants || !Shown) { _running = false; return; }
        if (_last == TimeSpan.Zero) _last = now;
        else if ((now - _last).TotalSeconds >= 0.03) { Step(Math.Min(0.1, (now - _last).TotalSeconds)); _last = now; } // about 30 a second is plenty
        _top.RequestAnimationFrame(Frame);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _top = TopLevel.GetTopLevel(this);
        if (_top is not null) _top.PropertyChanged += TopChanged;
        Sync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_top is not null) _top.PropertyChanged -= TopChanged;
        _top = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void TopChanged(object? s, AvaloniaPropertyChangedEventArgs e) { if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty) Sync(); }
}

/// <summary>Little fan that spins at a speed that follows the real fan's rpm; still at 0 rpm.</summary>
public sealed class FanSpinner : Animated
{
    public static readonly StyledProperty<double?> RpmProperty = AvaloniaProperty.Register<FanSpinner, double?>(nameof(Rpm));
    static FanSpinner()
    {
        AffectsRender<FanSpinner>(RpmProperty);
        RpmProperty.Changed.AddClassHandler<FanSpinner>((f, _) => f.Sync());
    }
    public double? Rpm { get => GetValue(RpmProperty); set => SetValue(RpmProperty, value); }

    private readonly RotateTransform _spin = new();
    public FanSpinner() { RenderTransform = _spin; RenderTransformOrigin = RelativePoint.Center; }

    protected override bool Wants => Rpm is > 0;
    protected override void Step(double s) => _spin.Angle = (_spin.Angle + s * (Rpm ?? 0) * 0.3) % 360; // 1000 rpm -> 300 deg/s

    public override void Render(DrawingContext dc)
    {
        var s = Math.Min(Bounds.Width, Bounds.Height);
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        FanIcon.Blades(dc, Rpm is > 0 ? Ink.Mint : Ink.Track, c, s * 0.13, s * 0.24, s * 0.13, s * 0.25);
        dc.DrawEllipse(Ink.Track, null, c, s * 0.09, s * 0.09);
    }
}

/// <summary>The app's icon: a mint five-blade fan on a dark rounded square.</summary>
public sealed class FanIcon : Control
{
    static readonly IBrush Plate = Ink.Of("#23282C");

    internal static void Blades(DrawingContext dc, IBrush ink, Point c, double dx, double dy, double rx, double ry)
    {
        for (var i = 0; i < 5; i++)
            using (dc.PushTransform(Matrix.CreateTranslation(-c.X, -c.Y) * Matrix.CreateRotation(i * 72 * Math.PI / 180) * Matrix.CreateTranslation(c.X, c.Y)))
                dc.DrawEllipse(ink, null, new Point(c.X + dx, c.Y - dy), rx, ry);
    }

    static void Draw(DrawingContext dc, double size)
    {
        using var _ = dc.PushTransform(Matrix.CreateScale(size / 32, size / 32));
        dc.DrawRectangle(Plate, null, new Rect(0, 0, 32, 32), 9, 9);
        Blades(dc, Ink.Mint, new Point(16, 16), 3.2, 6.8, 3.6, 6.6);
        dc.DrawEllipse(Plate, null, new Point(16, 16), 3, 3);
    }

    public override void Render(DrawingContext dc) => Draw(dc, Math.Min(Bounds.Width, Bounds.Height));

    public static WindowIcon Window()
    {
        using var bmp = new RenderTargetBitmap(new PixelSize(64, 64));
        using (var dc = bmp.CreateDrawingContext()) Draw(dc, 64);
        var png = new MemoryStream();
        bmp.Save(png, new PngBitmapEncoderOptions());
        png.Position = 0;
        return new WindowIcon(png);
    }
}

/// <summary>Axes, labels and the dashed trigger line, shared by the two charts.</summary>
public abstract class Plot : Control
{
    public static readonly StyledProperty<double> TriggerCProperty = AvaloniaProperty.Register<Plot, double>(nameof(TriggerC), 60);
    static Plot() => AffectsRender<Plot>(TriggerCProperty);
    public double TriggerC { get => GetValue(TriggerCProperty); set => SetValue(TriggerCProperty, value); }

    const double Left = 46, Bottom = 36, Top = 8, Right = 8;
    static readonly IPen Grid = new Pen(Ink.Of("#3A4046")), Trigger = new Pen(Ink.Text, 1, new DashStyle([5, 4], 0));
    private double _x0, _x1, _y0, _y1;

    protected Rect Area => new(Left, Top, Math.Max(1, Bounds.Width - Left - Right), Math.Max(1, Bounds.Height - Top - Bottom));
    protected Point At(double x, double y) => new(Area.X + (x - _x0) / (_x1 - _x0) * Area.Width, Area.Bottom - (y - _y0) / (_y1 - _y0) * Area.Height);

    static FormattedText Label(string s) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("fonts:Inter#Inter"), 11.5, Ink.Grey);

    protected void Axes(DrawingContext dc, double x0, double x1, double xStep, double y0, double y1, double yStep, string xName, string yName)
    {
        (_x0, _x1, _y0, _y1) = (x0, x1, y0, y1);
        for (var y = Math.Ceiling(y0 / yStep) * yStep; y <= y1; y += yStep)
        {
            var p = At(x0, y); var t = Label($"{y:0}");
            dc.DrawLine(Grid, p, p.WithX(Area.Right));
            dc.DrawText(t, new Point(Area.X - 8 - t.Width, p.Y - t.Height / 2));
        }
        for (var x = Math.Ceiling(x0 / xStep) * xStep; x <= x1; x += xStep)
        {
            var t = Label($"{x:0}");
            dc.DrawText(t, new Point(At(x, y0).X - t.Width / 2, Area.Bottom + 4));
        }
        var xn = Label(xName); dc.DrawText(xn, new Point(Area.Center.X - xn.Width / 2, Area.Bottom + 19));
        var yn = Label(yName);
        using (dc.PushTransform(Matrix.CreateRotation(-Math.PI / 2) * Matrix.CreateTranslation(0, Area.Center.Y + yn.Width / 2))) dc.DrawText(yn, default);
    }

    protected void TriggerLine(DrawingContext dc, Point a, Point b) => dc.DrawLine(Trigger, a, b);

    /// <summary>A line through the points; not-a-number leaves a gap. With a fill the area under each piece is painted too.</summary>
    protected void Curve(DrawingContext dc, double[] x, double[] y, IBrush ink, double width, IBrush? fill = null)
    {
        for (var i = 0; i < x.Length;)
        {
            if (!double.IsFinite(y[i])) { i++; continue; }
            var from = i;
            while (i < x.Length && double.IsFinite(y[i])) i++;
            var pts = Enumerable.Range(from, i - from).Select(k => At(x[k], y[k])).ToArray();
            if (fill is not null) dc.DrawGeometry(fill, null, new PolylineGeometry([new Point(pts[0].X, Area.Bottom), .. pts, new Point(pts[^1].X, Area.Bottom)], true));
            dc.DrawGeometry(null, new Pen(ink, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), new PolylineGeometry(pts, false));
        }
    }
}

/// <summary>Last five minutes of CPU (mint) and GPU (grey) temperature with the safety trigger as a dashed line.</summary>
public sealed class TempPlot : Plot
{
    public static readonly StyledProperty<ChartWindow?> SourceProperty = AvaloniaProperty.Register<TempPlot, ChartWindow?>(nameof(Source));
    public static readonly StyledProperty<int> VersionProperty = AvaloniaProperty.Register<TempPlot, int>(nameof(Version));
    static TempPlot() => AffectsRender<TempPlot>(SourceProperty, VersionProperty);
    public ChartWindow? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    /// <summary>Goes up on every tick; that is what redraws the chart.</summary>
    public int Version { get => GetValue(VersionProperty); set => SetValue(VersionProperty, value); }

    static readonly IBrush Under = Ink.Of("#243DDC97");

    public override void Render(DrawingContext dc)
    {
        Axes(dc, -5, 0, 1, 20, (Source ?? new ChartWindow()).TopC(TriggerC), 20, "minutes ago", "\u00b0C");
        TriggerLine(dc, At(-5, TriggerC), At(0, TriggerC));
        if (Source is null) return;
        var (x, cpu, gpu) = Source.Series(DateTime.UtcNow);
        using var _ = dc.PushClip(Area);
        Curve(dc, x, gpu, Ink.Grey, 2);
        Curve(dc, x, cpu, Ink.Mint, 3, Under);
    }
}

/// <summary>One fan's proposed curve: duty against the temperature of its source.</summary>
public sealed class CurvePlot : Plot
{
    public static readonly StyledProperty<FanCurve?> CurveProperty = AvaloniaProperty.Register<CurvePlot, FanCurve?>(nameof(Curve));
    static CurvePlot() => AffectsRender<CurvePlot>(CurveProperty);
    public new FanCurve? Curve { get => GetValue(CurveProperty); set => SetValue(CurveProperty, value); }

    public override void Render(DrawingContext dc)
    {
        if (Curve is not { } c) return;
        Axes(dc, Math.Min(c.Points[0].TempC, 30) - 2, Math.Max(c.Points[^1].TempC, TriggerC) + 5, 10, 0, 110, 50, "\u00b0C", "Duty %");
        TriggerLine(dc, At(TriggerC, 0), At(TriggerC, 110));
        base.Curve(dc, c.Points.Select(p => (double)p.TempC).ToArray(), c.Points.Select(p => (double)p.DutyPct).ToArray(), Ink.Mint, 2);
        foreach (var p in c.Points) dc.DrawEllipse(Ink.Mint, null, At(p.TempC, p.DutyPct), 3, 3);
    }
}
