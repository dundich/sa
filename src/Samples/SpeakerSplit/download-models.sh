#!/usr/bin/env bash
# Keep the original entry point for existing scripts.
exec bash "$(dirname -- "${BASH_SOURCE[0]}")/../../Libraries/Media/Sa.Media/Speakers/Onnx/models/download-models.sh" "$@"
