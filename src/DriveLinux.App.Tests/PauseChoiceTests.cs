using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>
/// The Windows client's five pauses, each with the end it sends: one, four and eight hours on, eight the next morning
/// in the desktop's zone, or none until resumed.
/// </summary>
public sealed class PauseChoiceTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test zone", TimeSpan.FromHours(2), "Test zone", "Test zone");

    [Fact]
    public void EveryPauseEndsWhereItSays()
    {
        var now = new DateTimeOffset(2026, 10, 21, 10, 30, 0, TimeSpan.FromHours(2));

        var ends = PauseChoice.All.Select(choice => (Until: choice.Until(now, Zone), choice.Label)).ToArray();

        Assert.Equal(
            [
                (new DateTimeOffset(2026, 10, 21, 11, 30, 0, TimeSpan.FromHours(2)), "Pause for 1 hour"),
                (new DateTimeOffset(2026, 10, 21, 14, 30, 0, TimeSpan.FromHours(2)), "Pause for 4 hours"),
                (new DateTimeOffset(2026, 10, 21, 18, 30, 0, TimeSpan.FromHours(2)), "Pause for 8 hours"),
                (new DateTimeOffset(2026, 10, 22, 8, 0, 0, TimeSpan.FromHours(2)), "Pause until tomorrow (8 am)"),
                (null, "Pause until I resume"),
            ],
            ends);
    }

    /// <summary>Eight o'clock tomorrow is tomorrow however late today has become.</summary>
    [Fact]
    public void TomorrowIsTomorrowLateInTheDay()
    {
        var late = new DateTimeOffset(2026, 10, 21, 23, 45, 0, TimeSpan.FromHours(2));

        var until = PauseChoice.All.Single(choice => choice.Label == "Pause until tomorrow (8 am)").Until(late, Zone);

        Assert.Equal(new DateTimeOffset(2026, 10, 22, 8, 0, 0, TimeSpan.FromHours(2)), until);
    }
}
