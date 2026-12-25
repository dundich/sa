using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

/// <summary>
/// Проверки того, какие именно флаги уходят в FFmpeg.
/// <para>
/// Формулировка «просто не упало» здесь недостаточна: почти любой набор флагов даёт успешную
/// конвертацию. Ошибки этого класса молча меняют результат — FFmpeg перезапишет файл поверх
/// существующего, заблокируется на stdin, возьмёт не ту аудиодорожку. Поэтому состав команды
/// проверяется явно, на подменённом исполнителе, без запуска процесса.
/// </para>
/// </summary>
public sealed class CommandLineTests : IDisposable
{
    static readonly string Input = Path.GetFullPath("./data/input.wav");

    // RecordingProcessExecutor создаёт выходные файлы успешных файловых команд, поэтому
    // выходы живут в уникальном каталоге теста. Раньше они писались в ./data с фикстурами
    // и чистились в конструкторе — при двух параллельных классах это общий каталог.
    readonly TempDirectory _output = new();

    public void Dispose() => _output.Dispose();

    string Output => _output.Combine("out.wav");

    static (FFmpegExecutor Executor, RecordingProcessExecutor Process) CreateMpegExecutor()
    {
        var process = new RecordingProcessExecutor { StandardOutput = "12" };
        var raw = new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(30));
        return (new FFmpegExecutor(raw), process);
    }

    static FFprobeExecutor CreateProbeExecutor(RecordingProcessExecutor process)
    {
        var raw = new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(30));
        return new FFprobeExecutor(raw);
    }

    static string[] Args(RecordingProcessExecutor process) => FFmpegArgsTests.SplitArguments(process.LastCommand).ToArray();

    private static void AssertStaged(string destination, RecordingProcessExecutor process)
    {
        string temporary = Args(process).Last();
        Assert.Equal(Path.GetDirectoryName(destination), Path.GetDirectoryName(temporary));
        Assert.NotEqual(destination, temporary);
        Assert.False(File.Exists(temporary));
        Assert.True(File.Exists(destination));
    }

    [Fact]
    public async Task ConvertToMp3_AlwaysPassesNostdin()
    {
        // -nostdin: без него FFmpeg при перенаправленном stdin задаёт «Overwrite? [y/N]»
        // и ждёт ответа, которого не будет. Проявилось бы зависанием до таймаута.
        var (mpeg, process) = CreateMpegExecutor();

        await mpeg.ConvertFileAsync(Input, Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("-nostdin", Args(process));
    }

    [Fact]
    public async Task ConvertToMp3_WhenOverwriteAllowed_PassesDashY()
    {
        var (mpeg, process) = CreateMpegExecutor();

        await mpeg.ConvertFileAsync(Input, Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestContext.Current.CancellationToken);

        var args = Args(process);
        Assert.Contains("-y", args);
        Assert.DoesNotContain("-n", args);
    }

    [Fact]
    public async Task ConvertToMp3_WhenOverwriteForbidden_WritesOnlyToReservedFile()
    {
        var (mpeg, process) = CreateMpegExecutor();

        await mpeg.ConvertFileAsync(Input, Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), overwrite: false, cancellationToken: TestContext.Current.CancellationToken);

        var args = Args(process);
        Assert.Contains("-y", args);
        Assert.DoesNotContain(Output, args);
        Assert.True(File.Exists(Output));
    }

    [Fact]
    public async Task ConvertToPcmS16Le_TakesTheFirstAudioStreamExplicitly()
    {
        // Без -map ffmpeg сам выбирает «лучший» поток, и в многоязычной дорожке это может
        // оказаться не та дорожка — в зависимости от кодека исходника.
        var (mpeg, process) = CreateMpegExecutor();

        await mpeg.ConvertFileAsync(Input, Output, cancellationToken: TestContext.Current.CancellationToken);

        var args = Args(process);
        Assert.Contains("-map", args);
        Assert.Contains("0:a:0", args);
    }

    [Fact]
    public async Task ConvertToPcmS16Le_QuotesPathsContainingSpaces()
    {
        var spaced = _output.Combine(Path.Combine("with spaces", "out put.wav"));
        Directory.CreateDirectory(_output.Combine("with spaces"));
        var (mpeg, process) = CreateMpegExecutor();

        await mpeg.ConvertFileAsync(Input, spaced, cancellationToken: TestContext.Current.CancellationToken);

        AssertStaged(spaced, process);
    }

    [Fact]
    public async Task ConvertToPcmS16Le_ResolvesBareFileNameAgainstWritableDirectory()
    {
        // Регрессия: WritableDirectory существовал в опциях, но не читался нигде.
        var writable = _output.Path;
        var process = new RecordingProcessExecutor();
        var raw = new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(30));
        var mpeg = new FFmpegExecutor(raw, writable);

        await mpeg.ConvertFileAsync(Input, "bare.wav", cancellationToken: TestContext.Current.CancellationToken);

        AssertStaged(Path.Combine(writable, "bare.wav"), process);
    }

    [Fact]
    public async Task ConvertToPcmS16Le_KeepsExplicitDirectoryEvenWhenWritableDirectoryIsSet()
    {
        var process = new RecordingProcessExecutor();
        var raw = new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(30));
        var mpeg = new FFmpegExecutor(raw, _output.Path);

        await mpeg.ConvertFileAsync(Input, Output, cancellationToken: TestContext.Current.CancellationToken);

        AssertStaged(Output, process);
    }

    [Theory]
    [InlineData("wav")]
    [InlineData("mp3")]
    [InlineData("ogg")]
    [InlineData("s16le")]
    [InlineData("f32le")]
    public async Task ConvertToPcmS16LeFromStream_RejectsFormatNamesThatAreNotPlainIdentifiers(string format)
    {
        var (mpeg, process) = CreateMpegExecutor();
        using var input = new MemoryStream([1, 2, 3]);

        await mpeg.ConvertStreamAsync(input, format, Stream.Null, options: new AudioConversionOptions(AudioOutputFormat.RawS16Le), cancellationToken: TestContext.Current.CancellationToken);

        var args = Args(process);
        Assert.Contains("-f", args);
        Assert.Contains(format, args);
    }

    [Fact]
    public async Task ConvertToPcmS16LeFromStream_RejectsFormatNameWithInjectedArguments()
    {
        var (mpeg, _) = CreateMpegExecutor();
        using var input = new MemoryStream([1, 2, 3]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => mpeg.ConvertStreamAsync(input, "wav -i /etc/passwd", Stream.Null, options: new AudioConversionOptions(AudioOutputFormat.RawS16Le), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConvertToPcmS16LeFromStream_WritesToStdout()
    {
        var (mpeg, process) = CreateMpegExecutor();
        using var input = new MemoryStream([1, 2, 3]);

        await mpeg.ConvertStreamAsync(input, "wav", Stream.Null, options: new AudioConversionOptions(AudioOutputFormat.RawS16Le), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("pipe:1", Args(process).Last());
    }

    [Fact]
    public async Task FailsLoudly_WhenFFmpegExitsNonZero()
    {
        // Регрессия: конвертации шли с throwOnError: false, поэтому отсутствие файла на входе
        // возвращалось как пустая строка и вызывающий получал «успех».
        var (mpeg, process) = CreateMpegExecutor();
        process.ExitCode = 1;
        process.StandardError = "No such file or directory";

        var ex = await Assert.ThrowsAsync<ProcessExecutionResultException>(
            () => mpeg.ConvertFileAsync(Input, Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, ex.Result.ExitCode);
        Assert.Contains("No such file or directory", ex.Message);
        Assert.NotNull(ex.CommandLine);
    }

    [Fact]
    public async Task ConvertToMp3_ThrowsBeforeStartingFFmpeg_WhenInputIsMissing()
    {
        var (mpeg, process) = CreateMpegExecutor();

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => mpeg.ConvertFileAsync("./data/definitely-missing.wav", Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(process.Commands);
    }

    [Fact]
    public async Task ConvertToMp3_Throws_WhenInputAndOutputAreTheSameFile()
    {
        var (mpeg, process) = CreateMpegExecutor();

        await Assert.ThrowsAsync<ArgumentException>(
            () => mpeg.ConvertFileAsync(Input, Input, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(process.Commands);
    }

    [Fact]
    public async Task GetChannelsAndSampleRate_SelectsTheFirstAudioStream()
    {
        // Регрессия: без -select_streams ffprobe печатает блок на каждый поток, и «последний
        // выигрывает» молча отдавал параметры чужой дорожки (например, видео, где 0 каналов).
        var process = new RecordingProcessExecutor { StandardOutput = RecordingProcessExecutor.AudioJson(2, 48000) };
        var probe = CreateProbeExecutor(process);

        var (channels, sampleRate) = await probe.GetAudioInfoAsync(
            Input, cancellationToken: TestContext.Current.CancellationToken);

        var args = Args(process);
        Assert.Contains("-select_streams", args);
        Assert.Contains("a:0", args);
        Assert.Equal(2, channels);
        Assert.Equal(48000, sampleRate);
    }

    [Fact]
    public async Task GetMetaInfo_Throws_WhenFFprobeFails()
    {
        // Регрессия: стоял throwOnError: false, и на битом файле возвращался
        // пустой объект — вызывающий принимал это за «метаданных нет».
        var process = new RecordingProcessExecutor { ExitCode = 1, StandardError = "moov atom not found" };
        var probe = CreateProbeExecutor(process);

        var ex = await Assert.ThrowsAsync<ProcessExecutionResultException>(
            () => probe.GetAudioInfoAsync(Input, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("moov atom not found", ex.Message);
    }

    [Fact]
    public async Task GetMetaInfo_Throws_WhenFFprobeReturnedGarbageInsteadOfJson()
    {
        var process = new RecordingProcessExecutor { StandardOutput = "not json at all" };
        var probe = CreateProbeExecutor(process);

        await Assert.ThrowsAsync<OutputValidationException>(
            () => probe.GetAudioInfoAsync(Input, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetMetaInfo_ThrowsBeforeStartingFFprobe_WhenFileIsMissing()
    {
        var process = new RecordingProcessExecutor();
        var probe = CreateProbeExecutor(process);

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => probe.GetAudioInfoAsync("./data/definitely-missing.wav", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(process.Commands);
    }
}
