using System.Globalization;
using System.Text.RegularExpressions;
using PcMonitor.Core.Hardware;

namespace PcMonitor.Linux.Hw;

/// <summary>
/// Sensors and fans from the kernel's hwmon files plus NVML. Reading needs no rights. Writing goes to the root helper;
/// without a remote it writes the files itself, which is what the helper does.
/// </summary>
public sealed class LinuxBackend : IHardwareBackend
{
    private const int GiveUpAfter = 3;

    /// <summary>pwmN_enable values of an on/off fan, as asus-wmi takes them: 0 runs it at full speed, 2 hands it to the firmware.</summary>
    private const int SwitchFull = 0, SwitchAuto = 2;

    /// <param name="Switch">An on/off fan: it has pwmN_enable but no pwmN, so it only knows full speed and automatic.</param>
    /// <param name="Curve">An AMD card with overdrive on: it is set through its fan curve, and its pwmN is never written.</param>
    /// <param name="NeedsOverdrive">An AMD card that refuses pwmN and has no fan curve because overdrive is off.</param>
    private sealed record Fan(string Id, string Name, FanKind Kind, string Dir, int N, bool Pwm, int Nv = -1, bool Switch = false,
        bool Curve = false, bool NeedsOverdrive = false)
    {
        public string CurveFile => Path.Combine(Dir, "device/gpu_od/fan_ctrl/fan_curve");
        /// <summary>Newer cards only: lets the card stop the fan while it is cool, whatever the curve says.</summary>
        public string ZeroRpmFile => Path.Combine(Dir, "device/gpu_od/fan_ctrl/fan_zero_rpm_enable");
        public string File(string suffix = "") => Path.Combine(Dir, "pwm" + N + suffix);
        public string Rpm => Path.Combine(Dir, $"fan{N}_input");
    }

    /// <summary>What a fan was doing before we touched it. Enable null: the driver has no pwmN_enable file.</summary>
    private readonly record struct Original(int? Enable, int Pwm) { public bool Automatic => Enable is { } e && e != 1; }

    private readonly string _root;
    private readonly IReadOnlyDictionary<string, string>? _names;
    private readonly Func<string, string?>? _remote;
    private readonly string? _state;
    private readonly Action<string, string> _write;
    private readonly bool _canWrite;
    private readonly LinuxNvml _nv;
    private readonly Action<string>? _log;
    private readonly List<string> _diag = [];
    private readonly List<Fan> _fans = [];
    private readonly Dictionary<string, Original> _originals = [];
    private readonly Dictionary<string, int> _refused = [];
    /// <summary>The last value written to each on/off fan's switch, or committed to each fan curve.</summary>
    private readonly Dictionary<string, int> _switched = [];
    private readonly object _lock = new();
    private readonly string? _gpuDir;
    private string[] _cpuTemps = [];
    private bool _nvSeen;
    private (double Idle, double Total)? _stat;

