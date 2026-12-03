using System.Runtime.InteropServices;
using System.ServiceProcess;
using M720qFanControl.Service;
using M720qFanControl.Setup;
using M720qFanControl.Tray;

namespace M720qFanControl;

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    [STAThread]
    static int Main(string[] args)
    {
        var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        bool gui = args.Contains("--gui", StringComparer.OrdinalIgnoreCase);
        switch (cmd)
        {
            case "--service":
                ServiceBase.Run(new FanService());
                return 0;

            case "--run":   // foreground service for testing (elevated console)
            {
                AttachConsole(-1);
                ServiceLog.Echo = Console.WriteLine;
                using var cts = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
                return new FanController(ServiceLog.Write).Run(cts.Token);
            }

            case "--install":
            case "--uninstall":
                return RunSetup(cmd == "--install", gui);

            default:
                ApplicationConfiguration.Initialize();
                Application.SetColorMode(SystemColorMode.Dark);
                using (var single = new Mutex(true, @"Local\M720qFanTray", out bool created))
                {
                    if (!created)
                    {
                        // already running: ask that instance to open its panel
                        AllowSetForegroundWindow(-1);   // let it take focus
                        if (EventWaitHandle.TryOpenExisting(TrayApp.ShowEventName, out var show)) using (show) show.Set();
                        return 0;
                    }
                    Application.Run(new TrayApp(single));
                }
                return 0;
        }
    }

    static int RunSetup(bool install, bool gui)
    {
        if (!gui) AttachConsole(-1);
        var lines = new List<string>();
        void Say(string s) { lines.Add(s); if (!gui) Console.WriteLine(s); }
        try
        {
            return install ? Installer.Install(Say) : Installer.Uninstall(Say);
        }
        catch (Exception e)
        {
            Say("Error: " + e.Message);
            if (gui)
            {
                ApplicationConfiguration.Initialize();
                MessageBox.Show(string.Join(Environment.NewLine, lines), "M720q Fan Control", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
    }
}
