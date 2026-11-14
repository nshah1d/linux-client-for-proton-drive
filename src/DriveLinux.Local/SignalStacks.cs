using DriveLinux.Local.Native;

namespace DriveLinux.Local;

/// <summary>
/// The alternate stacks the process's threads handle signals on, which must be large enough for the .NET runtime's
/// thread suspension handler once Proton's cryptography has loaded.
/// </summary>
/// <remarks>
/// <para>
/// The runtime installs a 16 KiB alternate stack on every thread it creates and handles only SIGSEGV on it. Proton's
/// cryptography is a Go shared library, and when it loads, Go's runtime adds SA_ONSTACK to the handler already
/// installed for each signal it does not take over, so that no handler runs on a goroutine's small stack. The runtime's
/// suspension signal, the first real-time signal, is then handled on the 16 KiB stack, and the suspension work its
/// handler does there can need more: the kernel cannot place the next frame, and the process dies with SIGSEGV.
/// </para>
/// <para>
/// The client's native library libdrivelinux_altstack.so, preloaded by the unit and the launcher, gives every thread
/// that installs a smaller stack one of <see cref="Required"/> bytes in its place. The runtime then handles the signal
/// with room to spare, Go keeps the flag it needs, and the runtime's suspension of threads, which collections depend
/// on, is left as it is.
/// </para>
/// </remarks>
public static class SignalStacks
{
    /// <summary>The size every thread's alternate stack must reach: the size the preloaded library installs.</summary>
    public const long Required = 1L << 20;

    /// <summary>Gets the size of the calling thread's alternate signal stack, or 0 when it has none.</summary>
    public static long CurrentThread => Linux.AlternateSignalStackSize();

    /// <summary>Gets whether the calling thread's alternate signal stack reaches <see cref="Required"/>.</summary>
    public static bool CurrentThreadSufficient => CurrentThread >= Required;

    /// <summary>
    /// Gets whether the runtime's thread suspension signal is handled on the alternate stack, which Proton's cryptography
    /// sets when it loads and the runtime alone never does.
    /// </summary>
    public static bool SuspensionSignalOnAlternateStack => Linux.HandledOnAlternateStack(Linux.FirstRealTimeSignal());
}
