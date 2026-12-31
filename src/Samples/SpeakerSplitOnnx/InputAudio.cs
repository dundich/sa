using Sa.Media.FFmpeg;

namespace SpeakerSplitOnnx;

internal sealed class InputAudio : IDisposable
{
    private readonly DirectoryInfo? _temporary;

    private InputAudio(string path, DirectoryInfo? temporary = null)
    {
        WavePath = path;
        _temporary = temporary;
    }

    public string WavePath { get; }

    public static Task<InputAudio> OpenAsync(string path, CancellationToken cancellationToken)
        => OpenAsync(path, FFmpegClient.Create(), cancellationToken);

    public static async Task<InputAudio> OpenAsync(string path, FFmpegClient client, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string input = Path.GetFullPath(path);
        if (!Path.GetExtension(input).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            return new InputAudio(input);

        var temporary = Directory.CreateTempSubdirectory("SpeakerSplitOnnx-");
        try
        {
            string decoded = Path.Combine(temporary.FullName, "input.wav");
            await client.Encoder.Raw.ExecuteAsync(
                ["-nostdin", "-n", "-v", "error", "-i", input, "-map", "0:a:0", "-ac", "1", "-c:a", "pcm_f64le", decoded],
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
