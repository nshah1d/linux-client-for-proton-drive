using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DriveLinux.Local;

namespace DriveLinux.Service.Control;

/// <summary>
/// Writes a diagnostics export: the service's versions and exactly what its socket answers for status, roots, bandwidth,
/// activity, operations, conflicts, quarantines, retired roots, work and runtime, in one file a person can attach to a report.
/// </summary>
/// <remarks>
/// <para>
/// The export holds nothing the socket would not answer, because it is built from the socket's own read operations, and
/// it passes through the same redactor every answer does. The redacted text is then searched for every secret the
/// service has registered, for armoured OpenPGP blocks and for bearer and basic credentials; if any survives, nothing is
/// written and the export fails. File contents, keys and the session are never read for it.
/// </para>
/// <para>
/// The file goes into the service's own diagnostics directory, readable by its user alone, and never into a root: a
/// directory that is, or lies inside, a registered root is refused, so the export is never synchronised to Proton. It is
/// compared by path and by where its nearest existing directory lies on its storage, so a root reached through a bind
/// mount at a path that shares nothing with the root's own is refused before anything is created.
/// </para>
/// </remarks>
internal sealed class DiagnosticsExport(Redactor redactor, string directory, TimeProvider time)
{
    /// <summary>The socket's read operations the export holds, each under its own name.</summary>
    public static readonly string[] Reads = ["status", "roots", "bandwidth", "activity", "conflicts", "quarantines", "retired_roots", "work", "runtime"];

    /// <summary>The most exports kept, the newest. Each request writes a new file into the service's own directory, so how many stand must not follow how many were asked for.</summary>
    internal const int MostKept = 16;

    /// <summary>
    /// Writes the export and returns its path. <paramref name="read"/> answers one socket operation; <paramref name="roots"/>
    /// are the registered roots, whose operations the export lists and whose folders it may never be written into.
    /// </summary>
    /// <exception cref="InvalidOperationException">The directory lies in a root, a read failed, or a secret survived redaction.</exception>
    public string Write(Func<string, JsonObject?, ControlResponse> read, IReadOnlyList<(int Id, string Path)> roots)
    {
        var target = Path.GetFullPath(directory);
        if (roots.FirstOrDefault(root => Within(target, root.Path)) is { Path: not null } inside)
        {
            throw new InvalidOperationException($"The diagnostics folder {target} is inside the synced folder {inside.Path}. Diagnostics must be saved outside synced folders");
        }

        var existing = NearestExisting(target);
        if (PhysicalPlacement.Of(existing, followLinks: true) is { } placement
            && roots.FirstOrDefault(root => PhysicalPlacement.Of(root.Path) is { } held && held.Holds(placement)) is { Path: not null } holding)
        {
            throw new InvalidOperationException($"The diagnostics folder {target} leads into the synced folder {holding.Path}. Diagnostics must be saved outside synced folders");
        }

        var export = new JsonObject
        {
            ["written_at"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            ["versions"] = Versions(),
        };
        foreach (var operation in Reads)
        {
            export[operation] = Answer(read(operation, null), operation);
        }

        var operations = new JsonObject { ["service"] = Answer(read("operations", new JsonObject { ["root_id"] = 0 }), "operations") };
        foreach (var (id, _) in roots)
        {
            operations[id.ToString(CultureInfo.InvariantCulture)] = Answer(read("operations", new JsonObject { ["root_id"] = id }), "operations");
        }

        export["operations"] = operations;
        var text = redactor.Redact(export)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (redactor.Holds(text))
        {
            throw new InvalidOperationException("The diagnostics still contained a sign-in secret after filtering. No export was saved");
        }

        Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // The names order as the times they carry, and the oldest go before the new one is written, so an export that is
        // reported as written has not failed afterwards. The pattern takes in a temporary file a stop left behind.
        foreach (var old in new DirectoryInfo(target).GetFiles("drive-linux-diagnostics-*").OrderByDescending(file => file.Name, StringComparer.Ordinal).Skip(MostKept - 1))
        {
            old.Delete();
        }

        var path = Path.Combine(target, $"drive-linux-diagnostics-{time.GetUtcNow():yyyyMMdd'T'HHmmssfff'Z'}.json");
        var temporary = path + ".new";
        using (var file = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            file.Write(Encoding.UTF8.GetBytes(text));
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path);
        return path;
    }

    /// <summary>The versions a report needs: the service, the protocol, the runtime, the system and every Proton component.</summary>
    private static JsonObject Versions()
    {
        var proton = new JsonObject();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name?.StartsWith("Proton.", StringComparison.Ordinal) == true)
            .OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal))
        {
            proton[assembly.GetName().Name!] = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString();
        }

        return new JsonObject
        {
            ["service"] = typeof(DiagnosticsExport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["protocol"] = Protocol.Version,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["system"] = RuntimeInformation.OSDescription,
            ["proton"] = proton,
        };
    }

    private static JsonNode? Answer(ControlResponse response, string operation) =>
        response.Class == ResultClass.Completed
            ? response.Result?.DeepClone()
            : throw new InvalidOperationException($"Couldn't read {operation}: {response.Error?.Message}");

    /// <summary>The path itself when it exists, or the nearest directory above it that does, which a new directory would be made in.</summary>
    private static string NearestExisting(string path)
    {
        var current = path;
        while (!Directory.Exists(current) && Path.GetDirectoryName(current) is { } parent)
        {
            current = parent;
        }

        return current;
    }

    private static bool Within(string path, string root)
    {
        var full = Path.GetFullPath(root).TrimEnd('/');
        return path == full || path.StartsWith(full + "/", StringComparison.Ordinal);
    }
}
