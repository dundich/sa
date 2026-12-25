using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using System.ComponentModel.DataAnnotations;

namespace Sa.Media.FFmpegTests;

/// <summary>
/// Регистрация FFmpeg: что делает конвейер опций, в каком порядке и что достаёт до фабрики.
/// </summary>
public sealed class RegistrationTests : IDisposable
{
    private readonly string _testDir = Path.Combine(
        Path.GetTempPath(), $"ffmpeg_reg_{Path.GetRandomFileName()}");

    public RegistrationTests() => Directory.CreateDirectory(_testDir);

    public void Dispose()
    {
        try { Directory.Delete(_testDir, true); } catch { /* best effort */ }
    }

    static FFmpegOptions Options(IServiceProvider provider)
        => provider.GetRequiredService<IOptions<FFmpegOptions>>().Value;

    // ---------- null / повторная регистрация ----------

    [Fact]
    public void Register_Rejects_NullServices()
    {
        IServiceCollection services = TestValue.Null<IServiceCollection>();

        Assert.Throws<ArgumentNullException>(() => services.AddSaFFmpeg());
    }

    [Fact]
    public void Register_RejectsASecondCall()
    {
        // Безымянный FFmpegOptions принадлежит регистрации: второй вызов добавил бы ещё один
        // IConfigureOptions в тот же экземпляр, и обе Configure-функции применились бы — настройки
        // молча слились бы.
        var services = new ServiceCollection();
        services.AddSaFFmpeg();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddSaFFmpeg());

