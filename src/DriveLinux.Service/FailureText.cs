namespace DriveLinux.Service;

/// <summary>
/// How a failure that ends a command is told: its own message and, where it wraps another failure, the innermost cause.
/// A native library that cannot be loaded surfaces as the managed type that failed to initialise, so without the cause the
/// line names the type and never the library that is missing.
/// </summary>
internal static class FailureText
{
    public static string Describe(Exception exception)
    {
        var cause = exception.GetBaseException();
        return ReferenceEquals(cause, exception) || string.Equals(cause.Message, exception.Message, StringComparison.Ordinal)
            ? exception.Message
            : $"{exception.Message}: {cause.Message}";
    }
}
