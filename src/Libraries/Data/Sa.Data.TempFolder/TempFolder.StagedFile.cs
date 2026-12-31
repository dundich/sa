using System.Collections.Concurrent;

namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
    /// <summary>
    /// Owns one sibling file until publication. Register before creation and unregister after
    /// rename or cleanup. User files with similar names remain ordinary files.
    /// </summary>
    internal sealed class StagedFile(TempFolder owner, string directory) : IDisposable
    {
        private static readonly ConcurrentDictionary<string, byte> Active = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private bool _registered;
        private bool _ownsFile;

        internal string FilePath { get; } = Path.Combine(directory, $".sa-{Guid.CreateVersion7():N}.tmp");

        internal static bool ShouldSkip(string path)
        {
            var name = Path.GetFileName(path.AsSpan());
            return name.Length == 40 && name.StartsWith(".sa-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(name[4..^4], "N", out _) &&
                // Enumeration can return a name just after publication removed it.
                (Active.ContainsKey(path) || !File.Exists(path));
        }

        internal Task WriteAsync(Stream source, CancellationToken cancellationToken)
            => StageAsync(source, null, cancellationToken);

        internal Task CopyAsync(FileStream source, CancellationToken cancellationToken)
            => StageAsync(source, source, cancellationToken);

        private async Task StageAsync(Stream source, FileStream? metadata, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = CopyBufferSize
            };
            if (metadata is null && source.CanSeek)
            {
                var remaining = source.Length - source.Position;
                if (remaining is > 0 and <= int.MaxValue) settings.PreallocationSize = remaining;
            }
            if (metadata is not null && !OperatingSystem.IsWindows())
            {
                // Use ordinary permissions subject to umask, without special mode bits.
                settings.UnixCreateMode = File.GetUnixFileMode(metadata.SafeFileHandle) & (UnixFileMode)0x1FF;
            }

            if (!Active.TryAdd(FilePath, 0)) throw new IOException("Staging file already in use.");
            _registered = true;
            await using var output = new FileStream(FilePath, settings);
            _ownsFile = true;
            await source.CopyToAsync(output, CopyBufferSize, cancellationToken).ConfigureAwait(false);
            if (metadata is not null)
            {
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                File.SetLastWriteTimeUtc(output.SafeFileHandle, File.GetLastWriteTimeUtc(metadata.SafeFileHandle));
                if (OperatingSystem.IsWindows())
                {
                    const FileAttributes preserved = FileAttributes.ReadOnly | FileAttributes.Hidden |
                        FileAttributes.Archive | FileAttributes.System;
                    File.SetAttributes(output.SafeFileHandle, File.GetAttributes(metadata.SafeFileHandle) & preserved);
                }
            }
        }

        internal void Publish(string destination, bool overwrite, bool native)
        {
            if (native) AtomicRename.Publish(FilePath, destination, overwrite);
            else File.Move(FilePath, destination, overwrite);
            _ownsFile = false;
        }

        public void Dispose()
        {
            if (!_registered) return;
            _registered = false;
            try
            {
                if (_ownsFile) owner.DeletePartialWrite(FilePath);
            }
            finally
            {
                Active.TryRemove(FilePath, out _);
            }
        }
    }
}
