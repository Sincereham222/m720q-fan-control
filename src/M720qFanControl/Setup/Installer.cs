using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using M720qFanControl.Service;
using Microsoft.Win32;

namespace M720qFanControl.Setup;

/// <summary>
/// Installs/uninstalls the service. Must run elevated. Layout:
///   C:\Program Files\M720qFanControl\   M720qFanControl.exe, LpcIO.bin (admin-only, inherited)
///   C:\ProgramData\M720qFanControl\     config.json, status.json, service.log
/// The data folder is owned by Administrators with inheritance removed: SYSTEM/Administrators full
/// control, Users read. Users may write the contents of config.json only, so they can't plant links
/// or redirect the files the SYSTEM service writes.
/// </summary>
static class Installer
{
    const string LegacyTask = "M720q Fan Control";

    public static bool IsElevated() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static bool ServiceInstalled()
    {
        try { using var sc = new ServiceController(Paths.ServiceName); _ = sc.Status; return true; }
        catch (InvalidOperationException) { return false; }
    }

    public static int Install(Action<string> say)
    {
        if (!IsElevated()) throw new InvalidOperationException("Run the installer as administrator.");
        if (!FanController.IsSupportedModel(out var model))
            throw new InvalidOperationException($"This tool only supports the Lenovo ThinkCentre M720q (found {model}).");
        if (!Nct6686.PawnIOInstalled) throw new InvalidOperationException("PawnIO is not installed. Get it from https://pawnio.eu/ and retry.");

        var srcDir = AppContext.BaseDirectory;
        var srcExe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find own executable");
        var srcBin = Path.Combine(srcDir, "LpcIO.bin");
        if (!File.Exists(srcBin)) throw new InvalidOperationException("LpcIO.bin is missing next to the program.");

        // 1. stop whatever is running now (new service, or the old PowerShell version)
        StopService(say);
        RemoveLegacy(say);
        if (!SamePath(srcDir, Paths.InstallDir)) KillOtherInstances(say, installedOnly: true);

        // 2. program files
        if (Paths.IsReparsePoint(Paths.InstallDir)) throw new InvalidOperationException($"{Paths.InstallDir} is a link/junction; remove it and retry.");
        Directory.CreateDirectory(Paths.InstallDir);
        if (!SamePath(srcDir, Paths.InstallDir))
        {
            CopyWithRetry(srcExe, Paths.InstalledExe);
            CopyWithRetry(srcBin, Path.Combine(Paths.InstallDir, "LpcIO.bin"));
            say($"Copied program to {Paths.InstallDir}");
        }

        // 3. data folder with a locked-down ACL; keep a valid config
        string? saved = null;
        if (Directory.Exists(Paths.DataDir) || File.Exists(Paths.DataDir))
        {
            if (Paths.IsReparsePoint(Paths.DataDir)) throw new InvalidOperationException($"{Paths.DataDir} is a link/junction; remove it and retry.");
            try
            {
                if (!Paths.IsReparsePoint(Paths.Config) && new FileInfo(Paths.Config) is { Exists: true, Length: <= FanConfig.MaxBytes })
                {
                    var text = File.ReadAllText(Paths.Config);
                    FanConfig.Parse(text);
                    saved = text;
                }
            }
            catch { saved = null; }
        }
        else Directory.CreateDirectory(Paths.DataDir);

        Run("icacls.exe", $"\"{Paths.DataDir}\" /setowner *S-1-5-32-544 /Q");
        if (Run("icacls.exe", $"\"{Paths.DataDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX /Q") != 0)
            throw new InvalidOperationException("Failed to set data folder permissions");
        // users can no longer add anything; remove whatever is there (stale files, planted links)
        foreach (var child in Directory.EnumerateFileSystemEntries(Paths.DataDir)) RemoveTree(child);
        File.WriteAllText(Paths.Config, saved ?? new FanConfig().ToJson());
        Run("icacls.exe", $"\"{Paths.Config}\" /grant *S-1-5-32-545:(R,W) /Q");
        say(saved != null ? "Kept existing settings" : "Wrote default settings");

        // 4. service
        var bin = $"\\\"{Paths.InstalledExe}\\\" --service";
        if (ServiceInstalled())
            Check(Run("sc.exe", $"config {Paths.ServiceName} binPath= \"{bin}\" start= auto obj= LocalSystem DisplayName= \"{Paths.ServiceDisplayName}\""), "sc config");
        else
            Check(Run("sc.exe", $"create {Paths.ServiceName} binPath= \"{bin}\" start= auto obj= LocalSystem DisplayName= \"{Paths.ServiceDisplayName}\""), "sc create");
        Run("sc.exe", $"description {Paths.ServiceName} \"Drives the ThinkCentre M720q CPU fan from a temperature curve (NCT6686D via PawnIO).\"");
        Run("sc.exe", $"failure {Paths.ServiceName} reset= 86400 actions= restart/5000/restart/15000/restart/60000");
        using (var sc = new ServiceController(Paths.ServiceName))
        {
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
        }
        say("Service installed and running");

        // 5. tray at logon for the user who ran the installer
        SetRunAtLogon(true);
        return 0;
    }

