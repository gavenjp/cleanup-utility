namespace CleanupUtility.Core;

/// <summary>Human-readable sizes and ages.</summary>
public static class Fmt
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Size(long bytes)
    {
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < Units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.0} {Units[i]}";
    }

    public static string Span(double days) =>
        days < 60 ? $"{(int)days} days"
        : days < 730 ? $"{(int)(days / 30.4)} months"
        : $"{days / 365.25:0.#} years";

    public static string Ago(DateTime utc)
    {
        if (utc.Year < 1990) return "unknown";
        var days = (DateTime.UtcNow - utc).TotalDays;
        return days < 1 ? "today" : Span(days) + " ago";
    }
}
