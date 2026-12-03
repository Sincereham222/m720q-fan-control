using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace M720qFanControl;

sealed class ConfigException(string message) : Exception(message);

/// <summary>
/// config.json. Users can edit this file, so the service treats it as untrusted: <see cref="Parse"/>
/// accepts plain JSON only and checks and clamps every value.
/// </summary>
sealed partial class FanConfig
{
    public const int MaxBytes = 64 * 1024;
    public const int MaxPoints = 16;
    public const int MaxProfiles = 32;
    public const double MinDutyLow = 20, MinDutyHigh = 60, EmergencyLow = 60, EmergencyHigh = 95;
    public const double CurveTempLow = 0, CurveTempHigh = 110;
    public static readonly string[] BuiltInProfiles = ["silent", "balanced", "performance"];

    public string Mode = "curve";           // auto | curve | fixed
    public string Profile = "balanced";
    public double FixedPercent = 50;
    public double MinPercent = 25;
    public double EmergencyTemp = 90;
    public double PollSeconds = 2;
    public Dictionary<string, List<double[]>> Profiles = DefaultProfiles();

    public List<double[]>? ActiveCurve => Mode == "curve" && Profiles.TryGetValue(Profile, out var c) ? c : null;

    public static Dictionary<string, List<double[]>> DefaultProfiles() => new()
    {
        ["silent"] = [[50, 25], [65, 32], [75, 50], [85, 80], [92, 100]],
        ["balanced"] = [[45, 28], [60, 38], [70, 55], [80, 75], [88, 100]],
        ["performance"] = [[40, 40], [55, 55], [65, 70], [75, 90], [82, 100]],
    };

    /// <summary>What the service uses before it has read a valid config: BIOS control.</summary>
    public static FanConfig Fallback() => new() { Mode = "auto" };

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex ProfileNameRegex();

    public static bool IsValidProfileName(string name) => ProfileNameRegex().IsMatch(name);

    /// <summary>Linear interpolation; flat before the first and after the last point.</summary>
    public static double Evaluate(IReadOnlyList<double[]> curve, double t)
    {
        if (t <= curve[0][0]) return curve[0][1];
        for (int i = 1; i < curve.Count; i++)
        {
            if (t <= curve[i][0])
            {
                var a = curve[i - 1]; var b = curve[i];
                return b[0] == a[0] ? b[1] : a[1] + (b[1] - a[1]) * (t - a[0]) / (b[0] - a[0]);
            }
        }
        return curve[^1][1];
    }

    // ---------------- parsing (untrusted input) ----------------

    public static FanConfig Load(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new ConfigException("config.json is missing");
        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) throw new ConfigException("config.json is a link");
        if (fi.Length > MaxBytes) throw new ConfigException("config.json is too large");
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[MaxBytes + 1];
        int n = 0, r;
        while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
        if (n > MaxBytes) throw new ConfigException("config.json is too large");
        return Parse(Encoding.UTF8.GetString(buf, 0, n));
    }

    public static FanConfig Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e) { throw new ConfigException("not valid JSON: " + e.Message); }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new ConfigException("config must be a JSON object");
            var c = new FanConfig();

            c.Mode = GetString(root, "mode") ?? "curve";
            if (c.Mode is not ("auto" or "curve" or "fixed")) throw new ConfigException("mode must be auto, curve or fixed");
            c.FixedPercent = Clamp(GetNumber(root, "fixedPercent", 50), 0, 100);
            c.MinPercent = Clamp(GetNumber(root, "minPercent", 25), MinDutyLow, MinDutyHigh);
            c.EmergencyTemp = Clamp(GetNumber(root, "emergencyTemp", 90), EmergencyLow, EmergencyHigh);
            c.PollSeconds = Clamp(GetNumber(root, "pollSeconds", 2), 1, 10);

            c.Profiles = [];
            if (root.TryGetProperty("profiles", out var profiles))
            {
                if (profiles.ValueKind != JsonValueKind.Object) throw new ConfigException("profiles must be an object");
                foreach (var p in profiles.EnumerateObject())
                {
                    if (!IsValidProfileName(p.Name)) throw new ConfigException("profile name must be 1-32 letters, digits, _ or -");
                    if (c.Profiles.Count >= MaxProfiles) throw new ConfigException($"at most {MaxProfiles} profiles");
                    c.Profiles[p.Name] = ParseCurve(p.Value, p.Name);
                }
            }

            c.Profile = GetString(root, "profile") ?? "balanced";
            if (c.Mode == "curve")
            {
                if (!IsValidProfileName(c.Profile)) throw new ConfigException("profile name must be 1-32 letters, digits, _ or -");
                if (!c.Profiles.ContainsKey(c.Profile)) throw new ConfigException($"profile '{c.Profile}' not found");
            }
            return c;
        }
    }

    static List<double[]> ParseCurve(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Array) throw new ConfigException($"profile '{name}' must be a list of [tempC, percent] points");
        var pts = new List<double[]>();
        foreach (var p in e.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 2) throw new ConfigException("each curve point must be [tempC, percent]");
            pts.Add([Clamp(ToNumber(p[0], "curve temp"), CurveTempLow, CurveTempHigh), Clamp(ToNumber(p[1], "curve percent"), 0, 100)]);
            if (pts.Count > MaxPoints) break;
        }
        if (pts.Count < 2 || pts.Count > MaxPoints) throw new ConfigException($"curve needs 2-{MaxPoints} points");
        pts.Sort((a, b) => a[0].CompareTo(b[0]));
        return pts;
    }

    static string? GetString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw new ConfigException($"{name} must be a string");
        return v.GetString();
    }

    static double GetNumber(JsonElement root, string name, double fallback) =>
        root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? ToNumber(v, name) : fallback;

    static double ToNumber(JsonElement v, string name)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var d) || !double.IsFinite(d))
            throw new ConfigException($"{name} is not a number");
        return d;
    }

    public static double Clamp(double v, double lo, double hi) => Math.Min(hi, Math.Max(lo, v));

    // ---------------- writing ----------------

    public string ToJson()
    {
        static string N(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);
        static string S(string s) => JsonSerializer.Serialize(s);
        var sb = new StringBuilder();
        sb.Append("{\n");
        sb.Append($"  \"mode\": {S(Mode)},\n");
        sb.Append($"  \"profile\": {S(Profile)},\n");
        sb.Append($"  \"fixedPercent\": {N(FixedPercent)},\n");
        sb.Append($"  \"minPercent\": {N(MinPercent)},\n");
        sb.Append($"  \"emergencyTemp\": {N(EmergencyTemp)},\n");
        sb.Append($"  \"pollSeconds\": {N(PollSeconds)},\n");
        sb.Append("  \"profiles\": {\n");
        int i = 0;
        foreach (var (name, pts) in Profiles)
        {
            sb.Append($"    {S(name)}: [");
            sb.Append(string.Join(", ", pts.Select(p => $"[{N(p[0])}, {N(p[1])}]")));
            sb.Append(++i < Profiles.Count ? "],\n" : "]\n");
        }
        sb.Append("  }\n}\n");
        return sb.ToString();
    }

    public FanConfig Clone() => Parse(ToJson());
}
