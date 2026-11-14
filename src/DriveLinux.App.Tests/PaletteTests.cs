using Avalonia.Media;
using DriveLinux.App.Theme;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>Both appearances read: text at 4.5:1 and icons and indicators at 3:1 on every surface, and white text on the accent.</summary>
public sealed class PaletteTests
{
    public static TheoryData<string> Appearances => ["dark", "light"];

    [Theory]
    [MemberData(nameof(Appearances))]
    public void EveryColourReadsOnEverySurface(string appearance)
    {
        var palette = appearance == "dark" ? Palette.Dark : Palette.Light;

        foreach (var (surface, ground) in Surfaces(palette))
        {
            foreach (var (name, colour) in TextColours(palette))
            {
                Assert.True(Contrast(colour, ground) >= 4.5, $"{appearance} {name} on {surface}: {Contrast(colour, ground):0.00}");
            }

            foreach (var (name, colour) in GraphicColours(palette))
            {
                Assert.True(Contrast(colour, ground) >= 3, $"{appearance} {name} on {surface}: {Contrast(colour, ground):0.00}");
            }
        }

        Assert.True(Contrast(Colors.White, palette.Accent) >= 4.5, $"{appearance} white on Accent: {Contrast(Colors.White, palette.Accent):0.00}");
    }

    /// <summary>The colours drawn as text, each of which must read at 4.5:1 on every surface.</summary>
    private static (string Name, Color Colour)[] TextColours(Palette palette) =>
        [(nameof(palette.Text), palette.Text), (nameof(palette.SecondaryText), palette.SecondaryText)];

    /// <summary>The colours drawn only as icons and indicators, each of which must read at 3:1 on every surface.</summary>
    private static (string Name, Color Colour)[] GraphicColours(Palette palette) =>
        [(nameof(palette.Primary), palette.Primary), (nameof(palette.Positive), palette.Positive), (nameof(palette.Warning), palette.Warning), (nameof(palette.Negative), palette.Negative)];

    /// <summary>The colours text is drawn on.</summary>
    private static (string Name, Color Colour)[] Surfaces(Palette palette) =>
        [(nameof(palette.Ground), palette.Ground), (nameof(palette.Surface), palette.Surface), (nameof(palette.Selection), palette.Selection)];

    /// <summary>The WCAG contrast ratio of two opaque colours.</summary>
    private static double Contrast(Color first, Color second)
    {
        static double Luminance(Color colour)
        {
            static double Channel(byte value)
            {
                var c = value / 255.0;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(colour.R)) + (0.7152 * Channel(colour.G)) + (0.0722 * Channel(colour.B));
        }

        var (lighter, darker) = (Math.Max(Luminance(first), Luminance(second)), Math.Min(Luminance(first), Luminance(second)));
        return (lighter + 0.05) / (darker + 0.05);
    }
}
