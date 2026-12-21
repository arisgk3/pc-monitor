using System.Globalization;
using PcMonitor.Core.Control;

namespace PcMonitor.App.ViewModels;

/// <summary>Pure display formatting. Figures always carry their unit; a missing value is an em dash.</summary>
public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    public const string Dash = "\u2014";

    private static bool Ok(double? v) => v.HasValue && double.IsFinite(v.Value);

    public static string Temp(double? c) => Ok(c) ? $"{c!.Value.ToString("0", Inv)} \u00b0C" : Dash;
    public static string Pct(double? p) => Ok(p) ? $"{p!.Value.ToString("0", Inv)}%" : Dash;
    public static string Rpm(double? r) => Ok(r) ? $"{r!.Value.ToString("0", Inv)} rpm" : Dash;
    public static string Clock(double? mhz) =>
        !Ok(mhz) ? Dash : mhz!.Value >= 1000 ? $"{(mhz.Value / 1000).ToString("0.00", Inv)} GHz" : $"{mhz.Value.ToString("0", Inv)} MHz";

    public static string Source(FanSource s) => s switch
    {
        FanSource.Cpu => "CPU temperature",
        FanSource.Gpu => "GPU temperature",
        _ => "Hotter of CPU and GPU",
    };
}

/// <summary>Rolling temperature history; keeps only the last five minutes.</summary>
public sealed class ChartWindow
{
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(5);
    private readonly List<(DateTime At, double Cpu, double Gpu)> _pts = new();

    public int Count => _pts.Count;

    public void Add(DateTime at, double? cpu, double? gpu)
    {
        _pts.Add((at, cpu ?? double.NaN, gpu ?? double.NaN));
        _pts.RemoveAll(p => at - p.At > Span);
    }

    /// <summary>X is minutes before <paramref name="now"/> (negative or zero); gaps stay NaN.</summary>
    public (double[] X, double[] Cpu, double[] Gpu) Series(DateTime now) =>
        (_pts.Select(p => (p.At - now).TotalMinutes).ToArray(),
         _pts.Select(p => p.Cpu).ToArray(), _pts.Select(p => p.Gpu).ToArray());

    /// <summary>Top of the temperature axis: at least 80 and the trigger plus 10, raised to the hottest reading plus 2, rounded up to a 20 gridline.</summary>
    public double TopC(double triggerC)
    {
        var hottest = _pts.SelectMany(p => new[] { p.Cpu, p.Gpu }).Where(double.IsFinite).DefaultIfEmpty(double.NegativeInfinity).Max();
        return Math.Ceiling(Math.Max(80, Math.Max(triggerC + 10, hottest + 2)) / 20) * 20;
    }
}

/// <summary>The dashboard's one-line answer: are the fans keeping things cool, and in what mode.</summary>
public static class Finding
{
    public static string Text(string mode, bool dryRun, double? cpuC, double? gpuC, double trigger, double release, bool hasCpuFan, bool hasProfile)
    {
        var hot = new[] { (Name: "CPU", T: cpuC), (Name: "GPU", T: gpuC) }.Where(x => x.T is { } t && double.IsFinite(t)).OrderByDescending(x => x.T).FirstOrDefault();
        var text = mode switch
        {
            "Safety 100%" => $"Safety \u00b7 all fans at 100% until both are below {release:0} \u00b0C",
            "Silent" => $"Silent \u00b7 every fan stopped until the CPU or GPU reaches {trigger:0} \u00b0C",
            "Full" => $"Full \u00b7 every fan at 100% until both are below {PcMonitor.Core.Control.ControlLoop.FullExitC:0} \u00b0C",
            "Idle" => hasCpuFan ? "Quiet idle \u00b7 case fans stopped, CPU fan at its lowest stable speed"
                                : "Quiet idle \u00b7 all fans at their lowest stable speed",
            _ => (hasProfile ? "Normal" : "Monitor only") + " \u00b7 " + (hot.Name is null ? "no temperature reading"
                : $"hottest is {hot.Name} at {Fmt.Temp(hot.T)}, {Math.Abs(trigger - hot.T!.Value):0} \u00b0C {(hot.T <= trigger ? "below" : "above")} the {trigger:0} \u00b0C trigger"),
        };
        return dryRun ? "Dry run \u00b7 " + text : text;
    }
}
