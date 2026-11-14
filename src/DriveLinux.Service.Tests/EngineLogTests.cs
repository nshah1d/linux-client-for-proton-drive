using DriveLinux.Service.Remote;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The engine's diagnostic log is off unless a level is named, and then writes whole lines at that level and above.</summary>
public sealed class EngineLogTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("loud")]
    [InlineData("42")]
    public void NoLevelNamedWritesNothing(string? level)
    {
        Assert.Same(NullLoggerFactory.Instance, EngineLog.Factory(TextWriter.Null, level));
    }

    [Fact]
    public void NamedLevelWritesThatLevelAndAbove()
    {
        using var output = new StringWriter();
        var logger = EngineLog.Factory(output, "information").CreateLogger("Engine.Category");

        logger.Log(LogLevel.Debug, default, "below the level", null, (text, _) => text);
        logger.Log(LogLevel.Information, default, "at the level", null, (text, _) => text);
        logger.Log(LogLevel.Error, default, "above the level", new InvalidOperationException("failed"), (text, _) => text);

        Assert.Equal(
            ["engine Information Engine.Category: at the level", "engine Error Engine.Category: above the level | InvalidOperationException: failed"],
            output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')));
    }
}
