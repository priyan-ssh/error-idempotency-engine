#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
NATIVE_DIR="${REPO_ROOT}/src/IdempotencyEngine.Data/Runtimes/linux-x64/native"

if [ ! -d "${NATIVE_DIR}" ]; then
    echo "Missing native OpenVINO runtime directory: ${NATIVE_DIR}" >&2
    echo "Run ./scripts/setup-onnx-runtimes.sh first." >&2
    exit 1
fi

export LD_LIBRARY_PATH="${NATIVE_DIR}${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}"
export OnnxHardwareOptions__ExecutionProvider="${OnnxHardwareOptions__ExecutionProvider:-OpenVINO}"
export OnnxHardwareOptions__DeviceType="${OnnxHardwareOptions__DeviceType:-NPU}"
export ConnectionStrings__DefaultConnection="${ConnectionStrings__DefaultConnection:-Host=127.0.0.1;Port=5432;Database=develop;Username=dev;Password=dev;}"

exec dotnet run --project "${REPO_ROOT}/src/IdempotencyEngine.Api" "$@"
