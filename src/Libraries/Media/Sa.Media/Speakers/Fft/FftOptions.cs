using Microsoft.Extensions.Options;
using Sa.Media.Speakers.Fft.Core;

namespace Sa.Media.Speakers.Fft;

/// <summary>Параметры разделения двух голосов для <see cref="ISpeakerSeparator"/>.</summary>
public sealed class FftOptions
{
    /// <summary>Нижняя граница основного тона в Гц. По умолчанию 72. Шаг сетки 2 Гц.</summary>
    public int MinPitchHz { get; set; } = PitchDetector.MinPitch;

    /// <summary>Верхняя граница основного тона в Гц. По умолчанию 360. Шаг сетки 2 Гц.</summary>
    public int MaxPitchHz { get; set; } = PitchDetector.MaxPitch;

    /// <summary>На сколько дБ порог тишины ниже 90-го процентиля уровня. Диапазон 12–120, по умолчанию 35.</summary>
    public int GateDepthDb { get; set; } = 35;

    /// <summary>Вес тембра от 0 до 1. По умолчанию 0,30. Ноль отключает вычисление и хранение признаков тембра.</summary>
    public double TimbreWeight { get; set; } = 0.30;

    /// <summary>Дополнительный штраф за смену голоса в громкой речи. Диапазон 0–100, по умолчанию 7.</summary>
    public double SwitchPenalty { get; set; } = 7;

    /// <summary>Искать одновременную речь и разделять её гармонической маской. По умолчанию включено.</summary>
    public bool SeparateOverlaps { get; set; } = true;

    internal FftOptions Snapshot()
    {
        var copy = (FftOptions)MemberwiseClone();
        var result = copy.Validate();
        if (result.Failed)
            throw new OptionsValidationException(Options.DefaultName, typeof(FftOptions), result.Failures);
        return copy;
    }

    internal ValidateOptionsResult Validate()
    {
        if (MinPitchHz is < PitchDetector.MinPitch or > PitchDetector.MaxPitch || MinPitchHz % PitchDetector.Step != 0)
            return ValidateOptionsResult.Fail($"{nameof(MinPitchHz)} must be even and in [72, 360] Hz.");
        if (MaxPitchHz is < PitchDetector.MinPitch or > PitchDetector.MaxPitch || MaxPitchHz % PitchDetector.Step != 0)
            return ValidateOptionsResult.Fail($"{nameof(MaxPitchHz)} must be even and in [72, 360] Hz.");
        if (MinPitchHz > MaxPitchHz * PitchRange.LowerRatio)
            return ValidateOptionsResult.Fail($"{nameof(MinPitchHz)} must not exceed 78% of {nameof(MaxPitchHz)}.");
        if (GateDepthDb is < 12 or > 120)
            return ValidateOptionsResult.Fail($"{nameof(GateDepthDb)} must be in [12, 120] dB.");
        if (TimbreWeight is not (>= 0 and <= 1))
            return ValidateOptionsResult.Fail($"{nameof(TimbreWeight)} must be in [0, 1].");
        if (SwitchPenalty is not (>= 0 and <= 100))
            return ValidateOptionsResult.Fail($"{nameof(SwitchPenalty)} must be in [0, 100].");
        return ValidateOptionsResult.Success;
    }
}
