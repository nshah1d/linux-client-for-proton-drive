namespace DriveLinux.App.ViewModels;

/// <summary>
/// One of the Windows client's pauses: for one, four or eight hours, until eight the next morning, or until resumed. The
/// end is sent to the service with the pause, which resumes the folder at its first pass after it; the app keeps no timer.
/// </summary>
public sealed record PauseChoice(string Label, Func<DateTimeOffset, TimeZoneInfo, DateTimeOffset?> Until)
{
    public static IReadOnlyList<PauseChoice> All { get; } =
    [
        new("Pause for 1 hour", (now, _) => now.AddHours(1)),
        new("Pause for 4 hours", (now, _) => now.AddHours(4)),
        new("Pause for 8 hours", (now, _) => now.AddHours(8)),
        new("Pause until tomorrow (8 am)", Tomorrow),
        new("Pause until I resume", (_, _) => null),
    ];

    /// <summary>Eight o'clock on the next day in the desktop's own time zone, with that day's offset.</summary>
    private static DateTimeOffset? Tomorrow(DateTimeOffset now, TimeZoneInfo zone)
    {
        var at = TimeZoneInfo.ConvertTime(now, zone).Date.AddDays(1).AddHours(8);
        return new DateTimeOffset(at, zone.GetUtcOffset(at));
    }
}
