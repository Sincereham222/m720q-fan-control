using System.ServiceProcess;

namespace M720qFanControl.Service;

sealed class FanService : ServiceBase
{
    readonly CancellationTokenSource _cts = new();
    Thread? _worker;

    public FanService()
    {
        ServiceName = Paths.ServiceName;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        _worker = new Thread(() =>
        {
            int code = new FanController(ServiceLog.Write).Run(_cts.Token);
            if (_cts.IsCancellationRequested) return;
            if (code == 0) Stop();              // unsupported system: stay stopped
            else Environment.Exit(1);           // failure: the fan is already back on BIOS; let the SCM restart us
        }) { IsBackground = false, Name = "FanController" };
        _worker.Start();
    }

    protected override void OnStop() => Shutdown();
    protected override void OnShutdown() => Shutdown();

    void Shutdown()
    {
        _cts.Cancel();
        if (_worker is { } w && w != Thread.CurrentThread) w.Join(TimeSpan.FromSeconds(15));
    }
}

static class ServiceLog
{
    static readonly object Gate = new();
    public static Action<string>? Echo;

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}";
        Echo?.Invoke(line);
        lock (Gate)
        {
            try
            {
                var fi = new FileInfo(Paths.Log);
                if (fi.Exists && fi.Length > 1024 * 1024) File.Move(Paths.Log, Paths.Log + ".old", overwrite: true);
                File.AppendAllText(Paths.Log, line + Environment.NewLine);
            }
            catch { }
        }
    }
}
