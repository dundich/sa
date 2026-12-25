namespace Sa.Media.FFmpeg.Services;

/// <summary>
/// Единственный способ собрать командную строку FFmpeg в этой библиотеке.
/// <c>-nostdin</c> отключает интерактивный ввод. Флаг <c>-y</c> разрешает FFmpeg писать
/// в зарезервированный временный файл. Перезапись конечного пути контролирует FileCommand.
/// <para>
/// Тип — <c>ref struct</c>: командная строка собирается в пул из <c>ArrayPool</c> и не
/// аллоцирует промежуточных строк. Из этого следует ограничение, которое видно на вызовах в
/// FFmpegExecutor: <c>ToString()</c>/<c>BuildFile()</c> обязаны стоять в вызывающем коде,
/// потому что параметром <c>async</c>-метода ref struct быть не может (CS4012). Оба одноразовые.
/// </para>
/// </summary>
internal ref struct FFCmd : IDisposable
{
    ValueStringBuilder _b;
    string? _outputFileName;
    bool _isOverwrite;
    string? _format;
    bool _consumed;

    private FFCmd(DecodingErrorPolicy policy)
    {
        string flags = Constants.EncodingFlags(policy);
        _b = new ValueStringBuilder(Constants.StringBuilderInitialCapacity);
        _b.Append(flags);
    }

    /// <summary>Читает <paramref name="inputFileName"/>, пишет <paramref name="outputFileName"/>.</summary>
    public static FFCmd File(string inputFileName, string? outputFileName, string codec, bool isOverwrite, DecodingErrorPolicy policy)
    {
        string input = FFmpegExecutor.CheckFiles(inputFileName, outputFileName);

        var cmd = new FFCmd(policy) { _outputFileName = outputFileName, _isOverwrite = isOverwrite };
        if (outputFileName != null) cmd._b.Append(" -y");
        cmd.Input(input);
        cmd.MapFirstAudioStream();
        cmd.Codec(codec);
        return cmd;
    }

    /// <summary>Читает stdin как <paramref name="inputFormat"/>, пишет файл или stdout.</summary>
    public static FFCmd Pipe(string inputFormat, string codec, DecodingErrorPolicy policy,
        string? outputFileName = null, bool overwrite = true)
    {
        FFmpegArgs.ValidateFormatName(inputFormat, nameof(inputFormat));

        var cmd = new FFCmd(policy) { _outputFileName = outputFileName, _isOverwrite = overwrite };
        if (outputFileName != null) cmd._b.Append(" -y");
        cmd._b.Append(" -f ");
        cmd._b.Append(inputFormat);
        cmd._b.Append(" -i pipe:0 ");
        cmd.MapFirstAudioStream();
        cmd.Codec(codec);
        return cmd;
    }

    public FFCmd Audio(AudioConversionOptions options, string muxer)
    {
        SampleRate(options.SampleRate);
        Channels(options.Channels);
        if (options.Format == AudioOutputFormat.Mp3) Raw("-b:a 128k");
        return muxer == "wav" ? Wav() : Format(muxer);
    }

    private FFCmd SampleRate(int? sampleRate)
    {
        if (sampleRate is not { } rate) return this;
        _b.Append(" -ar ");
        _b.Append(rate);
        return this;
    }

    private FFCmd Channels(ushort? channels)
    {
        if (channels is not { } count) return this;
        _b.Append(" -ac ");
        _b.Append(count);
        return this;
    }

    /// <summary>Флаги, делающие WAV воспроизводимым побайтово (без LIST/INFO, с известным data-размером).</summary>
    private FFCmd Wav() => Format("wav").Raw(Constants.CleanWavOutputFlags);

    private FFCmd Format(string muxer)
    {
        _format = muxer;
        _b.Append(" -f ");
        _b.Append(muxer);
        return this;
    }

    /// <summary>Дописывает готовый кусок аргументов как есть.</summary>
    private FFCmd Raw(string args)
    {
        _b.Append(' ');
        _b.Append(args);
        return this;
    }

    public override string ToString()
    {
        EnsureNotConsumed();
        _b.Append(" pipe:1");
        return Finish();
    }

    public FileCommand BuildFile()
    {
        EnsureNotConsumed();
        try
        {
            if (_outputFileName is null || _format is null)
                throw new InvalidOperationException("File output requires a destination and muxer.");
            var output = new StagedOutput(_outputFileName, _isOverwrite, _format);
            _b.Append(' ');
            FFmpegArgs.AppendQuoted(ref _b, output.TemporaryPath);
            return new FileCommand(_b.ToString(), output);
        }
        finally
        {
            Dispose();
        }
    }

    private string Finish()
    {
        var command = _b.ToString();
        Dispose();
        return command;
    }

    /// <summary>Returns the pooled buffer when the command was built but never used.</summary>
    public void Dispose()
    {
        if (_consumed)
        {
            return;
        }

        _consumed = true;
        _b.Dispose();
    }

    void EnsureNotConsumed()
    {
        if (_consumed)
        {
            throw new InvalidOperationException(
                $"{nameof(FFCmd)} is single-use: the command has already been built. " +
                "Call ToString() or BuildFile() exactly once, at the point where the command is handed to the executor.");
        }
    }

    void Input(string inputFileName)
    {
        _b.Append(" -i ");
        FFmpegArgs.AppendQuoted(ref _b, inputFileName);
    }

    /// <summary>
    /// -map 0:a:0 — брать первый аудиопоток. Без него ffmpeg сам выбирает «лучший», а в
    /// многоязычных дорожках это может быть не та, что нужна, и результат зависит от кодека.
    /// </summary>
    void MapFirstAudioStream()
    {
        _b.Append(" -map 0:a:0 ");
    }

    void Codec(string codec)
    {
        _b.Append(" -c:a ");
        _b.Append(codec);
    }
}
