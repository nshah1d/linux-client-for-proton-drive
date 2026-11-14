using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The state directory and everything beneath it are kept to their owner at every start.</summary>
public sealed class StateDirectoryModesTests
{
    /// <summary>
    /// Every entry loses its group and other permissions, an owner permission is never added, an entry already owner-only
    /// is left as it is, and a link is neither followed nor changed.
    /// </summary>
    [Fact]
    public void EveryEntryIsKeptToItsOwnerAndNoLinkIsFollowed()
    {
        var container = Directory.CreateTempSubdirectory("pdl-state-modes-");
        try
        {
            var state = Path.Combine(container.FullName, "state");
            var outside = Path.Combine(container.FullName, "outside.txt");
            var root = Path.Combine(state, "roots", "1");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(state, "journal.sqlite"), "journal");
            File.WriteAllText(Path.Combine(root, "RemoteAdapter.sqlite"), "engine");
            File.WriteAllText(Path.Combine(state, "owner-only"), "owner");
            File.WriteAllText(Path.Combine(state, "read-only"), "read");
            File.WriteAllText(outside, "outside");
            File.CreateSymbolicLink(Path.Combine(state, "link"), outside);
            File.SetUnixFileMode(state, Mode("755"));
            File.SetUnixFileMode(Path.Combine(state, "roots"), Mode("775"));
            File.SetUnixFileMode(root, Mode("755"));
            File.SetUnixFileMode(Path.Combine(state, "journal.sqlite"), Mode("644"));
            File.SetUnixFileMode(Path.Combine(root, "RemoteAdapter.sqlite"), Mode("664"));
            File.SetUnixFileMode(Path.Combine(state, "owner-only"), Mode("400"));
            File.SetUnixFileMode(Path.Combine(state, "read-only"), Mode("444"));
            File.SetUnixFileMode(outside, Mode("644"));

            Assert.Equal(6, StateDirectoryModes.Tighten(state));

            Assert.Equal(Mode("700"), File.GetUnixFileMode(state));
            Assert.Equal(Mode("700"), File.GetUnixFileMode(Path.Combine(state, "roots")));
            Assert.Equal(Mode("700"), File.GetUnixFileMode(root));
            Assert.Equal(Mode("600"), File.GetUnixFileMode(Path.Combine(state, "journal.sqlite")));
            Assert.Equal(Mode("600"), File.GetUnixFileMode(Path.Combine(root, "RemoteAdapter.sqlite")));
            Assert.Equal(Mode("400"), File.GetUnixFileMode(Path.Combine(state, "owner-only")));
            Assert.Equal(Mode("400"), File.GetUnixFileMode(Path.Combine(state, "read-only")));
            Assert.Equal(Mode("644"), File.GetUnixFileMode(outside));
            Assert.Equal(0, StateDirectoryModes.Tighten(state));
        }
        finally
        {
            container.Delete(recursive: true);
        }
    }

    private static UnixFileMode Mode(string octal) => (UnixFileMode)Convert.ToInt32(octal, 8);
}
