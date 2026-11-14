using DriveLinux.Service.Control;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The serialised collection for tests that replace the process's standard streams.</summary>
[CollectionDefinition(nameof(StandardStreams), DisableParallelization = true)]
public sealed class StandardStreams;

/// <summary>
/// Everything the service writes to its standard output and error passes through the redactor line by line, whatever
/// pieces it is written in; only the sign-in address is written past it.
/// </summary>
[Collection(nameof(StandardStreams))]
public sealed class RedactedOutputTests
{
    private const string Secret = "sentinel-0a1b2c3d4e5f";

    [Fact]
    public void LineHoldingASecretIsRedacted()
    {
        var (writer, written) = Writer();

        writer.WriteLine($"root 1 /home/user/{Secret}: Failed: refused for {Secret}");

        Assert.Equal($"root 1 /home/user/{Redactor.Mask}: Failed: refused for {Redactor.Mask}\n", written.ToString());
    }

    /// <summary>
    /// An armoured block written over several lines, in one piece or in many, leaves no line of its body or its end, and
    /// the lines either side of it pass as they were.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArmouredBlockOverSeveralLinesIsMaskedWhole(bool inPieces)
    {
        var (writer, written) = Writer();
        var block = "before\nengine: -----BEGIN PGP MESSAGE-----\n\nwcFMA0bodyLineOne\nbodyLineTwo==\n-----END PGP MESSAGE-----\nafter\n";

        if (inPieces)
        {
            foreach (var piece in block.Chunk(7))
            {
                writer.Write(new string(piece));
            }
        }
        else
        {
            writer.Write(block);
        }

        var text = written.ToString();
        Assert.DoesNotContain("body", text, StringComparison.Ordinal);
        Assert.DoesNotContain("END PGP", text, StringComparison.Ordinal);
        Assert.Equal($"before\nengine: {Redactor.Mask}\n{Redactor.Mask}\n{Redactor.Mask}\n{Redactor.Mask}\n{Redactor.Mask}\nafter\n", text);
    }

    /// <summary>A line on which one armoured block ends and another begins leaves the second block's body masked too.</summary>
    [Fact]
    public void ABlockBegunWhereAnotherEndsIsMaskedWhole()
    {
        var (writer, written) = Writer();

        writer.Write("-----BEGIN PGP MESSAGE-----\nbodyOne\n-----END PGP MESSAGE----- -----BEGIN PGP SIGNATURE-----\nbodyTwo\n-----END PGP SIGNATURE-----\nafter\n");

        Assert.DoesNotContain("body", written.ToString(), StringComparison.Ordinal);
        Assert.EndsWith("\nafter\n", written.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void SecretWrittenInPiecesIsRedacted()
    {
        var (writer, written) = Writer();

        writer.Write("before sentinel-0a1b");
        writer.Write('2');
        writer.Write("c3d4e5f after\nnext");
        writer.Flush();

        Assert.Equal($"before {Redactor.Mask} after\nnext", written.ToString());
    }

    [Fact]
    public async Task LineWrittenAsynchronouslyIsRedacted()
    {
        var (writer, written) = Writer();

        await writer.WriteLineAsync($"engine Warning: {Secret}");

        Assert.Equal($"engine Warning: {Redactor.Mask}\n", written.ToString());
    }

    [Fact]
    public void InstalledRedactionCoversBothStreamsAndOnlyThePersonLinePassesIt()
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var redactor = new Redactor();
            redactor.Register(Secret);
            using (RedactedOutput.Install(redactor))
            {
                Console.Out.WriteLine($"status {Secret}");
                Console.Error.WriteLine($"trace {Secret}");
                RedactedOutput.WriteToPerson($"https://example.invalid/{Secret}");
            }

            Console.Out.WriteLine("after");
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }

        Assert.Equal([$"status {Redactor.Mask}", $"https://example.invalid/{Secret}", "after"], output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal($"trace {Redactor.Mask}\n", error.ToString());
    }

    /// <summary>
    /// Remote text written to the terminal cannot act on it: an escape sequence, a carriage return, DEL, a C1 control and a
    /// bidirectional override in a name are each written out as their code points, while tabs and ordinary text outside
    /// ASCII pass as they are.
    /// </summary>
    [Fact]
    public void ControlCharactersInALineAreWrittenOutRatherThanActedOn()
    {
        var (writer, written) = Writer();

        writer.WriteLine("name\u001b[2J\u001b]0;owned\u0007 over\rwritten\u007f\u009b‮exe.txt\tété");

        Assert.Equal("name\\u001B[2J\\u001B]0;owned\\u0007 over\\u000Dwritten\\u007F\\u009B\\u202Eexe.txt\tété\n", written.ToString());
    }

    private static (RedactingWriter Writer, StringWriter Written) Writer()
    {
        var redactor = new Redactor();
        redactor.Register(Secret);
        var written = new StringWriter { NewLine = "\n" };
        return (new RedactingWriter(written, redactor), written);
    }
}
