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
        new ChannelOptions { Overwrite = false, LengthPolicy = ChannelLengthPolicy.RequireEqual });
    Console.WriteLine(stereo);
}
```

Mono input returns one path. Stereo returns two absolute paths in channel order.
More than two channels raises `NotSupportedException`. A null sample rate keeps the input rate.
The suffix accepts ASCII letters, digits, dot, underscore and hyphen.

### Joining recordings of different lengths

Pass two mono files to `JoinAsync`. The first input becomes the left channel.
`ChannelOptions.LengthPolicy` applies only to join. Both inputs must contain audio.

| ChannelLengthPolicy | Output |
|---|---|
| `PadWithSilence` (default) | Keep the longer recording and fill the missing tail with zeros |
| `RequireEqual` | Fail with `OutputValidationException` before publication if output frame counts differ |
| `TrimToShortest` | End when the shorter input ends, as in previous versions |

The comparison uses decoded PCM frames at the output rate. For example, 8,000 samples at
8 kHz and 16,000 samples at 16 kHz both represent one second. Rounding during resampling
can make slightly different lengths equal. The join runs one FFmpeg process without FFprobe.
Padding uses a temporary overlap file limited to one audio frame to reject empty inputs.
`RequireEqual` writes the entire overlap as a second temporary WAV. Budget disk space
for up to two output files alongside the previous destination.

### Recovering damaged input

```csharp
var recovery = new AudioConversionOptions
{
    DecodingErrorPolicy = DecodingErrorPolicy.BestEffort
};
var recovered = await client.Encoder.ConvertFileAsync(
    "damaged.wav", "recovered.wav", recovery, overwrite: false);
Console.WriteLine(recovered.StandardError);
```

The same policy is available on `SplitOptions` and `ChannelOptions`. Strict mode enables
`-xerror` and rejects nonblank stderr at `-loglevel error` even on exit zero. Recovery allows
FFmpeg to skip damaged data. A nonzero exit or empty output always fails. For streams, discard
bytes already received if the call fails. Raw commands keep their own error policy.

## Stream conversion

```csharp
using var input = File.OpenRead("input.mp3");
using var output = new MemoryStream();
var result = await client.Encoder.ConvertStreamAsync(input, "mp3", output,
    new AudioConversionOptions(AudioOutputFormat.RawF32Le)
    {
        SampleRate = 48000,
        Channels = 2,
        Timeout = TimeSpan.FromSeconds(30)
    });
output.Position = 0;
```

```csharp
var encoder = client.Encoder;
await encoder.ConvertFileToStreamAsync("input.wav", destination, cancellationToken: ct);
await encoder.ConvertStreamToFileAsync(source, "wav", "output.wav", overwrite: false, cancellationToken: ct);
await encoder.ConvertFileToStreamAsync("input.wav",
    (audio, token) => audio.CopyToAsync(anotherDestination, token), cancellationToken: ct);
```

Pass the input demuxer name without a dot. To read metadata from a fresh stream use
`await client.Probe.GetAudioInfoAsync(input, "mp3")`. A stream may be consumed only
partially. Rewind a seekable input before reusing it.

### Stream ownership and cancellation

The caller owns both streams. Reads and writes start at the current position. The library
does not seek, truncate, flush or close caller streams. Use distinct streams and await completion
before reusing them. The stdout stream supplied to `onOutput` is valid only inside the callback.
Read to EOF with its token. On early return the library drains and discards remaining bytes.
Unread bytes or empty stdout raise `OutputValidationException` after a successful exit.

FFmpeg writes unknown RIFF and data sizes to WAV on stdout even with a `MemoryStream`
destination. Strict decoding may reject the final packet on a subsequent read. Use a file
destination for finalized WAV headers. Ogg Opus works for piping audio between processes.
A nested conversion requires another available FFmpeg slot.

A source read failure aborts the operation even if FFmpeg has already received part of the file.
When FFprobe exits early, the library stops feeding input and checks the exit code. Callback
failures propagate to the caller. On cancellation, timeout or failure the library requests
termination of the process tree and waits for stream operations to finish. A custom stream or
callback that ignores cancellation can delay completion beyond the timeout. Bytes already
delivered to the callback cannot be rolled back.

If shutdown after interruption is still waiting for tasks after two seconds, the library
logs warning 2102 once with the PID and pending task count. Without an injected logger
it uses `Trace.TraceWarning`. The library keeps waiting and retains the slot until cleanup
finishes. A callback ignoring cancellation can hold that slot indefinitely.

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
| MP3 | Layer III frame sync after optional ID3v2, reject Info/Xing with zero audio frames |
| Ogg | Complete pages through a nonempty page with positive granule position |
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

Within one process, built-in file operations coordinate publication by absolute output
path across clients. Disjoint paths can publish concurrently. A stereo split locks both
names in sorted order until publication or rollback completes. Waiting is cancelable.
Windows comparisons ignore case. Symbolic links and other aliases are not resolved.