    /// <param name="remote">Sends one command to the helper; returns null when it worked, else the reason.</param>
    /// <param name="canWrite">False: show the fans but leave them alone (no helper).</param>
    /// <param name="state">Helper only: file that remembers the originals, so a killed helper can still put them back.</param>
    /// <param name="write">Tests only: sees each write to the graphics card's fan curve files, which a plain file would not keep.</param>
    public LinuxBackend(string root = "/", IReadOnlyDictionary<string, string>? names = null, Func<string, string?>? remote = null,
        bool canWrite = true, string? state = null, Action<string>? log = null, Action<string, string>? write = null)
    {
        _write = write ?? Sys.Write;
        (_root, _names, _remote, _canWrite, _state, _log) = (root, names, remote, canWrite, state, log);
        _nv = new LinuxNvml(root, log);
        var chips = Chips();
        _cpuTemps = FindCpuTemps(chips);
        // With an AMD card and an AMD processor's own graphics, the one with a fan is the card.
        _gpuDir = chips.Where(c => IsGpu(c.Name))
            .OrderByDescending(c => File.Exists(Path.Combine(c.Dir, "fan1_input"))).Select(c => c.Dir).FirstOrDefault();
        foreach (var c in chips) FindFans(c.Dir, c.Name, c.Id);
        var nvFans = _nv.FanCount();
        for (var i = 0; i < nvFans; i++)
            // Without an RPM reading the fan test cannot find its stall speed, so leave such a fan to the driver.
            _fans.Add(new Fan($"nvidia/fan{i}", nvFans == 1 ? "GPU Fan" : $"GPU Fan {i + 1}", FanKind.Gpu, "", i, _nv.ReadFan(i).Rpm is not null, i));

        if (_cpuTemps.Length == 0) _diag.Add("No CPU temperature found. Run: sudo modprobe coretemp (Intel) or sudo modprobe k10temp (AMD).");
        if (_fans.Count == 0) _diag.Add("No fans found. On a desktop run sudo sensors-detect (package lm-sensors); many laptops hide their fans from the system.");
        else if (!_fans.Any(f => f.Pwm || f.NeedsOverdrive)) _diag.Add("This PC shows its fan speeds but does not let programs change them.");
        else if (!canWrite && _fans.Any(f => f.Pwm)) _diag.Add("The helper that moves the fans is not running, so the fans stay automatic. Run: sudo systemctl "
            // The Arch package has one service per user id; install.sh writes a single one.
            + (File.Exists("/usr/lib/systemd/system/pc-monitor-helper@.service") ? "enable --now pc-monitor-helper@$(id -u)" : "start pc-monitor-helper") + ", then restart PC Monitor.");
        // The kernel's nct6683 driver calls its chip nct6687 too, but the device keeps the driver's name.
        if (_fans.Any(f => !f.Pwm && f.Id.Contains("nct6683")))
            _diag.Add("The case fans are read only because Linux loaded the driver nct6683. Many MSI boards need the driver nct6687d instead; see docs/linux.md.");
        if (_fans.Any(f => f.NeedsOverdrive))
            _diag.Add("The AMD graphics card's fan can be controlled only with AMD overdrive on, so it is read only; see docs/linux.md.");
        if (_fans.Any(f => f.Switch))
            _diag.Add("This laptop's fans can only be switched between full speed and automatic. Full mode and the safety rule run them at full speed; "
                + "otherwise the laptop's own fan curve runs them. Auto-configure leaves them out.");
        if (_nv.CardPresent && !_nv.Asleep && _nv.Read() is null && _gpuDir is null)
            _diag.Add("The NVIDIA card has no sensors without NVIDIA's own driver; only the CPU temperature is watched.");
        if (state is not null) RecoverState();
    }

    public IReadOnlyList<string> Diagnostics => _diag;

    public IReadOnlyList<FanChannel> Fans
    {
        get
        {
            lock (_lock)
                return _fans.Select(f => new FanChannel(f.Id, _names?.TryGetValue(f.Id, out var n) == true ? n : f.Name, f.Kind,
                    _canWrite && f.Pwm && _refused.GetValueOrDefault(f.Id) < GiveUpAfter, f.Switch)).ToList();
        }
    }

    public bool HasGpu => _nv.CardPresent && _nvSeen ? !_nv.Asleep : _gpuDir is not null && !AmdAsleep;

    private bool AmdAsleep => Sys.Text(Path.Combine(_gpuDir!, "device/power/runtime_status")) == "suspended";

    private static bool IsGpu(string chip) => chip is "amdgpu" or "radeon" or "nouveau";

    /// <summary>"AMD Ryzen 5 5600X (12 threads), NVIDIA GeForce RTX 3060", for the language model's boost question.</summary>
    public string Describe()
    {
        var cpu = Sys.Text(Path.Combine(_root, "proc/cpuinfo"))?.Split('\n').FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim();
        return $"{cpu ?? "unknown CPU"} ({Environment.ProcessorCount} threads), {_nv.Name() ?? (_gpuDir is null ? "no separate GPU" : "AMD GPU")}";
    }

    // --- finding things ---

