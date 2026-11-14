using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DriveLinux.Sync;

/// <summary>
/// The single-use tickets that authorise a permanent removal from Proton's Trash, and the only code that ever handles a
/// ticket. A ticket is a bearer value: anyone holding it can purge what it names. So it exists in plain form only in
/// the answer to the mint that made it, and everything kept, the ticket table and the purge's admitted arguments alike,
/// holds its SHA-256 instead.
/// </summary>
/// <remarks>Kept in the operation journal's database, on its connection and under its lock.</remarks>
public sealed class PurgeTickets
{
    /// <summary>The argument a purge's ticket is kept under once admitted: the ticket's SHA-256, never the ticket.</summary>
    public const string DigestArgument = "ticket_sha256";

    /// <summary>How long an unused ticket stands. A ticket is a bearer value for a permanent deletion and is minted to be used at once.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly OperationJournal _journal;

    internal PurgeTickets(OperationJournal journal)
    {
        _journal = journal;
    }

    /// <summary>
    /// Mints a new single-use ticket bound to a root, a plan and the exact remote objects it may delete, records it by
    /// its digest alone, and returns the ticket, which is shown to the caller once and never stored. Every ticket past its
    /// <see cref="Lifetime"/> is forgotten here, used or not, since none of them can be taken any more.
    /// </summary>
    public string Mint(int rootId, string planDigest, IReadOnlyList<string> remoteIds, DateTimeOffset at)
    {
        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using (var forget = _journal.Connection.CreateCommand())
            {
                forget.CommandText = "DELETE FROM purge_tickets WHERE minted_at < $oldest";
                forget.Parameters.AddWithValue("$oldest", (at - Lifetime).ToString("O", CultureInfo.InvariantCulture));
                forget.ExecuteNonQuery();
            }

            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                INSERT INTO purge_tickets (ticket_sha256, root_id, plan_digest, remote_ids, minted_at)
                VALUES ($ticket, $root, $plan, $ids, $at)
                """;
            command.Parameters.AddWithValue("$ticket", Digest(ticket));
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$plan", planDigest);
            command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(remoteIds));
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.ExecuteNonQuery();
        }

        return ticket;
    }

    /// <summary>
    /// Uses a purge ticket: marks it used and returns its plan digest and objects, or null when no unused ticket of this
    /// root minted within <see cref="Lifetime"/> has that digest. A ticket is used once, whatever the purge it authorises
    /// then finds. Times are kept in one form and offset, so their text orders as they do.
    /// </summary>
    public (string PlanDigest, IReadOnlyList<string> RemoteIds)? Take(string ticketSha256, int rootId, DateTimeOffset at)
    {
        lock (_journal.Gate)
        {
            _journal.FaultIfRequested();
            using var command = _journal.Connection.CreateCommand();
            command.CommandText = """
                UPDATE purge_tickets SET used_at = $at
                WHERE ticket_sha256 = $ticket AND root_id = $root AND used_at IS NULL AND minted_at >= $oldest
                RETURNING plan_digest, remote_ids
                """;
            command.Parameters.AddWithValue("$ticket", ticketSha256);
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$at", at.ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$oldest", (at - Lifetime).ToString("O", CultureInfo.InvariantCulture));
            using var reader = command.ExecuteReader();
            return reader.Read()
                ? (reader.GetString(0), System.Text.Json.JsonSerializer.Deserialize<List<string>>(reader.GetString(1)) ?? [])
                : null;
        }
    }

    /// <summary>
    /// A purge's arguments with its ticket replaced by the ticket's SHA-256, the only form the purge needs, because the
    /// journal keeps an operation's arguments as long as it keeps the operation. A request naming a digest itself is
    /// refused, since anyone able to read the ticket table could otherwise purge with it, and arguments that cannot be
    /// read are refused before anything of them is kept.
    /// </summary>
    /// <exception cref="AdmissionRefusedException">The arguments are not a JSON object, the ticket is not text, or a digest is named.</exception>
    public static string RedactTicket(string payload)
    {
        JsonObject args;
        try
        {
            args = JsonNode.Parse(payload) as JsonObject ?? throw new AdmissionRefusedException("invalid_arguments", "Enter permanent-deletion arguments as a JSON object");
        }
        catch (System.Text.Json.JsonException)
        {
            throw new AdmissionRefusedException("invalid_arguments", "Enter permanent-deletion arguments as a JSON object");
        }

        if (args.ContainsKey(DigestArgument))
        {
            throw new AdmissionRefusedException("invalid_arguments", "Use the deletion code returned by the confirmation step, not its digest");
        }

        var kept = new JsonObject();
        foreach (var (name, value) in args)
        {
            if (name != "ticket")
            {
                kept[name] = value?.DeepClone();
            }
            else if (value is JsonValue text && text.TryGetValue<string>(out var ticket))
            {
                kept[DigestArgument] = Digest(ticket);
            }
            else
            {
                throw new AdmissionRefusedException("invalid_arguments", "The deletion code must be text");
            }
        }

        return kept.ToJsonString();
    }

    private static string Digest(string ticket) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ticket)));
}