        Assert.Contains("already been registered", ex.Message, StringComparison.Ordinal);
        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<FFmpegOptions>));
    }

    [Fact]
    public void Register_ReturnsTheCollection_SoChainingWorks()
    {
        var services = new ServiceCollection();

        var returned = services.AddSaFFmpeg();

        Assert.Same(services, returned);
    }

    [Fact]
    public void Register_AddsTheValidatorOnce()
    {
        var services = new ServiceCollection();
        services.AddSaFFmpeg();

        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<FFmpegOptions>));
    }

    [Fact]
    public void Register_AddsTheExecutors()
    {
        var services = new ServiceCollection();
        services.AddSaFFmpeg();

        Assert.Contains(services, d => d.ServiceType == typeof(IFFmpegExecutor));
        Assert.Contains(services, d => d.ServiceType == typeof(IFFprobeExecutor));
        Assert.Contains(services, d => d.ServiceType == typeof(FFmpegClient));
        Assert.Contains(services, d => d.ServiceType == typeof(IPcmS16LeChannelManipulator));
        Assert.Contains(services, d => d.ServiceType == typeof(IProcessExecutor));
        Assert.Contains(services, d => d.ServiceType == typeof(IFFmpegLocator));
    }

    // ---------- нормализация (PostConfigure) ----------

    [Fact]
    public void Register_PostConfigures_ThePathsToFullPaths()
    {
        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o.Options(ob => ob.Configure(x =>
        {
            x.WritableDirectory = _testDir;
            x.ExecutablePath = "./data/input.wav";
        })));

        using var provider = services.BuildServiceProvider();

        var options = Options(provider);

        Assert.Equal(Path.GetFullPath(_testDir), options.WritableDirectory);
        Assert.Equal(Path.GetFullPath("./data/input.wav"), options.ExecutablePath);
        Assert.True(Path.IsPathFullyQualified(TestValue.Required(options.ExecutablePath)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Register_BlankPath_BecomesUnset_NotADirectoryNamedAfterSpaces(string value)
    {
        // Path.GetFullPath("   ") на Unix успешно возвращает путь (пробелы — легальное имя файла),
        // так что без guard'а пустая опция превратилась бы в каталог "   ", а валидация прошла бы.
        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o.Options(ob => ob.Configure(x =>
        {
            x.WritableDirectory = value;
            x.ExecutablePath = value;
        })));

        using var provider = services.BuildServiceProvider();

        var options = Options(provider);

        Assert.Null(options.WritableDirectory);
        Assert.Null(options.ExecutablePath);
    }

    [Fact]
    public void Register_PostConfiguresBeforeValidating()
    {
        // Путь из одних пробелов после нормализации становится «не задан», а значит проходит
        // проверку на файл — доказательство, что валидация идёт после PostConfigure.
        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o.Options(ob => ob.Configure(x => x.WritableDirectory = "   ")));

        using var provider = services.BuildServiceProvider();

        Assert.Null(Options(provider).WritableDirectory);
    }

    // ---------- callback, который получает OptionsBuilder ----------

    [Fact]
    public void Register_CallbackCanAddAPostConfigure()
    {
        var services = new ServiceCollection();

        services.AddSaFFmpeg(o => o
            .Options(ob => ob.Configure(x => x.TimeoutSeconds = 5)
            .PostConfigure(x => x.TimeoutSeconds = 120)));

        using var provider = services.BuildServiceProvider();

        Assert.Equal(120, Options(provider).TimeoutSeconds);
    }

    [Fact]
    public void Register_CallbackPostConfigure_SeesTheNormalisedValue()
    {
        string? seen = null;

        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o
            .Options(ob => ob.Configure(x => x.WritableDirectory = _testDir)
            .PostConfigure(x => seen = x.WritableDirectory)));

        using var provider = services.BuildServiceProvider();

        // Материализует опции именно чтение .Value — сам IOptions<T> ленив.
        _ = Options(provider);

        Assert.Equal(Path.GetFullPath(_testDir), seen);
    }

    [Fact]
    public void Register_CallbackCanAddValidation()
    {
        var services = new ServiceCollection();

        services.AddSaFFmpeg(o => o
            .Options(ob => ob.Configure(x => x.TimeoutSeconds = 1)
            .Validate(x => x.TimeoutSeconds >= 60, "TimeoutSeconds must be at least 60.")));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => Options(provider));

        Assert.Contains("at least 60", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_CallbackValidation_AddsToTheBuiltInChecks()
    {
        // Validate из callback не заменяет встроенную проверку: сообщаются обе ошибки.
        var services = new ServiceCollection();

        services.AddSaFFmpeg(o => o
            .Options(ob => ob.Configure(x => { x.TimeoutSeconds = -1; x.ExecutablePath = _testDir; })
            .Validate(x => x.ExecutablePath is null, "ExecutablePath must be unset.")));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => Options(provider));

        Assert.Contains("TimeoutSeconds", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ExecutablePath must be unset", ex.Message, StringComparison.Ordinal);
    }

    // ---------- биндинг секции ----------

    [Fact]
    public void Register_BindsAConfigurationSection()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ffmpeg:ExecutablePath"] = "./data/input.wav",
                ["Ffmpeg:WritableDirectory"] = "/tmp/out",
                ["Ffmpeg:TimeoutSeconds"] = "300",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSaFFmpeg(b => b.FromConfiguration("Ffmpeg"));

        using var provider = services.BuildServiceProvider();

        var options = Options(provider);

        Assert.Equal(Path.GetFullPath("./data/input.wav"), options.ExecutablePath);
        Assert.Equal(Path.GetFullPath("/tmp/out"), options.WritableDirectory);
        Assert.Equal(300, options.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromMinutes(5), options.Timeout);
    }

    [Fact]
    public void Register_ConfigureCallback_OverridesTheBoundSection()
    {
        // Options(...) воспроизводится после BindConfiguration, поэтому его Configure — последнее слово.
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ffmpeg:TimeoutSeconds"] = "300",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSaFFmpeg(o => o
            .FromConfiguration("Ffmpeg")
            .Options(ob => ob.Configure(x => x.TimeoutSeconds = 30)));

        using var provider = services.BuildServiceProvider();

        Assert.Equal(30, Options(provider).TimeoutSeconds);
    }

    [Fact]
    public void Register_WithoutASection_WorksWithoutConfiguration()
    {
        // BindConfiguration вызывается только когда задан путь, поэтому контейнер вовсе без
        // IConfiguration обязан работать и сохранять значения по умолчанию.
        var services = new ServiceCollection();
        services.AddSaFFmpeg();

        using var provider = services.BuildServiceProvider();

        var options = Options(provider);

        Assert.Null(options.ExecutablePath);
        Assert.Null(options.WritableDirectory);
        Assert.Null(options.TimeoutSeconds);
        Assert.Null(options.Timeout);
    }

    // ---------- валидация ----------

    [Fact]
    public void Register_FailsValidation_OnResolve_NotOnRegistration()
    {
        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o.Options(ob => ob.Configure(x => x.TimeoutSeconds = -1)));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => Options(provider));

        Assert.Contains("TimeoutSeconds", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_ZeroTimeout_IsAllowed_AndMeansTheDefault()
    {
        var services = new ServiceCollection();
        services.AddSaFFmpeg(o => o.Options(ob => ob.Configure(x => x.TimeoutSeconds = 0)));

        using var provider = services.BuildServiceProvider();

        var options = Options(provider);

        Assert.Null(options.Timeout);
    }

    [Fact]
    public void Validate_IsUsableOutsideDi()
    {
        // Собственный тип исключения у Validate() оставлен именно для этого сценария.
        var options = new FFmpegOptions { TimeoutSeconds = -1 };

        Assert.Throws<ValidationException>(() => options.Validate());
    }

    [Fact]
    public void Validate_AcceptsTheDefaults()
    {
        var options = new FFmpegOptions();

        options.Validate();
    }
}
