using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem;
using Xunit;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The conflict recorder recognises every copy the engine's own name factory makes from the two conflict patterns the
/// client gives the engine, the name clash and the delete conflict, so the two cannot drift apart.
/// </summary>
public sealed class ConflictNameTests
{
    private static readonly string[] Patterns = [EngineHost.NameClashConflictNamePattern, EngineHost.DeleteConflictNamePattern];

    /// <summary>
    /// A copy of a file, a file with two extensions, a file with no extension, a file whose whole name is its extension,
    /// a folder with a dot in its name and an earlier copy is each recognised, with the name it stands for.
    /// </summary>
    [Theory]
    [InlineData("a.txt", false)]
    [InlineData("a.tar.gz", false)]
    [InlineData("README", false)]
    [InlineData(".bashrc", false)]
    [InlineData("d.v2", true)]
    [InlineData("x (# Name clash 2026-10-19 abc123C #).txt", false)]
    public void EveryCopyTheEnginesPatternsMakeIsRecognised(string name, bool isDirectory)
    {
        foreach (var pattern in Patterns)
        {
            var copy = new FileNameFactory<long>(pattern).GetName(new FileSystemNodeModel<long> { Type = isDirectory ? NodeType.Directory : NodeType.File, Id = 1, Name = name });

            Assert.NotEqual(name, copy);
            Assert.Equal(name, EngineConflictRecorder.OriginalOf(copy));
        }
    }

    /// <summary>Names that only resemble a copy are not taken for one.</summary>
    [Theory]
    [InlineData("a.txt")]
    [InlineData("a (# Name clash).txt")]
    [InlineData("a (# Delete conflict 2026-10-19 abc123 #).txt")]
    [InlineData("a (# Temporary renamed 2026-10-19 abc123R #).txt")]
    [InlineData("a(# Name clash 2026-10-19 abc123C #).txt")]
    public void NamesThatOnlyResembleACopyAreNotCopies(string name) => Assert.Null(EngineConflictRecorder.OriginalOf(name));
}
