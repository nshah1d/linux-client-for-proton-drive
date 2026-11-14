using DriveLinux.Local.Native;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// The one component every local writer publishes through: a temporary file that is owner-only while written, removed
/// when it is not published only while its name still holds it, and published by a rename that never replaces unless
/// asked to.
/// </summary>
public sealed class PublicationTests
{
    [Fact]
    public void UnpublishedFileIsRemoved()
    {
        using var place = new Place();
        using (var publication = Publication.Begin(place.Directory, ".~t"))
        {
            RandomAccess.Write(publication.File, "partial"u8, 0);
        }

        Assert.Empty(System.IO.Directory.GetFileSystemEntries(place.Path));
    }

    [Fact]
    public void NameReusedSinceIsNeverRemoved()
    {
        using var place = new Place();
        using (var publication = Publication.Begin(place.Directory, ".~t"))
        {
            File.Move(place.At(".~t"), place.At("moved"));
            File.WriteAllText(place.At(".~t"), "someone else's");
        }

        Assert.Equal("someone else's", File.ReadAllText(place.At(".~t")));
        Assert.True(File.Exists(place.At("moved")));
    }

    [Fact]
    public void NewFileNeverReplacesAndLeavesNothingBehind()
    {
        using var place = new Place();
        File.WriteAllText(place.At("target"), "kept");
        using (var publication = Publication.Begin(place.Directory, ".~t"))
        {
            RandomAccess.Write(publication.File, "new"u8, 0);
            Assert.Equal(Linux.EEXIST, Assert.Throws<LinuxCallException>(() => publication.PublishNew("target")).Errno);
        }

        Assert.Equal("kept", File.ReadAllText(place.At("target")));
        Assert.Equal(["target"], System.IO.Directory.GetFileSystemEntries(place.Path).Select(System.IO.Path.GetFileName));
    }

    [Fact]
    public void ExchangeLeavesTheReplacedFileUnderTheTemporaryName()
    {
        using var place = new Place();
        File.WriteAllText(place.At("target"), "old");
        using (var publication = Publication.Begin(place.Directory, ".~t"))
        {
            RandomAccess.Write(publication.File, "new"u8, 0);
            publication.Flush();
            publication.Close();
            publication.PublishExchange("target");
        }

        Assert.Equal("new", File.ReadAllText(place.At("target")));
        Assert.Equal("old", File.ReadAllText(place.At(".~t")));
    }

    [Fact]
    public void ReplacingPublicationTakesTheName()
    {
        using var place = new Place();
        File.WriteAllText(place.At("target"), "old");
        using (var publication = Publication.Begin(place.Directory, ".~t"))
        {
            RandomAccess.Write(publication.File, "new"u8, 0);
            publication.Close();
            publication.PublishReplacing("target");
        }

        Assert.Equal("new", File.ReadAllText(place.At("target")));
        Assert.Equal(["target"], System.IO.Directory.GetFileSystemEntries(place.Path).Select(System.IO.Path.GetFileName));
    }

    [Fact]
    public void TemporaryFileIsOwnerOnlyWhileWritten()
    {
        using var place = new Place();
        using var publication = Publication.Begin(place.Directory, ".~t");

        Assert.Equal(0x180u, Linux.Stat(publication.File).Mode & 0x1FFu);
    }

    /// <summary>An empty directory beside the test binaries, opened as a handle for the publication to write beneath.</summary>
    private sealed class Place : IDisposable
    {
        public Place()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "test-roots", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Path);
            Directory = Linux.OpenAt(null, Path, Linux.OpenReadOnly | Linux.OpenDirectory | Linux.OpenNoFollow, 0);
        }

        public string Path { get; }

        public SafeFileHandle Directory { get; }

        public string At(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            Directory.Dispose();
            System.IO.Directory.Delete(Path, recursive: true);
        }
    }
}
