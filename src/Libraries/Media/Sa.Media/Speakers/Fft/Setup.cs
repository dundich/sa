using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Binder.SourceGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers.Fft;

/// <summary>
/// Регистрирует разделитель двух голосов для моно WAV. Каждый профиль получает собственный
/// <see cref="IAcousticSeparator"/> и настройки <see cref="FftOptions"/>. Модели и GPU не требуются.
/// </summary>
/// <remarks>
/// <para>
/// Порядок применения настроек для каждого профиля — значения по умолчанию, затем секция
/// <c>IConfiguration</c>, затем делегат <c>configure</c>. По умолчанию <c>AddSaFft()</c>
/// читает <c>Sa:Media:Speakers:Fft</c>, а <c>AddKeyedSaFft("phone")</c> читает
/// <c>Sa:Media:Speakers:Fft:phone</c>. Параметр <c>sectionPath</c> заменяет весь путь.
/// Автоматическая привязка пропускается, если в DI нет <c>IConfiguration</c>.
/// При явном пути требуется <c>IConfiguration</c>. Реализация <see cref="IAcousticSeparator"/>
/// получает <c>IOptions&lt;FftOptions&gt;</c> своего профиля.
/// Именованные профили независимы, настройки профиля без ключа в них не копируются.
/// </para>
/// <list type="bullet">
/// <item><description><c>MinPitchHz = 72</c>, <c>MaxPitchHz = 360</c>. Границы поиска основного
/// тона обоих голосов, в Гц, включительно. Используйте чётные числа от 72 до 360.
/// Нижняя граница должна быть не выше 78% верхней, чтобы осталось место для двух групп.
/// Сужайте диапазон только когда известны высоты обоих голосов.</description></item>
/// <item><description><c>GateDepthDb = 35</c> (12–120 дБ). Порог тишины равен 90-му процентилю
/// уровня записи минус это значение. Увеличение помогает сохранить тихие ответы,
/// уменьшение отсекает больше фонового шума.</description></item>
/// <item><description><c>TimbreWeight = 0.30</c> (0–1). Вклад тембра в выбор спикера.
/// При нуле признаки тембра не вычисляются, экономия около 2,06 МиБ на час записи.</description></item>
/// <item><description><c>SwitchPenalty = 7</c> (0–100). Штраф за смену спикера равен
/// <c>2 + SwitchPenalty × громкость</c>, где громкость нормирована от 0 до 1.
/// Большие значения сглаживают переключения, но могут скрыть короткий ответ.</description></item>
/// <item><description><c>SeparateOverlaps = true</c>. При двух устойчивых тонах делит
/// спектр между дорожками. Значение <c>false</c> пропускает поиск второго тона и маску,
/// отдавая каждый речевой кадр одному спикеру.</description></item>
/// </list>
/// <para>
/// Хост проверяет настройки при запуске через <c>ValidateOnStart</c>. В обычном контейнере
/// проверка выполняется при первом получении настроек. Ошибки диапазонов приводят к
/// <see cref="OptionsValidationException"/>. При создании singleton фиксирует копию настроек.
/// Последующие изменения конфигурации не меняют созданный разделитель.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// services.AddSaFft();
/// services.AddKeyedSaFft("phone", o => o.GateDepthDb = 40);
/// var normal = provider.GetRequiredService&lt;IAcousticSeparator&gt;();
/// var phone = provider.GetRequiredKeyedService&lt;IAcousticSeparator&gt;("phone");
/// await phone.SeparateAsync("call.wav", "low.wav", "high.wav", cancellationToken);
/// </code>
/// </example>
public static class Setup
{
    private const string DefaultSection = "Sa:Media:Speakers:Fft";

    /// <summary>Регистрирует <see cref="IAcousticSeparator"/> и настройки без ключа через <c>IOptions&lt;FftOptions&gt;.Value</c>.</summary>
    /// <param name="services">Коллекция служб приложения.</param>
    /// <param name="configure">Изменения после привязки секции. По умолчанию отсутствуют.</param>
    /// <param name="sectionPath">Путь в IConfiguration. По умолчанию <c>Sa:Media:Speakers:Fft</c>.</param>
    /// <returns>Исходная коллекция служб.</returns>
    public static IServiceCollection AddSaFft(this IServiceCollection services,
        Action<FftOptions>? configure = null, string? sectionPath = null)
        => Register(services, null, configure, sectionPath);

    /// <summary>Регистрирует отдельный <see cref="IAcousticSeparator"/> и <c>IOptions&lt;FftOptions&gt;</c> по ключу.</summary>
    /// <param name="services">Коллекция служб приложения.</param>
    /// <param name="key">Непустой ключ с учётом регистра. Это также имя для <c>IOptionsMonitor&lt;FftOptions&gt;.Get(key)</c>.</param>
    /// <param name="configure">Изменения только данного профиля после привязки секции.</param>
    /// <param name="sectionPath">Полный путь в IConfiguration. По умолчанию <c>Sa:Media:Speakers:Fft:{key}</c>.</param>
    /// <returns>Исходная коллекция служб.</returns>
    /// <exception cref="InvalidOperationException">Такой разделитель уже зарегистрирован.</exception>
    public static IServiceCollection AddKeyedSaFft(this IServiceCollection services, string key,
        Action<FftOptions>? configure = null, string? sectionPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure, sectionPath);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key,
        Action<FftOptions>? configure, string? sectionPath)
    {
        return MediaRegistration.Register<IAcousticSeparator>(services, key, () =>
        {
            if (sectionPath is not null) ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
            var options = services.AddOptions<FftOptions>(key ?? Options.DefaultName);
            BindSettings(options, key, sectionPath);
            if (configure is not null) options.Configure(configure);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FftOptions>, Validator>());
            options.ValidateOnStart();

            if (key is null)
            {
                services.AddSingleton<IAcousticSeparator, AcousticSeparator>();
            }
            else
            {
                services.AddKeyedSingleton<IOptions<FftOptions>>(key, (sp, _) =>
                    Options.Create(sp.GetRequiredService<IOptionsMonitor<FftOptions>>().Get(key)));
                services.AddKeyedSingleton<IAcousticSeparator>(key, static (sp, name) =>
                    new AcousticSeparator(sp.GetRequiredKeyedService<IOptions<FftOptions>>(name)));
            }
        });
    }

    private static void BindSettings(OptionsBuilder<FftOptions> options, string? key, string? sectionPath)
    {
        if (sectionPath is not null)
        {
            options.BindConfiguration(sectionPath);
            return;
        }

        string path = key is null ? DefaultSection : $"{DefaultSection}:{key}";
        options.Configure<IServiceProvider>((settings, provider) =>
        {
            if (provider.GetService<IConfiguration>() is { } configuration)
                configuration.GetSection(path).Bind(settings);
        });
    }

    private sealed class Validator : IValidateOptions<FftOptions>
    {
        public ValidateOptionsResult Validate(string? name, FftOptions options) => options.Validate();
    }
}
