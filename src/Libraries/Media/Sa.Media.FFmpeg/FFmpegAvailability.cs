namespace Sa.Media.FFmpeg;

/// <summary>Independent results of running FFmpeg and FFprobe with -version.</summary>
public sealed record FFmpegAvailability(ToolAvailability FFmpeg, ToolAvailability FFprobe)
{
    /// <summary>Both binaries started and identified themselves correctly.</summary>
    public bool IsAvailable => FFmpeg.IsAvailable && FFprobe.IsAvailable;
}

/// <summary>One tool's version check. Error may contain local paths and diagnostics.</summary>
/// <param name="ExecutablePath">Resolved path, if discovery succeeded.</param>
/// <param name="Version">Version token printed by the requested binary.</param>
/// <param name="Error">Discovery, execution or output error, if any.</param>
public sealed record ToolAvailability(string? ExecutablePath, string? Version, Exception? Error)
{
    /// <summary>The command succeeded and reported its version.</summary>
    public bool IsAvailable => Error is null && !string.IsNullOrWhiteSpace(Version);
}
