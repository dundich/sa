# SpeakerSplitOnnx models

[← Sa.Media.Onnx](../Readme.md) · [Русский](Readme-ru.md) · [Model authors, sources and licenses](THIRD-PARTY-NOTICES.md)

The three ONNX files take about **124.1 MiB**. Git tracks the guides, the download script
and a manifest with URLs and checksums. The sample runs locally on the CPU and reads
the weights from disk. It always needs the first two models and uses SepFormer only
when speakers overlap, including on 16 kHz recordings.

## Download with the script

Install `curl` and `sha256sum`, then run this command in Bash from the repository root.

```bash
bash src/Libraries/Media/Sa.Media.Onnx/models/download-models.sh
```

From this directory, run `bash ./download-models.sh`.
The [script](download-models.sh) saves files here, verifies SHA-256 checksums and skips
files that already match. Pass a different destination as the first argument if needed.
For offline use, copy all three verified files to the target machine.

## Download individual files

Save each file **under the name in the first column**. The links point to specific
export revisions. See the model cards for authorship and terms of use.

| File and direct download | Model card | Size | Purpose |
|---|---|---:|---|
| [segmentation.onnx](https://huggingface.co/onnx-community/pyannote-segmentation-3.0/resolve/733a93b6473d019a773298e08cefa686894b1854/onnx/model.onnx) | [Pyannote 3.0](https://huggingface.co/onnx-community/pyannote-segmentation-3.0) | 5.71 MiB | Detects speech, silence and overlap in 10-second windows at 16 kHz |
| [embedding.onnx](https://huggingface.co/ne0xlabs/redimnet2-onnx/resolve/c8a3e3ac8e363aaf5e398fbb0fabe0b4973c6509/redimnet2_b3_vox2_lm_e2e.onnx) | [ReDimNet2 B3](https://huggingface.co/ne0xlabs/redimnet2-onnx) | 17.21 MiB | Extracts a 192-dimensional voice embedding from mono speech at 16 kHz |
| [sepformer.onnx](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx/resolve/f8c3c60de6155dbe3828717ac89db246bd792d07/sepformer.onnx) | [SepFormer Libri2Mix](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx) | 101.15 MiB | Separates overlapping voices into two signals at 8 kHz |

Run `sha256sum *.onnx` in this directory and compare the results with the
[manifest](manifest.txt). In Windows PowerShell, use `Get-FileHash *.onnx -Algorithm SHA256`.
The script stops on a checksum mismatch. Inspect the existing file and move it aside
before downloading it again.

## Try the sample call

Run this command from the repository root with a new output directory.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- \
  src/Tests/SpeakerSplit.Tests/data/call.mp3 \
  src/artifacts/SpeakerSplitOnnx/demo --stats
```

## Run the live test

A regular `dotnet test` run skips the `kind=live` test. To check the entire call,
install FFmpeg and the script dependencies, then run this command from the repository root.

```bash
dotnet run --project src/Tests/SpeakerSplit.Tests -c Release -f net10.0 -- -explicit only -trait "kind=live"
```

The test runs the download script. It works offline when all three files match the
expected SHA-256 checksums. Set `SA_SPEAKER_MODELS` to change the destination directory
and `SA_SPEAKER_CACHE` to enable an optional cache. Setting these variables alone
does not enable the test.

[CLI options](../Core/Readme.md#arguments-and-options) ·
[CPU, memory, disk usage, algorithm and C# examples](../Core/Readme.md) ·
[SpeakerSplitOnnx sample](../../../../Samples/SpeakerSplitOnnx/Readme.md)
