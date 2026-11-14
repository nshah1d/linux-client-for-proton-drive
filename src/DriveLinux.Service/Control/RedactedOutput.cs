using System.Text;

namespace DriveLinux.Service.Control;

/// <summary>
/// The process's standard output and standard error with every line passed through the redactor before it leaves, so
/// status lines, the engine's log, the drive trace and every message the commands print are redacted as the socket's
/// answers are. Under systemd both streams are the service's journal.
/// </summary>
/// <remarks>
/// <para>
/// A line is redacted whole, once it is complete, so a secret written in several pieces is still found. Text without a
/// final line break is redacted and written when the stream is flushed or the redaction ends.
/// </para>
/// <para>
/// One line is ever written past it: the one-time sign-in address, which the person signing in has to open and which
/// is registered as a secret precisely so that it reaches no log. It goes to the standard output the process started
/// with, through <see cref="WriteToPerson"/>, and nothing else does.
/// </para>
/// </remarks>
public static class RedactedOutput
{
    private static TextWriter? _original;

    /// <summary>
    /// Replaces the process's standard output and error with redacting writers over them until the result is disposed,
    /// which flushes what is pending and puts the original streams back.
    /// </summary>
    public static IDisposable Install(Redactor redactor)
    {
        var output = Console.Out;
        var error = Console.Error;
        var redactedOutput = new RedactingWriter(output, redactor);
        var redactedError = new RedactingWriter(error, redactor);
        _original = output;
        Console.SetOut(redactedOutput);
        Console.SetError(redactedError);
        return new Installed(() =>
        {
            redactedOutput.Flush();
            redactedError.Flush();
            Console.SetOut(output);
            Console.SetError(error);
            _original = null;
        });
    }

    /// <summary>Writes a line the person at the terminal must see as it is, past the redaction.</summary>
    public static void WriteToPerson(string text) => (_original ?? Console.Out).WriteLine(text);

    private sealed class Installed(Action restore) : IDisposable
    {
        private Action? _restore = restore;

        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}

/// <summary>A writer that redacts each complete line before passing it to the writer beneath.</summary>
/// <remarks>
/// An armoured OpenPGP block spans lines, and the redactor sees one line at a time, so the writer remembers that a block
/// has begun and is not yet ended: every line from the one that begins it to the one that ends it is masked whole, so no
/// line of its body or its end reaches the writer beneath, however the block is written in pieces.
/// </remarks>
public sealed class RedactingWriter(TextWriter inner, Redactor redactor) : TextWriter
{
    private const string ArmourBegins = "-----BEGIN PGP ";
    private const string ArmourEnds = "-----END PGP ";

    private readonly StringBuilder _pending = new();
    private readonly object _gate = new();
    private bool _insideArmour;

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        lock (_gate)
        {
            Append(value.ToString());
        }
    }

    public override void Write(char[] buffer, int index, int count)
    {
        lock (_gate)
        {
            Append(new string(buffer, index, count));
        }
    }

    public override void Write(string? value)
    {
        if (value is null)
        {
            return;
        }

        lock (_gate)
        {
            Append(value);
        }
    }

    public override void WriteLine(string? value)
    {
        lock (_gate)
        {
            Append((value ?? string.Empty) + "\n");
        }
    }

    public override Task WriteAsync(string? value)
    {
        Write(value);
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync(string? value)
    {
        WriteLine(value);
        return Task.CompletedTask;
    }

    public override Task WriteLineAsync()
    {
        WriteLine(string.Empty);
        return Task.CompletedTask;
    }

    /// <summary>Redacts and writes text still waiting for its line break, then flushes the writer beneath.</summary>
    public override void Flush()
    {
        lock (_gate)
        {
            if (_pending.Length > 0)
            {
                inner.Write(RedactLine(_pending.ToString()));
                _pending.Clear();
            }

            inner.Flush();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Flush();
        }

        base.Dispose(disposing);
    }

    private void Append(string text)
    {
        _pending.Append(text);
        var content = _pending.ToString();
        var end = content.LastIndexOf('\n');
        if (end < 0)
        {
            return;
        }

        foreach (var line in content[..end].Split('\n'))
        {
            inner.WriteLine(RedactLine(line));
        }

        _pending.Clear();
        _pending.Append(content[(end + 1)..]);
        inner.Flush();
    }

    /// <summary>Redacts one line, masking it whole while it lies inside an armoured block begun on an earlier line.</summary>
    private string RedactLine(string line)
    {
        if (_insideArmour)
        {
            // A block may end and another begin on the same line, so the line after it is inside one if a begin follows the last end.
            var ends = line.LastIndexOf(ArmourEnds, StringComparison.Ordinal);
            _insideArmour = ends < 0 || line.IndexOf(ArmourBegins, ends, StringComparison.Ordinal) >= 0;
            return Redactor.Mask;
        }

        var begins = line.LastIndexOf(ArmourBegins, StringComparison.Ordinal);
        _insideArmour = begins >= 0 && line.IndexOf(ArmourEnds, begins, StringComparison.Ordinal) < 0;
        return Neutralise(redactor.Redact(line));
    }

    /// <summary>
    /// The line with every character a terminal acts on rather than shows written out as its code point: the C0 controls
    /// but the tab, DEL, the C1 controls and the bidirectional controls that reorder what is shown. Remote text such as a
    /// file name then can neither move the cursor, rewrite what is already on the screen nor disguise itself.
    /// </summary>
    internal static string Neutralise(string line)
    {
        if (!line.Any(ActsOnTerminal))
        {
            return line;
        }

        var shown = new StringBuilder(line.Length + 16);
        foreach (var character in line)
        {
            if (ActsOnTerminal(character))
            {
                shown.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{(int)character:X4}");
            }
            else
            {
                shown.Append(character);
            }
        }

        return shown.ToString();
    }

    private static bool ActsOnTerminal(char character) =>
        (character < ' ' && character != '\t') || character is >= '\u007F' and <= '\u009F' or >= '‪' and <= '‮' or >= '⁦' and <= '⁩';
}
