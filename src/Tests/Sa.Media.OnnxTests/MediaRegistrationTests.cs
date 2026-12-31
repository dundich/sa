using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.Echo;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;
using Sa.Media.Speakers.Onnx;
using Sa.Media.Speakers.Onnx.Configuration;
using Sa.Media.Speakers.Onnx.Core;

namespace Sa.Media.OnnxTests;

public sealed class MediaRegistrationTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Model(string role) : ISpeakerModel, IDisposable
    {
        public int Disposals { get; private set; }

        float[] ISpeakerModel.InferWindow(Memory<float> input, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (role == "segment")
            {
                Assert.Equal(160000, input.Length);
                var scores = new float[589 * 7];
                for (int i = 0; i < 589; i++) scores[i * 7 + (i < 120 ? 1 : i < 240 ? 4 : 2)] = 1;
                return scores;
            }
            if (role == "embed")
            {
                double sum = 0;
                foreach (float sample in input.Span) sum += sample;
                return sum > 0 ? [1, 0] : [0, 1];
            }
            Assert.Equal("split", role);
            var pair = new float[input.Length * 2];
            for (int i = 0; i < input.Length; i++)
                pair[2 * i + (input.Span[i] < 0 ? 1 : 0)] = input.Span[i];
            return pair;
        }

        public void Dispose() => Disposals++;
    }

    private static void Models(SpeakerBuilder b) => b
        .UseSegmentation((_, _) => new Model("segment"))
        .UseEmbedding((_, _) => new Model("embed"))
        .UseSeparation((_, _) => new Model("split"));

    [Fact]
    public void Onnx_IsAnOptionalDependencyOfTheApplication()
    {
        var media = typeof(ISpeakerSeparator).Assembly;
        var onnx = typeof(OnnxSpeakerOptions).Assembly;
        Assert.Equal("Sa.Media", media.GetName().Name);
        Assert.Equal("Sa.Media.Onnx", onnx.GetName().Name);
        Assert.Same(onnx, typeof(TwoSpeakerSeparator).Assembly);
        Assert.DoesNotContain(media.GetReferencedAssemblies(),
            reference => reference.Name is "Sa.Media.Onnx" or "Microsoft.ML.OnnxRuntime");
        Assert.Contains(onnx.GetReferencedAssemblies(), reference => reference.Name == "Microsoft.ML.OnnxRuntime");
    }

    [Fact]
    public void Speakers_ShareOneServiceAndRequireDistinctKeys()
    {
        var services = new ServiceCollection().AddSaFft().AddKeyedSaOnnxSpeakers("model");
        Assert.Throws<InvalidOperationException>(() => services.AddSaOnnxSpeakers());
        Assert.Throws<InvalidOperationException>(() => services.AddKeyedSaFft("model"));
        using var provider = services.BuildServiceProvider();
        Assert.Same(typeof(ISpeakerSeparator).Assembly, provider.GetRequiredService<ISpeakerSeparator>().GetType().Assembly);
        Assert.IsType<TwoSpeakerSeparator>(provider.GetRequiredKeyedService<ISpeakerSeparator>("model"));
        Assert.Null(provider.GetService<TwoSpeakerSeparator>());
    }

    [Fact]
    public void NamedOptions_BindBeforeOverridesAndKeepKeysIndependent()
    {
        using var configuration = new ConfigurationManager();
        configuration["Media:Speakers:Onnx:ModelsDirectory"] = "default-models";
        configuration["Media:Speakers:Onnx:CacheDirectory"] = "default-cache";
        configuration["Audio:Voice:Threads"] = "0";
        configuration["Audio:Voice:ModelsDirectory"] = "local";
        configuration["Audio:Echo:MaskFloor"] = "0.37";
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        Assert.Same(services, services.AddSaEcho().AddSaSpeakers(Models).AddKeyedSaSpeakers("default", Models)
            .AddKeyedSaEcho("call", sectionPath: "Audio:Echo")
            .AddKeyedSaSpeakers("call", b =>
            {
                Models(b);
                b.Configure(o => o.Threads = 1).FromConfiguration("Audio:Voice")
                    .Options(o => o.PostConfigure(x => x.CacheDirectory = "cache"));
            }));
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var options = provider.GetRequiredService<IOptionsMonitor<OnnxSpeakerOptions>>().Get("call");
        Assert.Equal(1, options.Threads);
        Assert.Equal("local", options.ModelsDirectory);
        Assert.Equal("cache", options.CacheDirectory);
        Assert.Null(provider.GetRequiredService<IOptions<OnnxSpeakerOptions>>().Value.CacheDirectory);
        Assert.Equal("models", provider.GetRequiredService<IOptionsMonitor<OnnxSpeakerOptions>>().Get("default").ModelsDirectory);
        Assert.Equal(0.37, provider.GetRequiredService<IOptionsMonitor<EchoOptions>>().Get("call").MaskFloor);
        Assert.Equal(0.01, provider.GetRequiredService<IOptions<EchoOptions>>().Value.MaskFloor);
        Assert.NotSame(provider.GetRequiredService<IEchoSeparator>(), provider.GetRequiredKeyedService<IEchoSeparator>("call"));
        Assert.NotSame(provider.GetRequiredService<ISpeakerSeparator>(), provider.GetRequiredKeyedService<ISpeakerSeparator>("call"));
    }

    [Fact]
    public void Onnx_DefaultSectionPrecedesOverridesAndExplicitSectionReplacesIt()
    {
        using var configuration = new ConfigurationManager();
        configuration["Media:Speakers:Onnx:ModelsDirectory"] = "default-models";
        configuration["Media:Speakers:Onnx:CacheDirectory"] = "default-cache";
        configuration["Other:ModelsDirectory"] = "other-models";
        using var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSaOnnxSpeakers()
            .AddKeyedSaOnnxSpeakers("named", o => o.CacheDirectory = "override")
            .AddKeyedSaOnnxSpeakers("other", sectionPath: "Other")
            .BuildServiceProvider();

        var options = provider.GetRequiredService<IOptionsMonitor<OnnxSpeakerOptions>>();
        Assert.Equal("default-cache", options.CurrentValue.CacheDirectory);
        Assert.Equal("default-models", options.Get("named").ModelsDirectory);
        Assert.Equal("override", options.Get("named").CacheDirectory);
        Assert.Equal("other-models", options.Get("other").ModelsDirectory);
        Assert.Null(options.Get("other").CacheDirectory);
    }

    [Fact]
    public void Onnx_UsesTheConfiguredDirectoryForEachKeyAndLoadsOnlyOnDemand()
    {
        using var configuration = new ConfigurationManager();
        string root = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        configuration["Media:Speakers:Onnx:ModelsDirectory"] = root;
        configuration["Audio:Calls:ModelsDirectory"] = Path.Combine(root, "calls");
        using var provider = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSaOnnxSpeakers()
            .AddKeyedSaOnnxSpeakers("call", sectionPath: "Audio:Calls")
            .BuildServiceProvider();
        var first = Assert.IsType<TwoSpeakerSeparator>(provider.GetRequiredService<ISpeakerSeparator>());
        var second = Assert.IsType<TwoSpeakerSeparator>(provider.GetRequiredKeyedService<ISpeakerSeparator>("call"));
        Assert.NotSame(first, second);
        Assert.Equal(Path.Combine(root, "segmentation.onnx"),
            Assert.Throws<FileNotFoundException>(() => first.Separate([0], TestToken)).FileName);
        Assert.Equal(Path.Combine(root, "calls", "segmentation.onnx"),
            Assert.Throws<FileNotFoundException>(() => second.Separate([0], TestToken)).FileName);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void InvalidSettings_FailBeforeCreatingModels()
    {
        using var provider = new ServiceCollection()
            .AddSaEcho(o => o.MaskFloor = double.NaN)
            .AddSaSpeakers(b =>
            {
                Models(b);
                b.Configure(o => o.Threads = 0);
            })
            .AddKeyedSaSpeakers("broken", b =>
            {
                Models(b);
                b.Configure(o => o.MaxConcurrentSeparations = 0);
            }).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IEchoSeparator>());
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<ISpeakerSeparator>());
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredKeyedService<ISpeakerSeparator>("broken"));
    }

    [Fact]
    public void InvalidRegistration_CanRetryAndDuplicateKeysAreRejected()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddSaSpeakers(_ => { }));
        Assert.Throws<ArgumentException>(() => services.AddSaEcho(sectionPath: " "));
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaEcho("call", sectionPath: ""));
        Assert.Empty(services);
        services.AddSaEcho().AddSaSpeakers(Models).AddKeyedSaSpeakers("default", Models).AddKeyedSaSpeakers("a", Models);
        Assert.Throws<InvalidOperationException>(() => services.AddSaEcho());
        Assert.Throws<InvalidOperationException>(() => services.AddKeyedSaSpeakers("a", Models));
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaEcho(" "));
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaSpeakers("", Models));
    }

    [Fact]
    public void Singleton_ResolvesCorrectRolesAndDisposesAllModelsOnce()
    {
        var models = new List<Model>();
        Model Create(string role, OnnxSpeakerOptions settings)
        {
            Assert.Equal("weights", settings.ModelsDirectory);
            var model = new Model(role);
            models.Add(model);
            return model;
        }

        using (var provider = new ServiceCollection()
            .AddSingleton<ISpeakerModel>(_ => throw new InvalidOperationException())
            .AddSaSpeakers(b => b.Configure(o => o.ModelsDirectory = "weights")
                .UseSegmentation((_, o) => Create("segment", o))
                .UseEmbedding((_, o) => Create("embed", o))
                .UseSeparation((_, o) => Create("split", o))).BuildServiceProvider())
        {
            var separator = Assert.IsType<TwoSpeakerSeparator>(provider.GetRequiredService<ISpeakerSeparator>());
            Assert.Same(separator, provider.GetRequiredService<ISpeakerSeparator>());
            double[] samples = new double[48000];
            for (int i = 0; i < samples.Length; i += 4)
            {
                if (i < 32000) samples[i] = 0.4;
                if (i >= 16000) samples[i + 2] = -0.3;
            }
            var (a, b) = separator.Separate(samples, TestToken);
            if (a[8000] == 0) (a, b) = (b, a);
            Assert.Equal(0.4, a[24000], 5);
            Assert.Equal(-0.3, b[24002], 5);
            Assert.Equal(3, models.Count);
            Assert.All(models, m => Assert.Equal(0, m.Disposals));
        }
        Assert.All(models, m => Assert.Equal(1, m.Disposals));
    }

    [Fact]
    public async Task BusySeparator_PropagatesCancellationAndReleasesPermitAfterFailure()
    {
        using var provider = new ServiceCollection().AddSaSpeakers(Models).BuildServiceProvider();
        var separator = Assert.IsType<TwoSpeakerSeparator>(provider.GetRequiredService<ISpeakerSeparator>());
        using var input = new MemoryStream();
        using var a = new MemoryStream();
        using var b = new MemoryStream();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var firstStop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var blocked = new BlockingInput();
        var first = separator.SeparateAsync(blocked, a, b, firstStop.Token);
        await blocked.Started.Task.WaitAsync(TestToken);
        var second = separator.SeparateAsync(input, a, b, stop.Token);
        Assert.False(second.IsCompleted);
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(stop.Token, error.CancellationToken);
        firstStop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Throws<InvalidDataException>(() => separator.Separate(new double[1], TestToken));
    }

    private sealed class BlockingInput : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Started.SetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
