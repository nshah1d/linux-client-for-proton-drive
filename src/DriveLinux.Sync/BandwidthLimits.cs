namespace DriveLinux.Sync;

/// <summary>
/// The service's limits on the rate file content moves to and from Proton, one for each direction, shared by every root
/// and every transfer of the account. A limit of zero leaves that direction unlimited.
/// </summary>
/// <remarks>
/// <para>
/// A limit is applied to the bytes of each storage request as they move, so a block is sent and received at the limit
/// rather than in a burst at the link's full speed followed by a pause. Ordinary API calls are never held back, so
/// listings, events and status stay as quick as the link allows.
/// </para>
/// <para>
/// The lowest limit accepted is <see cref="Floor"/>. Proton's SDK moves at most six 4 MiB blocks at once in each
/// direction and gives each upload request 300 seconds; the client's stall watch gives a transfer 330 seconds between
/// finished blocks. Sharing the floor among six blocks moves each in 96 seconds, a third of the time a request has, so a
/// limited transfer is never cut off as stalled. A lower limit would have a link that works fail its own transfers.
/// </para>
/// </remarks>
public sealed class BandwidthLimits(TimeProvider time)
{
    /// <summary>The lowest limit accepted, in bytes per second: 256 KiB.</summary>
    public const long Floor = 256L * 1024;

    /// <summary>The highest limit accepted, in bytes per second: 10 GiB, beyond any link the service runs on.</summary>
    public const long Ceiling = 10L * 1024 * 1024 * 1024;

    /// <summary>The limits the service's HTTP pipeline reads, one per process as the service is.</summary>
    public static BandwidthLimits Process { get; } = new(TimeProvider.System);

    public RateLimit Upload { get; } = new(time);

    public RateLimit Download { get; } = new(time);

    /// <summary>Why a limit cannot be held, or null when it can: zero, or from <see cref="Floor"/> to <see cref="Ceiling"/>.</summary>
    public static string? Refusal(long bytesPerSecond) =>
        bytesPerSecond == 0 || bytesPerSecond is >= Floor and <= Ceiling
            ? null
            : $"Enter 0 for no limit, or a speed from {Floor} to {Ceiling} bytes per second. {bytesPerSecond} is outside this range";
}

/// <summary>
/// One direction's limit: each piece of a transfer waits for its turn, and the turns are handed out in the order asked at
/// the limit's rate, so concurrent transfers share it evenly.
/// </summary>
/// <remarks>
/// Time left unused while nothing moves is never saved up, so a transfer starting after a quiet spell starts at the limit
/// rather than with a burst. A change of the limit applies from the next piece of every transfer under way.
/// </remarks>
public sealed class RateLimit(TimeProvider time)
{
    /// <summary>The most bytes one turn covers, so no single read or write holds the rate back for long.</summary>
    public const int Piece = 64 * 1024;

    private readonly Lock _gate = new();
    private long _bytesPerSecond;
    private long _next;

    /// <summary>Gets or sets the limit in bytes per second, zero for none.</summary>
    public long BytesPerSecond
    {
        get
        {
            lock (_gate)
            {
                return _bytesPerSecond;
            }
        }

        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            lock (_gate)
            {
                _bytesPerSecond = value;
                _next = 0;
            }
        }
    }

    /// <summary>Waits until a piece of at most <see cref="Piece"/> bytes may move.</summary>
    public ValueTask WaitAsync(int bytes, CancellationToken cancellationToken)
    {
        var delay = Reserve(bytes);
        return delay <= TimeSpan.Zero ? ValueTask.CompletedTask : new ValueTask(Task.Delay(delay, time, cancellationToken));
    }

    /// <summary>Takes the next turn for a piece and returns how long until it begins.</summary>
    internal TimeSpan Reserve(int bytes)
    {
        lock (_gate)
        {
            if (_bytesPerSecond == 0 || bytes <= 0)
            {
                return TimeSpan.Zero;
            }

            var now = time.GetTimestamp();
            var start = Math.Max(_next, now);
            _next = start + (long)Math.Ceiling((double)bytes * time.TimestampFrequency / _bytesPerSecond);
            return time.GetElapsedTime(now, start);
        }
    }
}
