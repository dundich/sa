# Split, join and stream audio

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Conversion-ru.md)

## Channels

```csharp
using Sa.Media.FFmpeg;

var client = FFmpegClient.Create();
var files = await client.Channels.SplitAsync("stereo.wav", "voice.wav",
    new SplitOptions { SampleRate = 16000, ChannelSuffix = "_ch" });
if (files.Count == 2)
{
    string stereo = await client.Channels.JoinAsync(files[0], files[1], "joined.wav",
        new ChannelOptions { Overwrite = false });
    Console.WriteLine(stereo);
}
```

Mono input returns one path. Stereo returns two absolute paths in channel order.
More than two channels raises `NotSupportedException`. A null sample rate keeps the input rate.
The suffix accepts ASCII letters, digits, dot, underscore and hyphen.

## Stream conversion

```csharp
using var input = File.OpenRead("input.mp3");
using var output = new MemoryStream();
await client.Encoder.ConvertStreamAsync(input, "mp3",
    (audio, ct) => audio.CopyToAsync(output, ct),
    new AudioConversionOptions(AudioOutputFormat.RawF32Le)
    {
        SampleRate = 48000,
        Channels = 2,
        Timeout = TimeSpan.FromSeconds(30)
    });
output.Position = 0;
```

Pass the input demuxer name without a dot. To read metadata from a fresh stream use
`await client.Probe.GetStreamMetadataAsync(input, "mp3")`. A stream may be consumed only
partially. Rewind a seekable input before reusing it.

### Stream ownership and cancellation

The caller owns the input stream. Wait for the operation to finish before reusing or closing it.
The output stream is available only inside `onOutput`. Drain it to EOF and pass its `ct` to
every asynchronous operation.

A source read failure aborts the operation even if FFmpeg has already received part of the file.
When FFprobe exits early, the library stops feeding input and checks the exit code. Callback
failures propagate to the caller. On cancellation, timeout or failure the library requests
termination of the process tree and waits for stream operations to finish. A custom stream or
callback that ignores cancellation can delay completion beyond the timeout. Bytes already
delivered to the callback cannot be rolled back.

## File publication

The built-in file converters, `SplitAsync` and `JoinAsync` reserve a unique temporary file
in the destination directory for each output. An explicit directory must already exist and
allow file creation and renaming. On Unix the library requests owner-only access (0600).
Replacement changes the file at the path and may change its permissions.

Before publishing, the library checks for a successful exit and a nonempty file. The requested
format determines the additional checks, regardless of the filename extension.

| Format | Checks |
|---|---|
| WAV | RIFF/WAVE header, declared sizes, format chunk and nonempty audio data |
| MP3 | MPEG Layer III frame sync after an optional ID3v2 tag |
| Ogg | First page header, segment table and enough bytes for its payload |
| Raw PCM | Whole samples of 2 bytes for s16le or 4 bytes for f32le |

These checks do not decode the entire recording or verify its duration. A stream callback
can receive bytes before the process exits. If you need atomic publication, use the file API.

With `overwrite: false` or `ChannelOptions.Overwrite = false`, the library checks all destinations before encoding and refuses to
replace a file that appears during conversion. Cancellation is checked immediately before
publication. Once that step starts, the library finishes publication or rollback.

Each rename is atomic on filesystems supporting atomic same-directory moves. Stereo split
validates both channels first. Readers may see a mixed pair between moves. If the second move
fails, the library tries to restore the previous first channel or delete the newly created one.
If restoration fails, the resulting `IOException` describes the backup location, if any.
Temporary file cleanup is best effort. Coordinate external writers separately. A crash can
leave temporary files or a mixed pair.
