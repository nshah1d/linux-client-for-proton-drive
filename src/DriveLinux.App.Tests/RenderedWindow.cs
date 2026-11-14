using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using DriveLinux.App.ViewModels;
using Xunit;

namespace DriveLinux.App.Tests;

/// <summary>What a rendered window shows, read from its pixels and from the text laid out in it.</summary>
internal static class RenderedWindow
{
    /// <summary>
    /// Asserts a captured frame shows the window as its model says: more colours than a blank surface holds, so something
    /// was drawn; the page's heading at the size headings are set in, which only the page draws, the sidebar naming the
    /// page smaller; the status beneath the navigation, below the last of its entries and within the column they take, so
    /// a page that repeats the status in its own header cannot stand in for the sidebar; an open dialog's title; and each
    /// further text given. Every text is looked for in a text block laid out at a visible size inside the window.
    /// </summary>
    public static void Shows(Window window, [NotNull] WriteableBitmap? frame, MainViewModel model, params string?[] texts)
    {
        Assert.NotNull(frame);
        Assert.True(Colours(frame) > 8, "the frame holds no more colours than a blank surface");
        var shown = window.GetVisualDescendants().OfType<TextBlock>().Where(block => Visible(window, block)).ToList();
        Assert.Contains(shown, block => block.Text == model.Current.Label && block.FontSize >= 20);
        var navigation = shown.Where(block => model.Navigation.Any(item => item.Label == block.Text)
            && block.GetVisualAncestors().OfType<RadioButton>().Any(button => button.Classes.Contains("nav"))).ToList();
        Assert.NotEmpty(navigation);
        var column = navigation.Max(block => At(window, block).X + block.Bounds.Width);
        var below = navigation.Max(block => At(window, block).Y + block.Bounds.Height);
        Assert.Contains(shown, block => block.Text == model.Status.Text && At(window, block) is var at && at.X < column && at.Y >= below);
        if (model.Dialog is { } dialog)
        {
            Assert.Contains(shown, block => block.Text == dialog.Title);
        }

        foreach (var text in texts.OfType<string>())
        {
            Assert.Contains(shown, block => block.Text == text);
        }
    }

    private static Point At(Window window, TextBlock block) => block.TranslatePoint(default, window) ?? default;

    private static bool Visible(Window window, TextBlock block) =>
        block.IsEffectivelyVisible && block.Bounds.Width > 0 && block.Bounds.Height > 0
        && block.TranslatePoint(default, window) is { } at
        && at.X >= 0 && at.Y >= 0 && at.X < window.Bounds.Width && at.Y < window.Bounds.Height;

    /// <summary>How many distinct colours the frame holds, read on a grid of every fourth pixel each way.</summary>
    private static int Colours(WriteableBitmap frame)
    {
        using var buffer = frame.Lock();
        var row = new int[buffer.Size.Width];
        var colours = new HashSet<int>();
        for (var y = 0; y < buffer.Size.Height; y += 4)
        {
            Marshal.Copy(buffer.Address + (y * buffer.RowBytes), row, 0, row.Length);
            for (var x = 0; x < row.Length; x += 4)
            {
                colours.Add(row[x]);
            }
        }

        return colours.Count;
    }
}
