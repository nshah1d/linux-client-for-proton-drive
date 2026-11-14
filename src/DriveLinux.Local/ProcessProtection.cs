using DriveLinux.Local.Native;

namespace DriveLinux.Local;

/// <summary>The process's own protection of the secrets it holds in memory.</summary>
public static class ProcessProtection
{
    /// <summary>
    /// Marks the process not dumpable. The kernel then writes no core dump of it, whatever the core limit, and another
    /// process of the same user can neither trace it nor read its memory or its descriptors through /proc; only a process
    /// with CAP_SYS_PTRACE still can. The process goes on reading its own /proc entries. The mark lasts until the process
    /// ends, and a program it executes starts dumpable again.
    /// </summary>
    public static void Seal() => Linux.SetDumpable(false);

    /// <summary>Gets whether the process is marked not dumpable.</summary>
    internal static bool IsSealed => !Linux.IsDumpable();
}
