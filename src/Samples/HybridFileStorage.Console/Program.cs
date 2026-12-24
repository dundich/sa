using HybridFileStorage.Console;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using System.Diagnostics;
using System.Text;


Console.WriteLine("Hello, HybridFileStorage!");

// default configure...
IHostBuilder builder = Host.CreateDefaultBuilder();

builder.ConfigureServices(services =>
{
    services.AddSaHybridFileStorage(builder =>
    {
        builder.ConfigureStorage((_, c)
            => c.AddStorage(new InMemoryFileStorage())).AddLogging();
    });

    services.AddLogging(builder => builder.AddConsole());

    services.TryAddSingleton<Proccessor>();
});

builder.UseConsoleLifetime();

var host = builder.Build();

await host.Services.GetRequiredService<Proccessor>().Run();


namespace HybridFileStorage.Console
{
    public class Proccessor(IHybridFileStorage storage, ILogger<Proccessor> logger)
    {
        public async Task Run(CancellationToken cancellationToken = default)
        {
            SampleLog.Starting(logger);

            var expected = "Hello, HybridFileStorage!";
            using var stream = expected.ToStream();

            var result = await storage.UploadAsync(
                "share",
                new UploadFileInput { FileName = "file.txt" },
                stream,
                cancellationToken);

            string? actual = default;

            await storage.DownloadAsync(
                result.Id,
                async (fs, t) => actual = await fs.ToStrAsync(t),
                cancellationToken);


            System.Console.WriteLine("completed:{0}", actual ?? string.Empty);

            Debug.Assert(expected == actual);

            var docs = storage.GetBasket("share");
            var progress = new ConsoleProgress();
            await docs.CopyAsync("file.txt", "drafts/file.txt", progress, cancellationToken);
            await docs.CopyAsync("file.txt", "drafts/sub/second.txt", cancellationToken);

            var moved = await docs.MoveFolderAsync("drafts", "archive",
                new BatchOptions { Progress = progress }, cancellationToken);
            moved.ThrowIfHasErrors();
        }

        // Report synchronously so the console prints updates in order before the process exits.
        private sealed class ConsoleProgress : IProgress<int>, IProgress<BatchOperationProgress>
        {
            public void Report(int value) => System.Console.WriteLine($"Copy {value}%");

            public void Report(BatchOperationProgress value) =>
                System.Console.WriteLine($"Move {value.PercentComplete:F1}% ({value.Completed}/{value.Total}), failed {value.Failed}");
        }
    }

    public static class StreamExtensions
    {
        public static Stream ToStream(this string input, Encoding? encoding = null)
        {
            encoding ??= Encoding.UTF8;
            byte[] byteArray = encoding.GetBytes(input);
            return new MemoryStream(byteArray);
        }

        public static string ToStr(this Stream stream)
        {
            stream.Position = 0;
            using StreamReader reader = new(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        public async static Task<string> ToStrAsync(
            this Stream stream, CancellationToken cancellationToken)
        {
            stream.Position = 0;
            using StreamReader reader = new(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync(cancellationToken);
        }
    }
}

internal static partial class SampleLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "starting")]
    public static partial void Starting(ILogger logger);
}
