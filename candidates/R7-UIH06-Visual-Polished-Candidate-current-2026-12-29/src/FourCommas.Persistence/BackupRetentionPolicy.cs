using System.Globalization;

namespace FourCommas.Persistence;

/// <summary>Retains every snapshot in the last 24 hours, one per prior UTC day for 30 days,
/// and one per prior UTC month for 12 months. Only app-owned, timestamped .4cbak files are considered.</summary>
public static class BackupRetentionPolicy
{
    private const string Prefix = "4commas-";
    private const string Extension = ".4cbak";
    private const string TimestampFormat = "yyyyMMdd-HHmmss-fff'Z'";

    public static IReadOnlyList<string> SelectForDeletion(IEnumerable<string> paths, DateTimeOffset nowUtc)
    {
        var now = nowUtc.ToUniversalTime();
        var candidates = paths
            .Select(path => (Path: path, Timestamp: TryGetTimestamp(path)))
            .Where(item => item.Timestamp is not null)
            .Select(item => (item.Path, Timestamp: item.Timestamp!.Value))
            .OrderByDescending(item => item.Timestamp)
            .ToArray();

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var futureDated in candidates.Where(item => item.Timestamp > now))
            keep.Add(futureDated.Path);
        var rollingCutoff = now.AddHours(-24);
        foreach (var item in candidates.Where(item => item.Timestamp >= rollingCutoff && item.Timestamp <= now))
            keep.Add(item.Path);

        var currentDate = DateOnly.FromDateTime(now.UtcDateTime);
        var dailyDates = Enumerable.Range(1, 30).Select(offset => currentDate.AddDays(-offset)).ToHashSet();
        foreach (var item in candidates.Where(item => item.Timestamp < rollingCutoff && dailyDates.Contains(DateOnly.FromDateTime(item.Timestamp.UtcDateTime))))
        {
            var latest = candidates.First(candidate => DateOnly.FromDateTime(candidate.Timestamp.UtcDateTime) == DateOnly.FromDateTime(item.Timestamp.UtcDateTime));
            keep.Add(latest.Path);
        }

        var currentMonth = new DateOnly(currentDate.Year, currentDate.Month, 1);
        var monthlyKeys = Enumerable.Range(1, 12).Select(offset => currentMonth.AddMonths(-offset)).Select(date => (date.Year, date.Month)).ToHashSet();
        foreach (var item in candidates.Where(item => item.Timestamp <= now))
        {
            var date = DateOnly.FromDateTime(item.Timestamp.UtcDateTime);
            if (monthlyKeys.Contains((date.Year, date.Month)))
            {
                var latest = candidates.First(candidate =>
                {
                    var candidateDate = DateOnly.FromDateTime(candidate.Timestamp.UtcDateTime);
                    return candidateDate.Year == date.Year && candidateDate.Month == date.Month;
                });
                keep.Add(latest.Path);
            }
        }

        return candidates.Where(item => !keep.Contains(item.Path)).Select(item => item.Path).ToArray();
    }

    public static int Prune(string backupDirectory, DateTimeOffset nowUtc)
    {
        if (!Directory.Exists(backupDirectory)) return 0;
        var deletions = SelectForDeletion(Directory.EnumerateFiles(backupDirectory, $"{Prefix}*{Extension}"), nowUtc);
        foreach (var path in deletions) File.Delete(path);
        return deletions.Count;
    }

    private static DateTimeOffset? TryGetTimestamp(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Extension, StringComparison.Ordinal)) return null;
        var timestamp = name[Prefix.Length..^Extension.Length];
        return DateTimeOffset.TryParseExact(timestamp, TimestampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : null;
    }
}
