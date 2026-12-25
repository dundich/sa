namespace Sa.Media.FFmpeg;

/// <summary>
/// Locates the FFmpeg and FFprobe executables used by the library.
/// </summary>
public interface IFFmpegLocator
{
    /// <summary>
    /// Путь к исполняемому файлу ffmpeg: сначала каталог приложения, затем бандл <c>sa/native</c> рядом с приложением,
    /// затем ffmpeg из <c>PATH</c>.
    /// </summary>
    string FindFFmpegExecutablePath();

    /// <summary>
    /// Путь к ffprobe, лежащему рядом с <paramref name="ffmpegExecutablePath"/>.
    /// Выбрасывает <see cref="FileNotFoundException"/>, если рядом с ffmpeg нет ffprobe.
    /// </summary>
    string FindFFprobeExecutablePath(string ffmpegExecutablePath);
}
