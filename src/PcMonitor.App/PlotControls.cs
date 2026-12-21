using System.Windows;
using PcMonitor.App.ViewModels;
using PcMonitor.Core.Curves;
using ScottPlot;
using ScottPlot.WPF;

namespace PcMonitor.App;

static class PlotStyle
{
    public static readonly ScottPlot.Color Ink = ScottPlot.Color.FromHex("#E6E9EB");
    public static readonly ScottPlot.Color Blue = ScottPlot.Color.FromHex("#3DDC97");
    public static readonly ScottPlot.Color Grey = ScottPlot.Color.FromHex("#9AA3A8");
    static readonly ScottPlot.Color Muted = ScottPlot.Color.FromHex("#9AA3A8");

    public static void Apply(Plot p)
    {
        p.Font.Set("Segoe UI");
        p.FigureBackground.Color = ScottPlot.Colors.Transparent;
        p.DataBackground.Color = ScottPlot.Colors.Transparent;
        p.Grid.MajorLineColor = ScottPlot.Color.FromHex("#3A4046");
        p.Grid.XAxisStyle.IsVisible = false;
        p.Axes.Frame(false);
        foreach (var a in new IAxis[] { p.Axes.Left, p.Axes.Bottom })
        {
            a.TickLabelStyle.ForeColor = Muted;
            a.TickLabelStyle.FontSize = 12;
            a.Label.ForeColor = Muted;
            a.Label.FontSize = 12;
            a.MajorTickStyle.Color = ScottPlot.Color.FromHex("#4A5058");
            a.MinorTickStyle.Length = 0;
        }
        p.Axes.Bottom.Label.OffsetY = 0;
    }

    public static void Lock(WpfPlot w) => w.UserInputProcessor.Disable();
}

/// <summary>Last five minutes of CPU (mint) and GPU (grey) temperature with the safety trigger as a dashed line.</summary>
public sealed class TempPlot : WpfPlot
{
    public TempPlot() { PlotStyle.Lock(this); PlotStyle.Apply(Plot); }

    public void Redraw(ChartWindow w, double triggerC)
    {
        var p = Plot;
        p.Clear();
        PlotStyle.Apply(p);
        var (x, cpu, gpu) = w.Series(DateTime.UtcNow);
        if (x.Length > 0)
        {
            var g = p.Add.Scatter(x, gpu); g.Color = PlotStyle.Grey; g.LineWidth = 2f; g.MarkerSize = 0; g.Smooth = true;
            var c = p.Add.Scatter(x, cpu); c.Color = PlotStyle.Blue; c.LineWidth = 3f; c.MarkerSize = 0; c.Smooth = true;
            c.FillY = true; c.FillYValue = 20; c.FillYColor = PlotStyle.Blue.WithAlpha(0.14); // soft area under the CPU line
        }
        var t = p.Add.HorizontalLine(triggerC);
        t.Color = PlotStyle.Ink; t.LineWidth = 1; t.LinePattern = LinePattern.Dashed;
        p.Axes.Left.Label.Text = "\u00b0C";
        p.Axes.Bottom.Label.Text = "minutes ago";
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericFixedInterval(1);
        p.Axes.SetLimits(-5, 0, 20, w.TopC(triggerC));
        Refresh();
    }
}

/// <summary>One fan's proposed curve: duty against the temperature of its source.</summary>
public sealed class CurvePlot : WpfPlot
{
    public static readonly DependencyProperty CurveProperty = DependencyProperty.Register(
        nameof(Curve), typeof(FanCurve), typeof(CurvePlot), new PropertyMetadata(null, (d, _) => ((CurvePlot)d).Redraw()));
    public static readonly DependencyProperty TriggerCProperty = DependencyProperty.Register(
        nameof(TriggerC), typeof(double), typeof(CurvePlot), new PropertyMetadata(60.0, (d, _) => ((CurvePlot)d).Redraw()));

    public CurvePlot() { PlotStyle.Lock(this); PlotStyle.Apply(Plot); }

    public FanCurve? Curve { get => (FanCurve?)GetValue(CurveProperty); set => SetValue(CurveProperty, value); }
    public double TriggerC { get => (double)GetValue(TriggerCProperty); set => SetValue(TriggerCProperty, value); }

    void Redraw()
    {
        if (Curve is not { } c) return;
        var p = Plot;
        p.Clear();
        PlotStyle.Apply(p);
        var s = p.Add.Scatter(c.Points.Select(q => q.TempC).ToArray(), c.Points.Select(q => q.DutyPct).ToArray());
        s.Color = PlotStyle.Blue; s.LineWidth = 2f; s.MarkerSize = 5;
        var t = p.Add.VerticalLine(TriggerC);
        t.Color = PlotStyle.Ink; t.LineWidth = 1; t.LinePattern = LinePattern.Dashed;
        p.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericFixedInterval(10);
        p.Axes.Left.Label.Text = "Duty %";
        p.Axes.Bottom.Label.Text = "\u00b0C";
        p.Axes.SetLimits(Math.Min(c.Points[0].TempC, 30) - 2, Math.Max(c.Points[^1].TempC, TriggerC) + 5, 0, 110);
        Refresh();
    }
}
