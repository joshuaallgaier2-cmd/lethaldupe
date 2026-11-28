namespace LethalDupe.Core;

public static class ByteSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(ulong bytes)
    {
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        if (unit == 0)
            return $"{bytes} B";
        return $"{value:0.#} {Units[unit]}";
    }

    public static string FormatRate(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond))
            return "—";
        return Format((ulong)bytesPerSecond) + "/s";
    }

    public static string FormatDuration(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;
        if (time.TotalHours >= 1)
            return $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
        return $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }
}

public static class ProgressMath
{
    public static TimeSpan? EstimateRemaining(ulong bytesDone, ulong bytesTotal, TimeSpan elapsed)
    {
        if (bytesDone == 0 || bytesTotal <= bytesDone || elapsed.TotalSeconds < 0.5)
            return null;
        var rate = bytesDone / elapsed.TotalSeconds;
        if (rate <= 0)
            return null;
        var seconds = (bytesTotal - bytesDone) / rate;
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds > TimeSpan.MaxValue.TotalSeconds)
            return null;
        return TimeSpan.FromSeconds(seconds);
    }
}

public static class BarLayout
{
    public static double[] Widths(IReadOnlyList<double> weights, double totalWidth, double minWidth)
    {
        if (weights.Count == 0 || totalWidth <= 0)
            return [];

        var sum = 0d;
        foreach (var weight in weights)
            sum += weight < 0 ? 0 : weight;

        double[] widths;
        if (sum <= 0)
        {
            widths = new double[weights.Count];
            var even = totalWidth / weights.Count;
            for (var i = 0; i < widths.Length; i++)
                widths[i] = even;
            return widths;
        }

        widths = new double[weights.Count];
        for (var i = 0; i < weights.Count; i++)
            widths[i] = Math.Max(0, weights[i]) / sum * totalWidth;

        if (minWidth <= 0 || widths.Length * minWidth > totalWidth + 0.01)
            return widths;

        for (var pass = 0; pass < widths.Length; pass++)
        {
            var deficit = 0d;
            var donors = new List<int>();
            for (var i = 0; i < widths.Length; i++)
            {
                if (widths[i] < minWidth)
                {
                    deficit += minWidth - widths[i];
                    widths[i] = minWidth;
                }
                else
                {
                    donors.Add(i);
                }
            }

            if (deficit <= 0.01)
                break;
            var spare = 0d;
            foreach (var donor in donors)
                spare += widths[donor] - minWidth;
            if (spare <= 0)
                break;
            foreach (var donor in donors)
            {
                var give = deficit * ((widths[donor] - minWidth) / spare);
                widths[donor] -= give;
            }
        }

        var diff = totalWidth - widths.Sum();
        widths[^1] += diff;
        return widths;
    }
}
