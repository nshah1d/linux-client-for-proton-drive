namespace DriveLinux.Sync;

/// <summary>Why a root's remote folder is read whole.</summary>
public enum WholeReadCause
{
    /// <summary>A read asked for before its cause was recorded, as one an earlier build left pending.</summary>
    NotRecorded,

    /// <summary>The names the client gives remote objects locally changed since the engine's state was written.</summary>
    NamingChanged,

    /// <summary>A reconcile was admitted.</summary>
    Reconcile,

    /// <summary>The root's remote folder was out of this account's reach, so whatever changed meanwhile is unknown.</summary>
    RemoteUnreachable,

    /// <summary>Proton answered one of the client's commits with a node it does not hold.</summary>
    CommitNotHeld,

    /// <summary>Files the client created, held back from the feed while their outcome was uncertain, were released.</summary>
    CreatesReleased,

    /// <summary>The root's exclusion rules changed.</summary>
    ExclusionRulesChanged,

    /// <summary>The event source holds no cursor to read changes from.</summary>
    NoCursor,

    /// <summary>Proton's feed reported changes lost.</summary>
    ContinuityLost,

    /// <summary>A changed object's name or path could not be decrypted, or its signature did not verify.</summary>
    UnreadableName,
}

/// <summary>A whole read of a root's remote folder delivered to the engine and not yet ended: why, and since when.</summary>
public sealed record WholeReadUnderWay(IReadOnlyList<WholeReadCause> Causes, DateTimeOffset BeganAt);

/// <summary>
/// A remote event source that can be asked to have its root read whole, as after a time the root could not be reached,
/// when whatever changed meanwhile, and whatever an earlier reading lost, is known only to the remote's own listing.
/// </summary>
public interface IRemoteWholeRead
{
    /// <summary>
    /// Asks for the root to be read whole for <paramref name="cause"/>: at the next reading, or, while a read is under way,
    /// by joining it, which leaves a verifier walk due. A request that asks for a read survives a restart until a whole
    /// read is processed.
    /// </summary>
    void RequestWholeRead(WholeReadCause cause);

    /// <summary>Gets the source's record of the reads it was asked for and the one under way.</summary>
    WholeReads WholeReads { get; }
}

/// <summary>
/// One root's whole reads of its remote folder: the causes waiting for the next read, and the read under way with its
/// causes and start. Every member may be called from any thread.
/// </summary>
/// <remarks>
/// A request made while a read is under way joins it rather than asking for a second. A read that began before the request
/// may already have listed folders a change before the request touched, so the join leaves a verifier walk due, which lists
/// every folder after the request without holding the engine's pass the hours a second whole read would.
/// </remarks>
public sealed class WholeReads
{
    /// <summary>The prefix of the durable mark of a read asked for and not yet processed, which an earlier build wrote alone.</summary>
    public const string PendingMark = "pending";

    private readonly Lock _gate = new();
    private readonly SortedSet<WholeReadCause> _pending = [];
    private WholeReadUnderWay? _underWay;
    private bool _walkDue;

    /// <summary>Gets the read under way, or null while none is.</summary>
    public WholeReadUnderWay? UnderWay
    {
        get
        {
            lock (_gate)
            {
                return _underWay;
            }
        }
    }

    /// <summary>Gets the causes waiting for the next read.</summary>
    public IReadOnlyList<WholeReadCause> Pending
    {
        get
        {
            lock (_gate)
            {
                return [.. _pending];
            }
        }
    }

    /// <summary>Gets whether a request joined a read under way, so a verifier walk is due once that read ends, until the walk is taken.</summary>
    public bool WalkDue
    {
        get
        {
            lock (_gate)
            {
                return _walkDue;
            }
        }
    }

    /// <summary>
    /// Gets or sets what is told, outside the record's lock, each time a request joins the read under way, so its owner
    /// can keep the walk the join leaves due beyond the life of the process; the record's own flag lives in memory alone.
    /// </summary>
    public Action? WalkBecameDue { get; set; }

    /// <summary>
    /// Records a request for a read. Returns true when it asks for a read to be delivered, and false when it joined the
    /// read under way, which leaves a verifier walk due and tells <see cref="WalkBecameDue"/>.
    /// </summary>
    public bool Request(WholeReadCause cause)
    {
        lock (_gate)
        {
            if (_underWay is not { } underWay)
            {
                _pending.Add(cause);
                return true;
            }

            _underWay = underWay with { Causes = [.. underWay.Causes.Append(cause).Distinct().Order()] };
            _walkDue = true;
        }

        WalkBecameDue?.Invoke();
        return false;
    }

    /// <summary>The durable mark of the causes waiting: <see cref="PendingMark"/>, then a colon and the causes' names.</summary>
    public string Mark()
    {
        lock (_gate)
        {
            return _pending.Count == 0 ? PendingMark : $"{PendingMark}:{string.Join(',', _pending)}";
        }
    }

    /// <summary>
    /// Takes the causes a durable mark records as waiting, and whether it asks for a read at all. A mark that names no cause,
    /// or none this build knows, asks for a read whose cause is <see cref="WholeReadCause.NotRecorded"/>.
    /// </summary>
    public bool Restore(string? mark)
    {
        if (mark is null || !mark.StartsWith(PendingMark, StringComparison.Ordinal))
        {
            return false;
        }

        var named = mark.Length > PendingMark.Length + 1 ? mark[(PendingMark.Length + 1)..].Split(',') : [];
        lock (_gate)
        {
            foreach (var name in named)
            {
                if (Enum.TryParse<WholeReadCause>(name, out var cause) && Enum.IsDefined(cause))
                {
                    _pending.Add(cause);
                }
            }

            if (_pending.Count == 0)
            {
                _pending.Add(WholeReadCause.NotRecorded);
            }
        }

        return true;
    }

    /// <summary>
    /// Records a read delivered to the engine at <paramref name="at"/>, for the causes waiting and, when the source reads
    /// whole on its own account, <paramref name="sourceCause"/>. A read delivered while one is under way joins it and keeps
    /// the earlier start, so status names the read from when it first began while the engine walks the root again.
    /// </summary>
    public void Delivered(DateTimeOffset at, WholeReadCause? sourceCause = null)
    {
        lock (_gate)
        {
            if (sourceCause is { } own)
            {
                _pending.Add(own);
            }

            if (_pending.Count == 0)
            {
                _pending.Add(WholeReadCause.NotRecorded);
            }

            var causes = (_underWay?.Causes ?? []).Concat(_pending).Distinct().Order().ToArray();
            _underWay = new WholeReadUnderWay(causes, _underWay?.BeganAt ?? at);
            _pending.Clear();
        }
    }

    /// <summary>
    /// Takes the verifier walk a joined request left due, once, and only once the read it joined has ended; false while
    /// that read is still under way or no walk is due.
    /// </summary>
    public bool TakeWalkDue()
    {
        lock (_gate)
        {
            if (!_walkDue || _underWay is not null)
            {
                return false;
            }

            _walkDue = false;
            return true;
        }
    }

    /// <summary>Records that the read under way has ended, the engine finding nothing left to detect after it.</summary>
    public void Ended()
    {
        lock (_gate)
        {
            _underWay = null;
        }
    }
}
