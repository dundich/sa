#!/usr/bin/env bash
set -euo pipefail

# Run from the repository root. No audio is sent to the model host.
directory=${1:-src/artifacts/SpeakerSplit/models}
mkdir -p "$directory"
cd "$directory"

fetch_speaker_model() {
    local file=$1 sha=$2 url=$3
    if [[ -f $file ]] && echo "$sha  $file" | sha256sum --check --status; then
        return
    fi
    curl -fSL --retry 2 -o "$file.part" "https://huggingface.co/$url"
    echo "$sha  $file.part" | sha256sum --check
    mv "$file.part" "$file"
}

fetch_speaker_model segmentation.onnx \
    057ee564753071c0b09b5b611648b50ac188d50846bff5f01e9f7bbf1591ea25 \
    onnx-community/pyannote-segmentation-3.0/resolve/733a93b6473d019a773298e08cefa686894b1854/onnx/model.onnx
fetch_speaker_model embedding.onnx \
    47d630d55f48f8f0d61c0a1800636221e91762fbe818b18da2335451e2607d32 \
    ne0xlabs/redimnet2-onnx/resolve/c8a3e3ac8e363aaf5e398fbb0fabe0b4973c6509/redimnet2_b3_vox2_lm_e2e.onnx
fetch_speaker_model sepformer.onnx \
    57c178deed0aa6001a17d28f69178f0d8fdec730abb46b7cc6fbcc8e62f0df64 \
    codebucketsolutions/sepformer-libri2mix-onnx/resolve/f8c3c60de6155dbe3828717ac89db246bd792d07/sepformer.onnx
