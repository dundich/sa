using Microsoft.Extensions.Options;

namespace Sa.Media.FFmpeg;

/// <summary>
/// Реализация <see cref="IFFmpegBuilder"/> по умолчанию: запоминает два настраивающих
/// намерения — конфигурационный раздел и действия конвейера <c>Options(...)</c> — чтобы
/// <see cref="Setup.AddSaFFmpeg"/> воспроизвёл их в своём фиксированном слоте.
/// </summary>
internal sealed class FFmpegBuilder : IFFmpegBuilder
{
    /// <summary>Apply code overrides after binding the configuration section.</summary>
    public IFFmpegBuilder Configure(Action<FFmpegOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Options(builder => builder.Configure(configure));
    }

    /// <summary>Действия конвейера, собранные через <see cref="Options"/>; Setup воспроизводит их после привязки секции.</summary>
    private readonly List<Action<OptionsBuilder<FFmpegOptions>>> _settingsActions = [];

    /// <summary>Действия конвейера, собранные через <see cref="Options"/>, в порядке вызовов.</summary>
    public IReadOnlyList<Action<OptionsBuilder<FFmpegOptions>>> SettingsActions => _settingsActions;

    /// <summary>Секция, записанная через <see cref="FromConfiguration"/>; Setup биндит её до действий <see cref="Options"/>.</summary>
    public string? ConfigSectionPath { get; private set; }

    public IFFmpegBuilder FromConfiguration(string configSectionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configSectionPath);
        if (ConfigSectionPath != null) throw new InvalidOperationException("Only one FFmpeg section can be bound.");
        ConfigSectionPath = configSectionPath;
        return this;
    }

    public IFFmpegBuilder Options(Action<OptionsBuilder<FFmpegOptions>> configureSettings)
    {
        ArgumentNullException.ThrowIfNull(configureSettings);
        _settingsActions.Add(configureSettings);
        return this;
    }
}
