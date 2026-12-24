using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Data.S3;

namespace Sa.Data.S3Tests;

public sealed class TransportOptionsTests
{
    private static ServiceCollection Services(int total, int lifetime)
    {
        var services = new ServiceCollection();
        services.AddSaS3BucketClient("files", b => b.Options(o => o.Configure(x =>
        {
            x.Endpoint = "https://example.com";
            x.AccessKey = "user";
            x.SecretKey = "secret";
            x.Bucket = "files";
            x.TotalRequestTimeout = TimeSpan.FromMilliseconds(total);
            x.HandlerLifetime = TimeSpan.FromMilliseconds(lifetime);
        })));
        return services;
    }

    [Fact]
    public void InvalidClientDoesNotBlockOtherClients()
    {
        var services = Services(5000, -1);
        services.AddSaS3BucketClient("invalid");
        services.AddHttpClient("other");
        using var provider = services.BuildServiceProvider();
        using var other = provider.GetRequiredService<IHttpClientFactory>().CreateClient("other");
        Assert.Equal("files", provider.GetRequiredKeyedService<IS3BucketClient>("files").Bucket);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredKeyedService<IS3BucketClient>("invalid"));
    }

    [Theory]
    [InlineData(10, -1)]
    [InlineData(5000, 1000)]
    [InlineData(86400000, 2000)]
    public void ValidTransportSettingsCreateClient(int total, int lifetime)
    {
        using var provider = Services(total, lifetime).BuildServiceProvider();
        Assert.Equal("files", provider.GetRequiredKeyedService<IS3BucketClient>("files").Bucket);
    }

    [Theory]
    [InlineData(9, -1, "TotalRequestTimeout")]
    [InlineData(86400001, -1, "TotalRequestTimeout")]
    [InlineData(5000, 0, "HandlerLifetime")]
    [InlineData(5000, 999, "HandlerLifetime")]
    public void InvalidTransportSettingsFailOptionsValidation(int total, int lifetime, string field)
    {
        using var provider = Services(total, lifetime).BuildServiceProvider();
        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptionsMonitor<S3BucketClientSetupOptions>>().Get("files"));
        Assert.Contains(field, error.Message, StringComparison.Ordinal);
    }
}
