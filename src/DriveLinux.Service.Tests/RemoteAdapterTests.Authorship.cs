using DriveLinux.Service.Remote;
using DriveLinux.Testing;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>
/// Signature verification carried from the SDK's nodes into the adapter's decisions: a decrypted name whose signature
/// failed never becomes ordinary metadata, an untrusted object is neither listed, read, downloaded nor delivered as a
/// change, and a digest is evidence for discarding local bytes only when every signature over it names its author.
/// </summary>
public sealed partial class RemoteAdapterTests
{
    private static readonly Author Someone = new() { EmailAddress = "someone@example.com" };

    /// <summary>A folder whose name decrypted but whose name and key signatures failed converts to an untrusted node, with the reason.</summary>
    [Fact]
    public void FailedNameAndKeySignaturesSurviveConversion()
    {
        var converted = ProtonRemoteDrive.Plain(SdkFolder(
            nameAuthor: new SignatureVerificationError(Someone, "Could not verify the author of this item"),
            keyAuthor: new SignatureVerificationError(Someone, "Could not verify the author of this item")));

        Assert.Equal("unverified-name", converted.Name);
        Assert.Equal(Authorship.Failed, converted.Authorship);
        Assert.Contains("Could not verify the author", converted.AuthorshipFailure, StringComparison.Ordinal);
    }

    /// <summary>One failed signature is enough: the weaker of name and key authorship is the node's.</summary>
    [Fact]
    public void OneFailedSignatureMakesTheNodeUntrusted()
    {
        Assert.Equal(Authorship.Failed, ProtonRemoteDrive.Plain(SdkFolder(nameAuthor: Someone, keyAuthor: new SignatureVerificationError(Someone, "keys"))).Authorship);
        Assert.Equal(Authorship.Failed, ProtonRemoteDrive.Plain(SdkFolder(nameAuthor: new SignatureVerificationError(Someone, "name"), keyAuthor: Someone)).Authorship);
        Assert.Equal(Authorship.Verified, ProtonRemoteDrive.Plain(SdkFolder(nameAuthor: Someone, keyAuthor: Someone)).Authorship);
        Assert.Equal(Authorship.Anonymous, ProtonRemoteDrive.Plain(SdkFolder(nameAuthor: Author.Anonymous, keyAuthor: Someone)).Authorship);
    }

    /// <summary>A folder holding an untrusted child is refused as an integrity failure rather than listed without it.</summary>
    [Fact]
    public async Task UntrustedChildFailsItsFoldersListing()
    {
        var drive = Tree();
        drive.Add(File("vol~forged", Root, "forged.txt", "vol~forged~r1", 3) with { Authorship = Authorship.Failed, AuthorshipFailure = "name" });
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var error = await Fails(async () => await ToListAsync(client.EnumerateAsync(NodeInfo<string>.Directory().WithId(Root).WithRoot(RootInfo), Cancel)));

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
    }

    /// <summary>An untrusted object is refused when read by identity, and so is never moved, revised or removed.</summary>
    [Fact]
    public async Task UntrustedObjectIsRefusedByIdentity()
    {
        var drive = Tree();
        drive.Add(File("vol~forged", Root, "forged.txt", "vol~forged~r1", 3) with { Authorship = Authorship.Failed, AuthorshipFailure = "keys" });
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var error = await Fails(() => client.GetInfoAsync(NodeInfo<string>.File().WithId("vol~forged"), Cancel));

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
    }

    /// <summary>A revision whose content signature failed is not downloaded.</summary>
    [Fact]
    public async Task RevisionWithAFailedContentSignatureIsNotDownloaded()
    {
        var drive = Tree();
        drive.Add(new DriveNode("vol~c", Root, "c.bin", IsFolder: false, IsTrashed: false, new DriveRevision("vol~c~r1", 3, 515, Sha1.Of([1, 2, 3]), null, ContentAuthorship: Authorship.Failed)));
        var client = new RemoteFileSystemClient(drive, RootInfo);

        var error = await Fails(() => client.OpenFileForReadingAsync(NodeInfo<string>.File().WithId("vol~c").WithParentId(Root).WithName("c.bin").WithRevisionId("vol~c~r1"), Cancel));

        Assert.Equal(FileSystemErrorCode.IntegrityFailure, error.ErrorCode);
    }

    /// <summary>
    /// A digest is evidence for discarding local bytes only when Proton holds it verified and both the node and the
    /// content are signed by an identified author; anonymous, legacy and failed authorship each withhold it.
    /// </summary>
    [Theory]
    [InlineData(Authorship.Verified, Authorship.Verified, true)]
    [InlineData(Authorship.Anonymous, Authorship.Verified, false)]
    [InlineData(Authorship.Verified, Authorship.Anonymous, false)]
    [InlineData(Authorship.Failed, Authorship.Verified, false)]
    [InlineData(Authorship.Verified, Authorship.Failed, false)]
    public void DigestNeedsEverySignatureVerified(Authorship node, Authorship content, bool presented)
    {
        var digest = Sha1.Of([1, 2, 3]);
        var remote = DriveInspector.ToRemote(new DriveNode("vol~x", Root, "x.bin", false, false, new DriveRevision("vol~x~r1", 3, 515, digest, null, Sha1Verified: true, ContentAuthorship: content), node));

        Assert.Equal(presented, remote.ClaimedSha1 is not null);
    }

    /// <summary>A change to an untrusted node is not delivered; the feed asks for the root to be read whole instead.</summary>
    [Fact]
    public async Task ChangeToAnUntrustedNodeBecomesAWholeRead()
    {
        var drive = Tree();
        drive.Add(File("vol~forged", Root, "forged.txt", "vol~forged~r1", 3) with { Authorship = Authorship.Failed, AuthorshipFailure = "name" });
        drive.Feed.Add(new DriveChange("e1", DriveChangeKind.NodeUpdated, "vol~forged", Root));
        var (log, _, batches) = EventLog(drive, cursor: "e0");

        await log.GetEventsAsync();

        var entries = batches.SelectMany(batch => batch.Entries).ToArray();
        Assert.DoesNotContain(entries, entry => entry.Id == "vol~forged");
        Assert.Contains(entries, entry => entry.ChangeType == EventLogChangeType.Skipped);
    }

    private static FolderNode SdkFolder(Proton.Sdk.Result<Author, SignatureVerificationError> nameAuthor, Proton.Sdk.Result<Author, SignatureVerificationError> keyAuthor) => new()
    {
        Uid = NodeUid.Parse("vol~folder"),
        ParentUid = NodeUid.Parse("vol~root"),
        Name = "unverified-name",
        CreationTime = DateTime.UtcNow,
        NameAuthor = nameAuthor,
        KeyAuthor = keyAuthor,
        OwnedBy = new OwnedBy(),
        IsShared = false,
        IsSharedByUrl = false,
        DirectRole = MemberRole.Inherited,
        Errors = [],
    };
}
