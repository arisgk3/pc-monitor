using PcMonitor.App.ViewModels;

namespace PcMonitor.Linux.Tests;

// In PcMonitor.App.Tests/PresentationTests.cs instead, but that project targets net10.0-windows with WPF and cannot run here.
public class ChartWindowTests
{
    static ChartWindow Window(double? cpu, double? gpu)
    {
        var w = new ChartWindow();
        w.Add(DateTime.UtcNow, cpu, gpu);
        return w;
    }

    [Fact]
    public void Top_without_data_is_80_or_trigger_plus_10()
    {
        Assert.Equal(80, new ChartWindow().TopC(70));
        Assert.Equal(120, new ChartWindow().TopC(95));
    }

    [Fact]
    public void Top_rises_to_the_next_20_above_the_hottest_reading()
    {
        Assert.Equal(100, Window(86, null).TopC(70));
        Assert.Equal(100, Window(null, 86).TopC(70));
        Assert.Equal(120, Window(99, 40).TopC(70));
    }
}
