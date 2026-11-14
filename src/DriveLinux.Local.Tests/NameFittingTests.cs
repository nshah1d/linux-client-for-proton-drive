using System.Text;
using DriveLinux.Sync;
using Xunit;

namespace DriveLinux.Local.Tests;

/// <summary>
/// Every name the client forms from the engine's patterns, a download's temporary name and each kind of conflict name,
/// fits the 255 bytes a Linux name holds and is cut only between whole characters, whatever the original name is made of.
/// </summary>
public sealed class NameFittingTests
{
    private static readonly string[] Patterns =
    [
        LinuxFileSystemClient.TempFileNamePattern,
        LinuxFileSystemClient.EditConflictNamePattern,
        EngineHost.NameClashConflictNamePattern,
        EngineHost.DeleteConflictNamePattern,
        EngineHost.TempUniqueNamePattern,
    ];

    [Theory]
    [InlineData("a", 251)]
    [InlineData("é", 125)]
    [InlineData("中", 83)]
    [InlineData("😀", 62)]
    public void NamesFormedFromEveryPatternFitInBytesAndKeepWholeCharacters(string character, int count)
    {
        var name = string.Concat(Enumerable.Repeat(character, count)) + ".txt";
        Assert.True(ConfinedRoot.IsValidName(name));
        foreach (var pattern in Patterns)
        {
            var formed = new FittedNameFactory<long>(pattern).GetName(LinuxFileSystemClient.FileNode(name));

            Assert.True(ConfinedRoot.IsValidName(formed), $"{pattern} formed {Encoding.UTF8.GetByteCount(formed)} bytes");
            Assert.Equal(formed, ConfinedRoot.StrictUtf8.GetString(ConfinedRoot.StrictUtf8.GetBytes(formed)));
            Assert.StartsWith(pattern.StartsWith(".~", StringComparison.Ordinal) ? $".~{character}" : character, formed, StringComparison.Ordinal);
            Assert.Equal(pattern.EndsWith("{.Extension}", StringComparison.Ordinal) ? ".txt" : ".tmp", Path.GetExtension(formed));
        }
    }
}
