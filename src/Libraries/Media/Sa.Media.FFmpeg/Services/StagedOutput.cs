namespace Sa.Media.FFmpeg.Services;

internal sealed class StagedOutput : IDisposable
{
    private readonly string _destination;
    private readonly bool _overwrite;
    private readonly string _format;
    private bool _reserved;

    internal StagedOutput(string destination, bool overwrite, string format = "wav")
    {
        _destination = Path.GetFullPath(destination);
        _overwrite = overwrite;
        _format = format;
        TemporaryPath = Path.Combine(Path.GetDirectoryName(_destination)
            ?? throw new IOException($"Expected an output file: '{destination}'."), $".sa-ffmpeg-{Guid.NewGuid():N}.tmp");
    }

    internal string Destination => _destination;

    internal string TemporaryPath { get; }

    internal void CheckDestination()
    {
        if (Directory.Exists(_destination))
            throw new IOException($"Output path is a directory: '{_destination}'.");
        if (!_overwrite && File.Exists(_destination))
            throw new IOException($"Output file already exists: '{_destination}'.");
    }

    internal StagedOutput Reserve()
    {
        // CreateNew establishes ownership. All muxers are specified explicitly, so the temporary
        // extension does not participate in format selection.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(TemporaryPath, options);
        _reserved = true;
        return this;
    }

    internal long Validate(string standardError)
    {
        var file = new FileInfo(TemporaryPath);
        if (!file.Exists || file.LinkTarget != null || !OutputValidation.IsValid(file, _format))
        {
            throw new OutputValidationException(
                $"FFmpeg did not produce a valid {_format} file for '{_destination}'.{Environment.NewLine}{standardError}");
        }
        return file.Length;
    }

    internal void Publish()
    {
        // Both names are in the same directory. The move itself enforces create-only across
        // competing writers, even if the destination appeared while the encoder was running.
        File.Move(TemporaryPath, _destination, _overwrite);
        _reserved = false;
    }

    internal void PublishPair(StagedOutput second)
    {
        string? backup = null;
        if (_overwrite && File.Exists(_destination))
        {
            backup = TemporaryPath + ".bak";
            File.Replace(TemporaryPath, _destination, backup);
        }
        else
        {
            File.Move(TemporaryPath, _destination, overwrite: false);
        }
        _reserved = false;

        try
        {
            second.Publish();
        }
        catch (Exception publication)
        {
            Restore(backup, publication);
            throw;
        }

        if (backup != null) TryDelete(backup);
    }

    private void Restore(string? backup, Exception publication)
    {
        try
        {
            if (backup is null)
                File.Delete(_destination);
            else
                File.Move(backup, _destination, overwrite: true);
        }
        catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
        {
            // Leave any backup in place for recovery.
            throw new IOException($"Could not roll back '{_destination}'. Backup: '{backup}'.",
                new AggregateException(publication, rollback));
        }
    }

    public void Dispose()
    {
        if (_reserved) TryDelete(TemporaryPath);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A cleanup error cannot undo a commit or replace the original failure.
        }
    }
}
