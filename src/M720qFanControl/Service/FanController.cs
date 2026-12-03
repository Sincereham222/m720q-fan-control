using Microsoft.Win32;

namespace M720qFanControl.Service;

/// <summary>
/// The control loop. Reads config.json, applies the curve/fixed duty and writes status.json.
/// The fan goes back to BIOS control in mode "auto", on stop, after repeated sensor errors,
/// and if it reports 0 RPM for about 10 s while under manual control.
/// </summary>
sealed class FanController(Action<string> log)
{
    public static bool IsSupportedModel(out string description)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        var family = k?.GetValue("SystemFamily") as string ?? "";
        var version = k?.GetValue("SystemVersion") as string ?? "";
        description = $"'{family}' / '{version}'";
        return family.Contains("ThinkCentre M720q", StringComparison.OrdinalIgnoreCase)
            || version.Contains("ThinkCentre M720q", StringComparison.OrdinalIgnoreCase);
    }

    /// <returns>0 for a clean stop or an unsupported system (don't restart), 1 for a failure (restart).</returns>
    public int Run(CancellationToken ct)
    {
        if (Paths.IsReparsePoint(Paths.DataDir)) { log($"{Paths.DataDir} is a link/junction; refusing to run"); return 1; }
        if (!IsSupportedModel(out var model))
        {
            log($"Unsupported system ({model}); this service only supports the ThinkCentre M720q. Exiting without touching hardware.");
            return 0;
        }
        if (!Nct6686.PawnIOInstalled) { log("PawnIO is not installed (https://pawnio.eu/)"); return 1; }

        Nct6686 chip;
        try { chip = new Nct6686(Path.Combine(AppContext.BaseDirectory, "LpcIO.bin")); }
        catch (Exception e) { log("FATAL: " + e.Message); return 1; }

        using var _ = chip;
        using var wake = new AutoResetEvent(false);
        using var watcher = new FileSystemWatcher(Paths.DataDir, "config.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        watcher.Changed += (_, _) => wake.Set();
        watcher.Created += (_, _) => wake.Set();
        watcher.EnableRaisingEvents = true;

        log($"Chip NCT6686D ID 0x{chip.ChipId:X4}, HWM base 0x{chip.Base:X4}");
        bool owned = false;
        int originalDuty = 0xB2;
        try
        {
            var (m, d) = chip.ReadControl();
            if ((m & 0x02) == 0) originalDuty = d;   // only trust 0xA29 as the BIOS value when not already manual
            log($"Start: 0xA00=0x{m:X2} 0xA29=0x{d:X2}");

            FanConfig? cfg = null;
            DateTime stamp = DateTime.MinValue;
            double? tempUsed = null;
            bool emergency = false, stalled = false;
            int lastRaw = -1, fails = 0, stallTicks = 0, ticksSinceWrite = 0;
            string note = "";

            while (!ct.IsCancellationRequested)
            {
                // reload config when it changes; on error keep the previous settings and retry next tick
                try
                {
                    var fi = new FileInfo(Paths.Config);
                    if (!fi.Exists) throw new ConfigException("config.json is missing (run the installer)");
                    if (fi.LastWriteTimeUtc != stamp)
                    {
                        FanConfig next;
                        try { next = FanConfig.Load(Paths.Config); }
                        catch (ConfigException) { Thread.Sleep(150); next = FanConfig.Load(Paths.Config); } // may have caught a write in progress
                        cfg = next; stamp = fi.LastWriteTimeUtc;
                        lastRaw = -1; note = ""; stalled = false; stallTicks = 0;
                        log($"Config: mode={cfg.Mode} profile={(cfg.Mode == "curve" ? cfg.Profile : "")} fixed={cfg.FixedPercent} min={cfg.MinPercent} emergency={cfg.EmergencyTemp}");
                    }
                }
                catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException)
                {
                    var msg = "config error (keeping previous settings): " + e.Message;
                    cfg ??= FanConfig.Fallback();
                    if (msg != note) log(msg);
                    note = msg;
                }
                cfg ??= FanConfig.Fallback();

                Sensors s;
                try
                {
                    s = chip.ReadSensors();
                    if (s.Cpu < 5 || s.Cpu > 120) throw new InvalidDataException($"implausible CPU temp {s.Cpu}");
                    fails = 0;
                }
                catch (Exception e)
                {
                    fails++;
                    log($"sensor read failed ({fails}): {e.Message}");
                    if (fails >= 3) throw;
                    ct.WaitHandle.WaitOne(1000);
                    continue;
                }

                // temperature fed into the curve: rises immediately, falls at most 1 C per tick
                tempUsed = tempUsed is null || s.Cpu >= tempUsed ? s.Cpu : Math.Max(s.Cpu, tempUsed.Value - 1);

                if (s.Cpu >= cfg.EmergencyTemp)
                {
                    if (!emergency) log($"EMERGENCY: CPU {s.Cpu} C");
                    emergency = true;
                }
                else if (s.Cpu < cfg.EmergencyTemp - 5) emergency = false;

                // stall guard
                stallTicks = owned && s.Rpm == 0 ? stallTicks + 1 : 0;
                if (stallTicks >= Math.Ceiling(10 / cfg.PollSeconds) && !stalled)
                {
                    stalled = true;
                    log("Fan reports 0 RPM under manual control; returning it to BIOS until the config changes");
                    note = "fan stalled under manual control; BIOS in control until settings change";
                }

                double? target = null;
                if (stalled) target = null;
                else if (emergency) target = 100;
                else if (cfg.Mode == "fixed") target = cfg.FixedPercent;
                else if (cfg.ActiveCurve is { } curve) target = FanConfig.Evaluate(curve, tempUsed.Value);

                if (target is null)
                {
                    if (owned || (s.ModeReg & 0x02) != 0)
                    {
                        chip.RestoreBios(originalDuty, force: false);
                        owned = false; lastRaw = -1;
                        log("Returned fan to BIOS control");
                    }
                }
                else
                {
                    target = Math.Max(cfg.MinPercent, Math.Min(100, target.Value));
                    int raw = (int)Math.Round(target.Value * 2.55);
                    ticksSinceWrite++;
                    // the duty readback (0x161) ramps for a few seconds after a write, so only judge it once settled
                    bool drift = (s.ModeReg & 0x02) == 0 || (Math.Abs(s.DutyRaw - raw) > 3 && lastRaw == raw && ticksSinceWrite > 3);
                    if (raw != lastRaw || drift)
                    {
                        if (drift && owned) log($"Re-applying (mode=0x{s.ModeReg:X2} duty={s.DutyRaw} want {raw})");
                        // avoid tiny writes: only change when >= 2 raw steps or forced
                        if (drift || lastRaw < 0 || Math.Abs(raw - lastRaw) >= 2 || emergency)
                        {
                            chip.SetManualDuty(raw);
                            owned = true; lastRaw = raw; ticksSinceWrite = 0;
                        }
                    }
                }

                WriteStatus(new FanStatus
                {
                    Time = DateTime.Now,
                    Cpu = s.Cpu, CpuHot = s.CpuHot, Ambient = s.Ambient, Rpm = s.Rpm,
                    DutyPercent = Math.Round(s.DutyRaw / 2.55),
                    Control = owned ? "manual" : "bios",
                    Mode = cfg.Mode, Profile = cfg.Mode == "curve" ? cfg.Profile : "",
                    TargetPercent = target is null ? null : Math.Round(target.Value, 1),
                    CurveTemp = tempUsed, Emergency = emergency, Note = note, PollSeconds = cfg.PollSeconds,
                });

                WaitHandle.WaitAny([wake, ct.WaitHandle], TimeSpan.FromSeconds(cfg.PollSeconds));
            }
            return 0;
        }
        catch (Exception e)
        {
            log("FATAL: " + e.Message);
            return 1;
        }
        finally
        {
            if (owned)
            {
                try { chip.RestoreBios(originalDuty, force: true, log); log("Stop: returned fan to BIOS control"); }
                catch (Exception e) { log("Stop: restore failed: " + e.Message); }
            }
        }
    }

    static void WriteStatus(FanStatus status)
    {
        try
        {
            var tmp = Paths.Status + ".tmp";
            File.WriteAllText(tmp, status.ToJson());
            File.Move(tmp, Paths.Status, overwrite: true);
        }
        catch { /* the tray tolerates a missed update */ }
    }
}
