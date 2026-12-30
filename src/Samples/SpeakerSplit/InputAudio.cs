using Sa.Media.FFmpeg;

namespace SpeakerSplit;

internal sealed class InputAudio : IDisposable
{
    private readonly DirectoryInfo? _temporary;

    private InputAudio(string path, DirectoryInfo? temporary = null)
    {
        WavePath = path;
        _temporary = temporary;
    }

    public string WavePath { get; }

    public static async Task<InputAudio> OpenAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string input = Path.GetFullPath(path);
        if (!Path.GetExtension(input).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            return new InputAudio(input);

        var temporary = Directory.CreateTempSubdirectory("SpeakerSplit-");
        try
        {
            string decoded = Path.Combine(temporary.FullName, "input.wav");
            await FFmpegClient.Create().Encoder.Raw.ExecuteAsync(
                ["-nostdin", "-n", "-v", "error", "-i", input, "-map", "0:a:0", "-ac", "1", "-ar", "8000", "-c:a", "pcm_f64le", decoded],
                throwOnError: true, cancellationToken: cancellationToken);
            return new InputAudio(decoded, temporary);
        }
        catch
        {
            temporary.Delete(recursive: true);
            throw;
        }
    }

    public void Dispose() => _temporary?.Delete(recursive: true);
}
