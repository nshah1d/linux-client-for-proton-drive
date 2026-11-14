using System.Collections;
using System.Reflection;
using DriveLinux.Local;
using Proton.Drive.Shared.IO;
using Xunit;
using static DriveLinux.Sync.Tests.World;

namespace DriveLinux.Sync.Tests;

/// <summary>
/// The names Proton's engine never synchronises, run through the engine itself against the synthetic remote: what each
/// rule keeps out, how the client reports it, and what the engine does to a synchronised object given such a name.
/// </summary>
public sealed class IgnoredNameTests
{
    private static readonly string[] SynchronisedBeside = ["deep", "folder.tmp", "folder.tmp/inside.txt", "keep.txt", "x.tmpx"];
    private static readonly string[] RemoteAfterRenames = ["f.part", "kept.txt"];
    private static readonly string[] LocalAfterRenames = ["e.tmp", "kept.txt"];

    /// <summary>
    /// Every rule of the engine's exclusion filter keeps its object out of Proton and is reported in status, while a folder
    /// whose name only looks temporary, and a file whose extension only resembles one, are synchronised.
    /// </summary>
    [Fact]
    public async Task NamesTheEngineIgnoresStayLocalAndAreReported()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "ProtonDriveTemp/inner.txt", Content("reserved", 1));
        world.Write("r", "ProtonDriveBackup", Content("backup", 1));
        world.Write("r", "a.tmp", Content("a", 1));
        world.Write("r", "b.part", Content("b", 1));
        world.Write("r", "~$c.docx", Content("c", 1));
        world.Write("r", ".~lock.d.odt#", Content("d", 1));
        world.Write("r", ".tmp.drivedownload/inner.txt", Content("transfer", 1));
        world.Write("r", "deep/e.crdownload", Content("e", 1));
        world.Write("r", "keep.txt", Content("keep", 1));
        world.Write("r", "x.tmpx", Content("x", 1));
        world.Write("r", "folder.tmp/inside.txt", Content("inside", 1));
        await world.StartDriverAsync();

        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.UpToDate, status.State);
        Assert.Equal(SynchronisedBeside, world.RemoteTree(root).Snapshot().Keys);
        Assert.Equal(
            new[]
            {
                (".tmp.drivedownload", CoverageGapKind.TemporaryName),
                (".~lock.d.odt#", CoverageGapKind.TemporaryName),
                ("ProtonDriveBackup", CoverageGapKind.ReservedName),
                ("ProtonDriveTemp", CoverageGapKind.ReservedName),
                ("a.tmp", CoverageGapKind.TemporaryName),
                ("b.part", CoverageGapKind.TemporaryName),
                ("deep/e.crdownload", CoverageGapKind.TemporaryName),
                ("~$c.docx", CoverageGapKind.TemporaryName),
            },
            status.Coverage.OrderBy(gap => gap.RelativePath, StringComparer.Ordinal).Select(gap => (gap.RelativePath, gap.Kind)));
    }

    /// <summary>
    /// A synchronised file renamed to an ignored name leaves the engine's view, so the engine deletes it on the other
    /// side: renamed here, Proton's copy goes to Trash and the renamed file stays, reported; renamed on the web, the local
    /// file is moved into the recovery area with its bytes, and Proton keeps the renamed copy.
    /// </summary>
    [Fact]
    public async Task ASynchronisedFileGivenAnIgnoredNameIsDeletedOnTheOtherSide()
    {
        await using var world = new DriverWorld();
        var root = world.Register("r");
        world.Write("r", "e.txt", Content("e", 1));
        world.Write("r", "f.txt", Content("f", 1));
        world.Write("r", "kept.txt", Content("kept", 1));
        await world.StartDriverAsync();
        Assert.Equal(RootState.UpToDate, Assert.Single(await world.PassAsync()).State);

        File.Move(Path.Combine(world.RootPath("r"), "e.txt"), Path.Combine(world.RootPath("r"), "e.tmp"));
        world.WebRename(root, "f.txt", "f.part");
        var status = Assert.Single(await world.PassAsync());

        Assert.Equal(RootState.UpToDate, status.State);
        var remote = world.RemoteTree(root);
        Assert.Equal(RemoteAfterRenames, remote.Snapshot().Keys);
        Assert.Contains(remote.TrashedRoots(), node => node.Name == "e.txt");
        Assert.Equal(Content("e", 1), await File.ReadAllBytesAsync(Path.Combine(world.RootPath("r"), "e.tmp"), Cancel));
        Assert.False(File.Exists(Path.Combine(world.RootPath("r"), "f.txt")));
        var kept = Assert.Single(Directory.EnumerateFiles(Path.Combine(world.RootPath("r"), RecoveryArea.FolderName), "f.txt", SearchOption.AllDirectories));
        Assert.Equal(Content("f", 1), await File.ReadAllBytesAsync(kept, Cancel));
        Assert.Equal(LocalAfterRenames, world.LocalSnapshot("r").Keys);
        Assert.Contains(status.Coverage, gap => gap is { RelativePath: "e.tmp", Kind: CoverageGapKind.TemporaryName });
    }

    /// <summary>
    /// The client's lists of ignored names are the engine's own, and its rule, <see cref="EngineHost.Ignores"/>, agrees with
    /// the engine's filter given the special folders the host gives the engine, on every name of a corpus built around each
    /// rule, so a vendored engine that changes them fails here.
    /// </summary>
    [Fact]
    public void TheClientsRuleIsTheEnginesOwn()
    {
        var filterType = typeof(Proton.Drive.Sdk.Sync.Adapter.GenericAdapter<,>).Assembly
            .GetType("Proton.Drive.Sdk.Sync.Adapter.UpdateDetection.ItemExclusionFilter", throwOnError: true)!;
        string[] Listed(string field) =>
            [.. ((IEnumerable)filterType.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!).Cast<string>().Order(StringComparer.Ordinal)];

        Assert.Equal(IgnoredNames.FileExtensions.Order(StringComparer.Ordinal), Listed("FileExtensionsToIgnore"));
        Assert.Equal(IgnoredNames.FolderNames.Order(StringComparer.Ordinal), Listed("FolderNamesToIgnore"));

        var filter = Activator.CreateInstance(filterType, (IReadOnlyCollection<string>)EngineHost.SpecialFolderNames)!;
        var shouldBeIgnored = filterType.GetMethod("ShouldBeIgnored", BindingFlags.Public | BindingFlags.Instance, [typeof(string), typeof(FileAttributes), typeof(PlaceholderState), typeof(bool)])!;
        string[] corpus =
        [
            "a.tmp", "A.TMP", "a.tmpx", "a.tmp.txt", ".tmp", "tmp", "a.temp", "a.part", "a.part1", "a.partial", "a.download",
            "a.crdownload", "a.~tmp", "~a", "~a.tmp", "~$a", "a~$", "$~a", ".~a", "~.a", ".~", "a.", "ProtonDriveTemp",
            "protondrivebackup", "ProtonDriveTrash", ".ProtonDriveLinux", ".tmp.driveupload", ".TMP.DRIVEDOWNLOAD",
            ".tmp.driveupload2", "plain.txt", ".~e-Temp-ab12cd.tmp",
        ];
        foreach (var name in corpus)
        {
            foreach (var isDirectory in new[] { false, true })
            {
                foreach (var atTop in new[] { false, true })
                {
                    var engine = (bool)shouldBeIgnored.Invoke(filter, [name, isDirectory ? FileAttributes.Directory : FileAttributes.Normal, PlaceholderState.NoStates, atTop])!;
                    var client = EngineHost.Ignores(name, isDirectory, atTop);
                    Assert.True(engine == client, $"{name}, directory {isDirectory}, at the top {atTop}: the engine says {engine}, the client {client}");
                }
            }
        }
    }
}