    public static int Uninstall(Action<string> say)
    {
        if (!IsElevated()) throw new InvalidOperationException("Run the uninstaller as administrator.");
        StopService(say);   // the service hands the fan back to the BIOS when it stops
        if (ServiceInstalled()) { Run("sc.exe", $"delete {Paths.ServiceName}"); say("Service removed"); }
        RemoveLegacy(say);
        KillOtherInstances(say, installedOnly: false);
        SetRunAtLogon(false);

        if (Directory.Exists(Paths.DataDir)) RemoveTree(Paths.DataDir);
        if (Directory.Exists(Paths.InstallDir))
        {
            if (SamePath(AppContext.BaseDirectory, Paths.InstallDir))
            {
                // can't delete our own running exe: let cmd remove the folder once we've exited
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & rmdir /s /q \"{Paths.InstallDir}\"")
                { CreateNoWindow = true, UseShellExecute = false });
            }
            else RemoveTree(Paths.InstallDir);
        }
        say("Uninstalled");
        return 0;
    }

    // ---------- helpers ----------

    public static bool RunAtLogon
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            return k?.GetValue(Paths.RunValueName) is string;
        }
    }

    public static void SetRunAtLogon(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (on) k.SetValue(Paths.RunValueName, $"\"{Paths.InstalledExe}\"");
        else k.DeleteValue(Paths.RunValueName, false);
    }

    static void StopService(Action<string> say)
    {
        if (!ServiceInstalled()) return;
        using var sc = new ServiceController(Paths.ServiceName);
        if (sc.Status is ServiceControllerStatus.Stopped) return;
        say("Stopping service (fan returns to BIOS control)...");
        try { sc.Stop(); } catch (InvalidOperationException) { }
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
    }

    /// <summary>Removes the PowerShell version (scheduled task, scripts, Startup shortcut, tray).</summary>
    static void RemoveLegacy(Action<string> say)
    {
        if (Run("schtasks.exe", $"/Query /TN \"{LegacyTask}\"") == 0)
        {
            Run("schtasks.exe", $"/End /TN \"{LegacyTask}\"");
            Run("schtasks.exe", $"/Delete /TN \"{LegacyTask}\" /F");
            say("Removed the old PowerShell scheduled task");
            Thread.Sleep(1500);
        }
        Run("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='powershell.exe'\\\" | " +
            "Where-Object { $_.CommandLine -like '*M720qFanControl\\fan-*.ps1*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }\"");
        foreach (var f in new[] { "fan-service.ps1", "fan-tray.ps1", "install.ps1", "uninstall.ps1" })
        {
            var p = Path.Combine(Paths.InstallDir, f);
            if (File.Exists(p) && !Paths.IsReparsePoint(p)) File.Delete(p);
        }
        var tmp = Path.Combine(Paths.InstallDir, "tmp");
        if (Directory.Exists(tmp)) RemoveTree(tmp);
        var lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "M720q Fan Tray.lnk");
        if (File.Exists(lnk)) { File.Delete(lnk); say("Removed the old tray Startup shortcut"); }
    }

    /// <param name="installedOnly">Only instances running from the install folder (they lock the files being replaced).</param>
    static void KillOtherInstances(Action<string> say, bool installedOnly)
    {
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Paths.ExeName)))
        {
            using (p)
            {
                if (p.Id == self) continue;
                try
                {
                    if (installedOnly && !SamePath(p.MainModule?.FileName ?? "", Paths.InstalledExe)) continue;
                    p.Kill(); p.WaitForExit(3000); say($"Closed running tray (pid {p.Id})");
                }
                catch { }
            }
        }
    }

    static void CopyWithRetry(string from, string to)
    {
        for (int i = 0; ; i++)
        {
            try { File.Copy(from, to, overwrite: true); return; }
            catch (IOException) when (i < 10) { Thread.Sleep(500); }
        }
    }

    /// <summary>Deletes without following links: reparse points are unlinked, only real folders are recursed.</summary>
    static void RemoveTree(string path)
    {
        var attr = File.GetAttributes(path);
        bool isDir = (attr & FileAttributes.Directory) != 0;
        if ((attr & FileAttributes.ReparsePoint) != 0)
        {
            if (isDir) Directory.Delete(path, false); else File.Delete(path);
            return;
        }
        if (isDir)
        {
            foreach (var c in Directory.EnumerateFileSystemEntries(path)) RemoveTree(c);
            Directory.Delete(path, false);
        }
        else
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    static int Run(string exe, string args)
    {
        var path = Path.Combine(Environment.SystemDirectory, exe);
        if (exe == "powershell.exe") path = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        using var p = Process.Start(new ProcessStartInfo(path, args)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }

    static void Check(int code, string what)
    {
        if (code != 0) throw new InvalidOperationException($"{what} failed (exit code {code})");
    }
}