    private List<(string Dir, string Name, string Id)> Chips()
    {
        var list = new List<(string, string, string)>();
        var used = new HashSet<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Path.Combine(_root, "sys/class/hwmon")).OrderBy(d => d.Length).ThenBy(d => d, StringComparer.Ordinal))
            {
                if (Sys.Text(Path.Combine(dir, "name")) is not { Length: > 0 } name) continue;
                // hwmon numbers change between boots; chip name plus device address does not.
                string? dev = null;
                try { dev = new DirectoryInfo(Path.Combine(dir, "device")).ResolveLinkTarget(true)?.Name; } catch { }
                var first = (dev is null || dev == name ? name : name + "-" + dev).Replace(' ', '_');
                var id = first;
                for (var k = 2; !used.Add(id); k++) id = first + "_" + k;
                list.Add((dir, name, id));
            }
        }
        catch (Exception e) { _diag.Add("Could not read the sensors: " + e.Message); }
        return list;
    }

    private string[] FindCpuTemps(List<(string Dir, string Name, string Id)> chips)
    {
        // Tdie before Tctl: on some Ryzens Tctl is 10 to 27 degrees too high on purpose.
        foreach (var (chip, want) in new[] { ("coretemp", "Package id"), ("k10temp", "Tdie"), ("k10temp", "Tctl"), ("zenpower", "Tdie"), ("cpu_thermal", "") })
        {
            var found = chips.Where(c => c.Name == chip).SelectMany(c => Directory.GetFiles(c.Dir, "temp*_input"))
                .Where(f => (Sys.Text(f.Replace("_input", "_label")) ?? "").StartsWith(want)).ToArray();
            if (found.Length > 0) return found;
        }
        try
        {
            return Directory.EnumerateDirectories(Path.Combine(_root, "sys/class/thermal"), "thermal_zone*")
                .Where(z => Sys.Text(Path.Combine(z, "type")) is "x86_pkg_temp" or "cpu-thermal").Select(z => Path.Combine(z, "temp")).ToArray();
        }
        catch { return []; }
    }

    private void FindFans(string dir, string chip, string id)
    {
        var gpu = IsGpu(chip);
        for (var n = 1; n <= 12; n++)
        {
            if (!File.Exists(Path.Combine(dir, $"fan{n}_input"))) continue; // a control without a speed reading cannot be tested for its stall speed
            var name = Sys.Text(Path.Combine(dir, $"fan{n}_label")) is { Length: > 0 } l ? l : gpu ? "GPU Fan" : $"Fan #{n}";
            if (_fans.Any(f => f.Name == name)) name += $" ({chip})";
            var fan = new Fan($"{id}/fan{n}", name, gpu ? FanKind.Gpu : FanKind.Motherboard, dir, n, false);
            // RX 7000 and newer (power controller 13 and up) show a writable pwmN and then refuse every write to it.
            var curve = chip == "amdgpu" && OwnerCanWrite(fan.CurveFile);
            var locked = !curve && chip == "amdgpu" && Sys.Number(Path.Combine(dir, "device/ip_discovery/die/0/MP1/0/major")) >= 13;
            var pwm = !curve && !locked && OwnerCanWrite(Path.Combine(dir, "pwm" + n));
            // ASUS laptops (asus-wmi) have no speed setting, only a switch between full speed and automatic. Other drivers
            // may give pwmN_enable other meanings, so the switch is only trusted on this one.
            var on = !pwm && chip == "asus" && OwnerCanWrite(Path.Combine(dir, $"pwm{n}_enable"));
            _fans.Add(fan with { Pwm = pwm || on || curve, Switch = on, Curve = curve, NeedsOverdrive = locked });
        }
    }

    private static bool OwnerCanWrite(string f)
    {
        try { return File.Exists(f) && (OperatingSystem.IsWindows() || File.GetUnixFileMode(f).HasFlag(UnixFileMode.UserWrite)); } catch { return false; }
    }

    // --- reading ---

    public SensorSnapshot Read()
    {
        var cpu = _cpuTemps.Select(t => Sys.Number(t, 1000)).Max();
        double? gpuT = null, gpuL = null, gpuC = null;
        if (_nv.Read() is { } nv) { (gpuT, gpuL, gpuC) = (nv.TempC, nv.LoadPct, nv.ClockMhz); _nvSeen |= gpuT is not null; }
        else if (!(_nv.CardPresent && _nvSeen) && _gpuDir is not null && !AmdAsleep)
        {
            gpuT = Sys.Number(Path.Combine(_gpuDir, "temp1_input"), 1000);
            gpuL = Sys.Number(Path.Combine(_gpuDir, "device/gpu_busy_percent"));
            gpuC = Sys.Number(Path.Combine(_gpuDir, "freq1_input"), 1e6);
        }
        var rpm = new Dictionary<string, double?>();
        var duty = new Dictionary<string, double?>();
        foreach (var f in _fans)
            if (f.Nv >= 0) { var s = _nv.ReadFan(f.Nv); rpm[f.Id] = s.Rpm; duty[f.Id] = s.DutyPct; }
            // An on/off fan has no duty to show; its speed is in rpm.
            else { rpm[f.Id] = Sys.Number(f.Rpm); duty[f.Id] = f.Switch ? null : Sys.Number(f.File(), 2.55); }
        return new SensorSnapshot(DateTime.UtcNow, cpu, gpuT, CpuLoad(), gpuL, CpuClock(), gpuC, rpm, duty, Ram());
    }

    private double? CpuLoad()
    {
        // user nice system idle iowait irq softirq steal; the first reading only sets the baseline
        var v = Sys.Text(Path.Combine(_root, "proc/stat"))?.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(x => double.TryParse(x, out var d) ? d : 0).ToArray();
        if (v is not { Length: >= 5 }) return null;
        var now = (Idle: v[3] + v[4], Total: v.Sum());
        var last = _stat;
        _stat = now;
        return last is { } l && now.Total > l.Total ? Math.Clamp(100 * (1 - (now.Idle - l.Idle) / (now.Total - l.Total)), 0, 100) : null;
    }

    private double? CpuClock()
    {
        try
        {
            return Directory.EnumerateDirectories(Path.Combine(_root, "sys/devices/system/cpu"), "cpu*")
                .Select(d => Sys.Number(Path.Combine(d, "cpufreq/scaling_cur_freq"), 1000)).Max();
        }
        catch { return null; }
    }

    private double? Ram()
    {
        double? total = null, free = null;
        foreach (var l in Sys.Text(Path.Combine(_root, "proc/meminfo"))?.Split('\n') ?? [])
        {
            double? Kb() => double.TryParse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], out var d) ? d : null;
            if (l.StartsWith("MemTotal:")) total = Kb(); else if (l.StartsWith("MemAvailable:")) free = Kb();
        }
        return total > 0 && free is not null ? 100 * (1 - free / total) : null;
    }

    // --- writing ---

    private Fan Find(string id) => _fans.FirstOrDefault(f => f.Id == id && f.Pwm) ?? throw new ArgumentException("Unknown or read-only fan: " + id);

    public void SetDuty(string fanId, double pct)
    {
        if (!double.IsFinite(pct)) throw new ArgumentOutOfRangeException(nameof(pct));
        pct = Math.Clamp(pct, 0, 100);
        lock (_lock)
        {
            var f = Find(fanId);
            if (!_canWrite || _refused.GetValueOrDefault(fanId) >= GiveUpAfter) return;
            if (_remote is not null) { SetRemote(f, pct); return; }
            if (f.Nv >= 0) { Remember(fanId, new Original(2, 0)); _nv.SetFan(f.Nv, pct); return; }
            if (f.Curve) { SetCurve(f, pct); return; }
            if (f.Switch)
            {
                var want = pct >= 99.5 ? SwitchFull : SwitchAuto;
                // Each write calls into the firmware, so write only when it changes, or when the firmware changed it.
                // Not by the read-back alone: asus-wmi can report 0 for an automatic fan, which would hide a switch that refuses.
                if (_switched.GetValueOrDefault(fanId, -1) == want && Sys.Number(f.File("_enable")) == want) return;
                Sys.Write(f.File("_enable"), want);
                _switched[fanId] = want;
                // Handed back as automatic whatever it read before; a switch that refused changed nothing to hand back.
                Remember(fanId, new Original(SwitchAuto, 0));
                return;
            }
            Remember(fanId, new Original((int?)Sys.Number(f.File("_enable")), (int)(Sys.Number(f.File()) ?? 255)));
            // Checked every time: after sleep many boards quietly go back to automatic.
            if (Sys.Number(f.File("_enable")) is { } e && e != 1) Sys.Write(f.File("_enable"), 1);
            Sys.Write(f.File(), (int)Math.Round(pct * 2.55));
        }
    }

    private void SetCurve(Fan f, double pct)
    {
        var (want, now) = FlatCurve(f, pct);
        var held = _switched.GetValueOrDefault(f.Id, -1);
        // Read back every time, since sleep can reset both. What was never committed is written even if it reads back right.
        var stops = File.Exists(f.ZeroRpmFile) && (held < 0 || Sys.Text(f.ZeroRpmFile)?.Split('\n').ElementAtOrDefault(1)?.Trim() != "0");
        var differs = held != want.Percent || !now.SequenceEqual(want.Points);
        if (!stops && !differs) return;
        // Automatic is the only state to go back to. Remembered before the first write, for a helper killed halfway.
        Remember(f.Id, new Original(2, 0));
        _switched.Remove(f.Id);
        if (stops) Commit(f.ZeroRpmFile, "0");
        if (differs) Commit(f.CurveFile, want.Points);
        _switched[f.Id] = want.Percent;
    }

    /// <summary>The curve that holds one speed at every temperature, as the lines to write, and the curve the card has now.</summary>
    private static ((int Percent, string[] Points) Want, string[] Now) FlatCurve(Fan f, double pct)
    {
        var text = Sys.Text(f.CurveFile) ?? "";
        var now = Regex.Matches(text, @"^(\d+): (\d+)C (\d+)%", RegexOptions.Multiline)
            .Select(m => $"{m.Groups[1]} {m.Groups[2]} {m.Groups[3]}").ToArray();
        var temp = Regex.Match(text, @"hotspot temp\): (\d+)C (\d+)C");
        var speed = Regex.Match(text, @"fan speed\): (\d+)% (\d+)%");
        if (now.Length == 0 || !temp.Success || !speed.Success) throw new IOException("Cannot read the fan curve in " + f.CurveFile);
        static int Value(Match m, int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        var percent = Math.Clamp((int)Math.Round(pct), Value(speed, 1), Value(speed, 2));
        var (low, high) = (Value(temp, 1), Value(temp, 2));
        var points = Enumerable.Range(0, now.Length).Select(i => FormattableString.Invariant(
            $"{i} {(int)Math.Round(low + (high - low) * (double)i / Math.Max(1, now.Length - 1))} {percent}")).ToArray();
        return ((percent, points), now);
    }

    /// <summary>The card takes a change in two steps: the new values, each in its own write, then "c" to apply them.</summary>
    private void Commit(string file, params string[] values)
    {
        foreach (var v in values) _write(file, v);
        _write(file, "c");
    }

    private void SetRemote(Fan f, double pct)
    {
        var err = _remote!(FormattableString.Invariant($"duty {f.Id} {pct:0.##}"));
        if (err is null) { _refused.Remove(f.Id); return; }
        if (err.StartsWith(HelperClient.Lost)) throw new IOException(err); // no helper: it already made the fans automatic, and we keep trying
        // Some boards and laptops show a control and then refuse it. Such a fan stays automatic instead of
        // failing every tick, which would hold all the other fans at 100%.
        if ((_refused[f.Id] = _refused.GetValueOrDefault(f.Id) + 1) < GiveUpAfter) throw new IOException(err);
        _diag.Add($"{f.Name} refuses to be controlled and stays automatic ({err}).");
        _log?.Invoke(_diag[^1]);
        _remote("auto " + f.Id);
    }

    public void RestoreDefault(string fanId)
    {
        lock (_lock)
        {
            if (_remote is not null)
            {
                if (_canWrite && _remote("auto " + fanId) is { } err) throw new IOException(err);
                return;
            }
            if (_originals.TryGetValue(fanId, out var o)) { PutBack(Find(fanId), o, false); Forget(fanId); }
        }
    }

    /// <summary>The app vanished or hung: automatic where the fan was automatic, full speed where nothing else would watch it.</summary>
    public void FailSafe()
    {
        lock (_lock)
            foreach (var (id, o) in _originals.ToList())
                try { PutBack(Find(id), o, true); Forget(id); } catch (Exception e) { _log?.Invoke($"{id}: {e.Message}"); }
    }

    public bool Holding { get { lock (_lock) return _originals.Count > 0; } }

    private void PutBack(Fan f, Original o, bool failSafe)
    {
        if (f.Nv >= 0) { _nv.AutoFan(f.Nv); return; }
        if (f.Curve)
        {
            _switched.Remove(f.Id);
            try { Commit(f.CurveFile, "r"); }
            catch { Commit(f.CurveFile, FlatCurve(f, 100).Want.Points); throw; }
            finally { if (File.Exists(f.ZeroRpmFile)) Commit(f.ZeroRpmFile, "r"); }
            return;
        }
        try
        {
            if (o.Automatic) Sys.Write(f.File("_enable"), o.Enable!.Value);
            else Sys.Write(f.File(), failSafe ? 255 : o.Pwm);
        }
        catch
        {
            if (f.Switch) Sys.Write(f.File("_enable"), SwitchFull); else Sys.Write(f.File(), 255);
            throw;
        }
    }

    private void Remember(string id, Original o) { if (_originals.TryAdd(id, o)) SaveState(); }
    private void Forget(string id) { _originals.Remove(id); _switched.Remove(id); SaveState(); }

    private void SaveState()
    {
        if (_state is null) return;
        File.WriteAllLines(_state + ".new", _originals.Select(o => $"{o.Key}\t{o.Value.Enable?.ToString() ?? "-"}\t{o.Value.Pwm}"));
        File.Move(_state + ".new", _state, true);
    }

    private void RecoverState()
    {
        if (!File.Exists(_state)) return;
        foreach (var p in File.ReadAllLines(_state!).Select(l => l.Split('\t')))
            if (p.Length == 3 && int.TryParse(p[2], out var pwm) && _fans.Any(f => f.Id == p[0] && f.Pwm))
                _originals[p[0]] = new Original(int.TryParse(p[1], out var e) ? e : null, pwm);
        if (_originals.Count > 0) { _log?.Invoke("Putting the fans back after an unclean stop."); FailSafe(); }
    }

    public void Dispose() { if (_remote is null) FailSafe(); }
}
