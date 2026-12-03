namespace M720qFanControl;

static class Paths
{
    public const string ServiceName = "M720qFanControl";
    public const string ServiceDisplayName = "M720q Fan Control";
    public const string ExeName = "M720qFanControl.exe";
    public const string RunValueName = "M720qFanTray";

    public static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "M720qFanControl");
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "M720qFanControl");

    public static string InstalledExe => Path.Combine(InstallDir, ExeName);
    public static string Config => Path.Combine(DataDir, "config.json");
    public static string Status => Path.Combine(DataDir, "status.json");
    public static string Log => Path.Combine(DataDir, "service.log");

    public static bool IsReparsePoint(string path) =>
        (File.Exists(path) || Directory.Exists(path)) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
