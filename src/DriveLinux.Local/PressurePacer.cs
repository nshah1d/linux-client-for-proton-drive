using System.Globalization;

namespace DriveLinux.Local;

/// <summary>Why a paced unit of work went ahead.</summary>
public enum PaceOutcome
{
    /// <summary>Every reading stood at or below its threshold.</summary>
    Clear,

    /// <summary>Pressure stayed above a threshold for the whole floor, so the unit went ahead regardless.</summary>
    Floor,

    /// <summary>A reading could not be read, so the unit went ahead after the fixed pause.</summary>
    Fallback,
}

/// <summary>
/// How a pacer holds background work. Each threshold is a share of time, from 0 to 100, in which some task stalled on
/// that resource, tracked as a recent trend over ten seconds: the <c>some avg10</c> field of /proc/pressure. The floor is the longest
/// one unit of work is held; the fallback pause is kept before each unit while the readings cannot be read; the poll
/// is how often the readings are read again while work is held.
/// </summary>
public sealed record PressurePacerOptions(
    double CpuThreshold,
    double IoThreshold,
    double MemoryThreshold,
    TimeSpan Floor,
    TimeSpan FallbackPause,
    TimeSpan Poll,
    string PressureDirectory = "/proc/pressure");

/// <summary>
/// Paces background work by the machine's pressure stall information
/// (https://docs.kernel.org/accounting/psi.html). Before each unit of work it waits while CPU, I/O or memory stands
/// above its threshold, and never longer than the floor, so a machine under pressure without end slows the work without
/// stopping it. Where any reading cannot be read as a share from 0 to 100 it keeps the fixed pause instead of letting
/// work run at full speed. Waits are measured by the time provider's timestamps, which a step of the wall clock does not
/// move.
/// </summary>
public sealed class PressurePacer(PressurePacerOptions options, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Gets the thresholds, floor and pauses the pacer holds work by.</summary>
    public PressurePacerOptions Options => options;

    /// <summary>Waits until the next unit of work may go ahead, and says why it may.</summary>
    /// <exception cref="OperationCanceledException">The token is cancelled while the work is held.</exception>
    public async Task<PaceOutcome> WaitAsync(CancellationToken cancellationToken)
    {
        var start = _time.GetTimestamp();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (AnyAboveThreshold())
            {
                case null:
                    await Task.Delay(options.FallbackPause, _time, cancellationToken).ConfigureAwait(false);
                    return PaceOutcome.Fallback;
                case false:
                    return PaceOutcome.Clear;
            }

            var left = options.Floor - _time.GetElapsedTime(start);
            if (left <= TimeSpan.Zero)
            {
                return PaceOutcome.Floor;
            }

            await Task.Delay(options.Poll < left ? options.Poll : left, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether any reading stands above its threshold, or null when any of them cannot be read.</summary>
    private bool? AnyAboveThreshold()
    {
        var above = false;
        foreach (var (name, threshold) in new[] { ("cpu", options.CpuThreshold), ("io", options.IoThreshold), ("memory", options.MemoryThreshold) })
        {
            if (SomeAvg10(Path.Combine(options.PressureDirectory, name)) is not { } share)
            {
                return null;
            }

            above |= share > threshold;
        }

        return above;
    }

    /// <summary>The <c>some</c> line's ten-second average, or null when the file or that field cannot be read as a share from 0 to 100.</summary>
    private static double? SomeAvg10(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var some = text.Split('\n').FirstOrDefault(line => line.StartsWith("some ", StringComparison.Ordinal));
        var field = some?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(part => part.StartsWith("avg10=", StringComparison.Ordinal));
        return field is not null
            && double.TryParse(field.AsSpan("avg10=".Length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var share)
            && share <= 100
            ? share
            : null;
    }
}
