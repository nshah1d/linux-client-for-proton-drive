using Xunit;

namespace DriveLinux.Service.Tests;

/// <summary>The line a failed command writes names the innermost cause, so a missing native library is named.</summary>
public sealed class FailureTextTests
{
    [Fact]
    public void AFailureWrappingAnotherNamesItsInnermostCause()
    {
        var missing = new DllNotFoundException("Unable to load shared library 'e_sqlite3' or one of its dependencies.");
        var wrapped = new TypeInitializationException("Microsoft.Data.Sqlite.SqliteConnection", missing);

        var text = FailureText.Describe(wrapped);

        Assert.StartsWith(wrapped.Message, text, StringComparison.Ordinal);
        Assert.Contains("e_sqlite3", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailureOfItsOwnIsToldByItsMessage() =>
        Assert.Equal("The store is locked", FailureText.Describe(new InvalidOperationException("The store is locked")));
}
