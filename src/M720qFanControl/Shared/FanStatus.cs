using System.Text.Json;
using System.Text.Json.Serialization;

namespace M720qFanControl;

/// <summary>status.json, written by the service on every poll and read by the tray.</summary>
sealed class FanStatus
{
    public DateTime Time { get; set; }
    public double Cpu { get; set; }
    public double CpuHot { get; set; }
    public double Ambient { get; set; }
    public int Rpm { get; set; }
    public double DutyPercent { get; set; }
    public string Control { get; set; } = "bios";      // bios | manual
    public string Mode { get; set; } = "auto";
    public string Profile { get; set; } = "";
    public double? TargetPercent { get; set; }
    public double? CurveTemp { get; set; }              // smoothed temperature fed into the curve
    public bool Emergency { get; set; }
    public string Note { get; set; } = "";
    public double PollSeconds { get; set; } = 2;

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static FanStatus? TryRead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > 64 * 1024) return null;
            return JsonSerializer.Deserialize<FanStatus>(fs, Options);
        }
        catch { return null; }
    }
}
