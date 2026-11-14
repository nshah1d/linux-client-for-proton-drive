namespace DriveLinux.App;

/// <summary>Credit and links shown on the About page.</summary>
public static class About
{
    public const string Credit = "Made by Nauman Shahid.";

    /// <summary>The links in the order they are shown; Ko-fi alone is drawn in the accent colour.</summary>
    public static IReadOnlyList<AboutLink> Links { get; } =
    [
        new("nauman.cc", new Uri("https://www.nauman.cc")),
        new("GitHub", new Uri("https://github.com/nshah1d")),
        new("LinkedIn", new Uri("https://www.linkedin.com/in/nshah1d/")),
        new("Support on Ko-fi", new Uri("https://ko-fi.com/nshah1d"), Support: true),
    ];
}

/// <summary>One link of the About block, opened in the desktop's browser; a support link takes the accent colour.</summary>
public sealed record AboutLink(string Label, Uri Address, bool Support = false);
