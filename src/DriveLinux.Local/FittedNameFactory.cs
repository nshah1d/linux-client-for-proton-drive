using System.Text;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem;
using Proton.Drive.Shared.Text;

namespace DriveLinux.Local;

/// <summary>
/// Forms a name from one of the engine's patterns, as the engine's own factory does, and fits it within the 255 bytes of
/// UTF-8 a Linux name may hold. The engine's factory fits names to 255 UTF-16 characters, which a name of characters
/// outside ASCII passes in bytes, and it cuts with no regard to surrogate pairs; a generated temporary or conflict name
/// that Linux refuses fails its operation at every pass. A name within 255 bytes is within Proton's limit of 255
/// characters too, so one factory serves both replicas.
/// </summary>
/// <remarks>
/// The bytes beyond the limit come off the original name, cut between whole characters. When the extension and the
/// pattern alone leave no room, the extension is folded into the original name and the whole is cut, as the engine's
/// factory does.
/// </remarks>
public sealed class FittedNameFactory<TId>(string pattern) : IFileNameFactory<TId>
    where TId : IEquatable<TId>
{
    private readonly RandomStringGenerator _randomStrings = new(RandomStringCharacterGroup.NumbersAndLatinLowercase);

    public string GetName(IFileSystemNodeModel<TId> nodeModel)
    {
        var isFile = nodeModel.Type == NodeType.File;
        var original = isFile ? Path.GetFileNameWithoutExtension(nodeModel.Name) : nodeModel.Name;
        var extension = isFile ? Path.GetExtension(nodeModel.Name) : string.Empty;

        // The date, time and suffix are taken once, so the name measured is the name returned.
        var now = DateTime.Now;
        var suffix = _randomStrings.GenerateRandomString(FileNameFactory.RandomSuffixLength);
        string Form(string name, string ext) => pattern
            .Replace(FileNameFactory.OriginalNamePlaceholder, name, StringComparison.Ordinal)
            .Replace(FileNameFactory.ExtensionPlaceholder, ext, StringComparison.Ordinal)
            .Replace(FileNameFactory.CurrentDatePlaceholder, now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace(FileNameFactory.CurrentTimePlaceholder, now.ToString("HHmmss", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace(FileNameFactory.IdPlaceholder, nodeModel.Id.ToString(), StringComparison.Ordinal)
            .Replace(FileNameFactory.RandomSuffixPlaceholder, suffix, StringComparison.Ordinal);

        var excess = Encoding.UTF8.GetByteCount(Form(original, extension)) - ConfinedRoot.MaxNameBytes;
        if (excess > Encoding.UTF8.GetByteCount(original))
        {
            original = nodeModel.Name;
            extension = string.Empty;
            excess = Encoding.UTF8.GetByteCount(Form(original, extension)) - ConfinedRoot.MaxNameBytes;
        }

        return excess > 0
            ? Form(ConfinedRoot.FitName(original, Encoding.UTF8.GetByteCount(original) - excess), extension)
            : Form(original, extension);
    }
}
