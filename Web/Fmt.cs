using System.Globalization;

namespace LoggingWayMaster.Web;

// Everything rendered into markup goes through here, so SVG coordinates and CSS widths
// never pick up a decimal comma from the server's culture
public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string F(double v) => v.ToString("0.##", Inv);
    public static string N0(double v) => v.ToString("N0", Inv);
    public static string N1(double v) => v.ToString("N1", Inv);
    public static string Pct(double ratio) => (ratio * 100).ToString("0.0", Inv) + "%";
    public static string Time(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";
    public static string Seconds(double seconds) => seconds.ToString("0.0", Inv) + "s";

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1L << 30 => N1(bytes / (double)(1L << 30)) + " GB",
        >= 1L << 20 => N1(bytes / (double)(1L << 20)) + " MB",
        _ => N1(bytes / 1024.0) + " KB",
    };

    // 1st, 2nd, 3rd, 11th...
    public static string Ordinal(double value)
    {
        var n = (int)Math.Floor(value);
        var suffix = (n % 100) is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return n.ToString(Inv) + suffix;
    }

    public static string Day(DateTime utc) => utc.ToString("MMM d, yyyy", Inv);

    public static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span.TotalMinutes < 60) return $"{Math.Max(1, (int)span.TotalMinutes)}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays}d ago";
        return utc.ToString("MMM d", Inv);
    }

    // fflogs style colour bands, the vocabulary FFXIV players already read parses in
    public static string ParseClass(double percentile) => percentile switch
    {
        >= 100 => "p-gold",
        >= 99 => "p-pink",
        >= 95 => "p-orange",
        >= 75 => "p-purple",
        >= 50 => "p-blue",
        >= 25 => "p-green",
        _ => "p-grey",
    };

    // The same bands and app.css's accent as hex, for what CSS does not reach (link embeds)
    public const string Accent = "#8b7bff";
    public static string ParseColor(double percentile) => ParseClass(percentile) switch
    {
        "p-gold" => "#e5cc80",
        "p-pink" => "#e268a8",
        "p-orange" => "#ff8000",
        "p-purple" => "#b35cff",
        "p-blue" => "#3b8cff",
        "p-green" => "#1eff00",
        _ => "#9d9d9d",
    };

    public static double Percentile(long rank, long total) =>
        total <= 1 ? 100 : Math.Floor(100.0 * (total - rank) / (total - 1));
}
