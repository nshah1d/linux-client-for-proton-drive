using Avalonia.Media;

namespace DriveLinux.App.Theme;

/// <summary>
/// The app's two appearances. Dark takes Proton's Windows client's colours: its window and page surfaces, separator,
/// selection, text and state colours from ColorPalette.DarkTheme.xaml and ColorPalette.xaml, with Proton's lighter purple
/// for accents, because its main purple reads at under 3:1 on the selection. Light is designed rather than inverted: a
/// near-white ground with white surfaces. In both, text reads at 4.5:1 or more on every surface, and state colours, which
/// are drawn only as icons and indicators, at 3:1 or more, which the app's tests compute. Accent fills Fluent's accent
/// controls, the buttons and radio marks, under white text: dark takes Proton's own purple, light the deeper one.
/// </summary>
public sealed record Palette(
    Color Ground,
    Color Surface,
    Color Separator,
    Color Selection,
    Color Text,
    Color SecondaryText,
    Color Primary,
    Color Positive,
    Color Warning,
    Color Negative,
    Color Accent)
{
    public static Palette Dark { get; } = new(
        Ground: Color.Parse("#1A2030"),
        Surface: Color.Parse("#16141C"),
        Separator: Color.Parse("#4A4658"),
        Selection: Color.Parse("#333647"),
        Text: Color.Parse("#FFFFFF"),
        SecondaryText: Color.Parse("#A7A4B5"),
        Primary: Color.Parse("#9880FF"),
        Positive: Color.Parse("#1EA885"),
        Warning: Color.Parse("#FAD857"),
        Negative: Color.Parse("#F5385A"),
        Accent: Color.Parse("#6D4AFF"));

    public static Palette Light { get; } = new(
        Ground: Color.Parse("#F5F5F7"),
        Surface: Color.Parse("#FFFFFF"),
        Separator: Color.Parse("#DCDAE3"),
        Selection: Color.Parse("#ECE8FF"),
        Text: Color.Parse("#0C0C14"),
        SecondaryText: Color.Parse("#5C606C"),
        Primary: Color.Parse("#5B36F0"),
        Positive: Color.Parse("#11735A"),
        Warning: Color.Parse("#8A5A00"),
        Negative: Color.Parse("#B8233F"),
        Accent: Color.Parse("#5B36F0"));
}
