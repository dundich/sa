using System.Runtime.InteropServices;

namespace Sa.Data.TempFolder;

/// <summary>Atomic publication was refused because the destination exists.</summary>
public sealed class DestinationExistsException : IOException
{
    /// <summary>Creates a conflict exception for the specified destination.</summary>
    public DestinationExistsException(string destinationPath)
        : base($"Destination '{destinationPath}' already exists.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        DestinationPath = destinationPath;
    }

    /// <summary>Absolute path of the existing destination.</summary>
    public string DestinationPath { get; }
}

// File.Move can fall back to copy/delete across volumes. Never permit that on a guarded move.
internal static class AtomicRename
{
    internal static void Publish(string source, string destination, bool overwrite)
    {
        if (TryRename(source, destination, overwrite)) return;
        int error = Marshal.GetLastPInvokeError();
        if (!overwrite && (OperatingSystem.IsWindows() ? error is 80 or 183 : error == 17))
            throw new DestinationExistsException(destination);
        throw new IOException($"Atomic rename failed (OS error {error}).");
    }

    private static bool TryRename(string source, string destination, bool overwrite)
    {
        if (OperatingSystem.IsWindows()) return MoveFileEx(source, destination, overwrite ? 1 : 0) != 0;
        if (OperatingSystem.IsLinux()) return RenameAt(-100, source, -100, destination, overwrite ? 0 : 1) == 0;
        if (OperatingSystem.IsMacOS()) return RenameExclusive(source, destination, overwrite ? 0 : 4) == 0;
        throw new PlatformNotSupportedException("No atomic rename implementation.");
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MoveFileEx(string from, string to, int flags);

    // On Unix the runtime marshals CharSet.Ansi as UTF-8. Keep the system entry points exact.
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int RenameAt(int oldDirectory, string from, int newDirectory, string to, int flags);

    [DllImport("libSystem.B.dylib", EntryPoint = "renamex_np", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int RenameExclusive(string from, string to, int flags);
}
