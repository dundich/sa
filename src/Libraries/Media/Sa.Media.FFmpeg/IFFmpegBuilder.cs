using Microsoft.Extensions.Options;

namespace Sa.Media.FFmpeg;

/// <summary>Configures one set of FFmpeg services.</summary>
public interface IFFmpegBuilder
{
    /// <summary>Bind one nonblank configuration section before applying code overrides.</summary>
    IFFmpegBuilder FromConfiguration(string configSectionPath);

    /// <summary>Apply code overrides after binding the configuration section.</summary>
    IFFmpegBuilder Configure(Action<FFmpegOptions> configure);

    /// <summary>Access the standard options pipeline for dependency-aware configuration, post-configuration and validation.</summary>
    IFFmpegBuilder Options(Action<OptionsBuilder<FFmpegOptions>> configureSettings);
}
