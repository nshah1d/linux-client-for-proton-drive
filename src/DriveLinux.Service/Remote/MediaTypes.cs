namespace DriveLinux.Service.Remote;

/// <summary>
/// The media type an upload declares, chosen by the name's extension: the overrides below first, then the system's
/// media type registry, then generic bytes. Proton presents a file on the web by its media type; the type never touches
/// the content or its verification, so a registry that differs between machines changes only presentation.
/// </summary>
/// <param name="registryPath">The media type registry in the mime.types format: a type, then its extensions, per line.</param>
internal sealed class MediaTypes(string registryPath = "/etc/mime.types")
{
    public const string Generic = "application/octet-stream";

    /// <summary>Types the registry lacks or maps differently for formats common on phones, cameras and office suites.</summary>
    private static readonly Dictionary<string, string> Overrides = new(StringComparer.Ordinal)
    {
        [".apk"] = "application/vnd.android.package-archive",
        [".apng"] = "image/apng",
        [".arc"] = "application/x-freearc",
        [".avif"] = "image/avif",
        [".bzip2"] = "application/x-bzip2",
        [".cr3"] = "image/x-canon-cr3",
        [".epub"] = "application/epub+zip",
        [".flac"] = "audio/flac",
        [".gzip"] = "application/gzip",
        [".heic"] = "image/heic",
        [".heics"] = "image/heic-sequence",
        [".heif"] = "image/heif",
        [".heifs"] = "image/heif-sequence",
        [".keynote"] = "application/vnd.apple.keynote",
        [".mp1s"] = "video/mp1s",
        [".mp2p"] = "video/mp2p",
        [".mp2t"] = "video/mp2t",
        [".mp4a"] = "audio/mp4",
        [".numbers"] = "application/vnd.apple.numbers",
        [".odb"] = "application/vnd.oasis.opendocument.base",
        [".odc"] = "application/vnd.oasis.opendocument.chart",
        [".odf"] = "application/vnd.oasis.opendocument.formula",
        [".odg"] = "application/vnd.oasis.opendocument.graphics",
        [".odi"] = "application/vnd.oasis.opendocument.image",
        [".odm"] = "application/vnd.oasis.opendocument.text-master",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".opus"] = "audio/opus",
        [".otc"] = "application/vnd.oasis.opendocument.chart-template",
        [".otf"] = "application/vnd.oasis.opendocument.formula-template",
        [".otg"] = "application/vnd.oasis.opendocument.graphics-template",
        [".oth"] = "application/vnd.oasis.opendocument.text-web",
        [".oti"] = "application/vnd.oasis.opendocument.image-template",
        [".otp"] = "application/vnd.oasis.opendocument.presentation-template",
        [".ots"] = "application/vnd.oasis.opendocument.spreadsheet-template",
        [".ott"] = "application/vnd.oasis.opendocument.text-template",
        [".pages"] = "application/vnd.apple.pages",
        [".qcp"] = "audio/qcelp",
        [".v3g2"] = "video/3gpp2",
        [".v3gp"] = "video/3gpp",
        [".x7zip"] = "application/x-7z-compressed",
    };

    private readonly Lazy<Dictionary<string, string>> _registry = new(() => Read(registryPath));

    public string For(string name)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension.Length < 2)
        {
            return Generic;
        }

        return Overrides.TryGetValue(extension, out var type) || _registry.Value.TryGetValue(extension, out type) ? type : Generic;
    }

    /// <summary>The registry's extensions and their types; the first type listed for an extension wins, and a missing or unreadable registry is empty.</summary>
    private static Dictionary<string, string> Read(string path)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return types;
        }

        foreach (var line in lines)
        {
            var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || fields[0].StartsWith('#') || !fields[0].Contains('/', StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var extension in fields.Skip(1))
            {
                types.TryAdd("." + extension.ToLowerInvariant(), fields[0]);
            }
        }

        return types;
    }
}
