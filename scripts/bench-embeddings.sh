#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
NATIVE_DIR="${REPO_ROOT}/src/IdempotencyEngine.Data/Runtimes/linux-x64/native"

dotnet build "${REPO_ROOT}/tools/EmbedBench/EmbedBench.csproj" -c Release --nologo -v q

echo "=== CPU Benchmark (1,000 canonical strings, warm-up excluded) ==="
dotnet run --no-build -c Release --project "${REPO_ROOT}/tools/EmbedBench" -- CPU 1000

echo "=== OpenVINO NPU Benchmark (1,000 canonical strings, warm-up excluded) ==="
if [ -d "${NATIVE_DIR}" ]; then
    LD_LIBRARY_PATH="${NATIVE_DIR}${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}" \
        dotnet run --no-build -c Release --project "${REPO_ROOT}/tools/EmbedBench" -- NPU 1000
else
    echo "Native OpenVINO directory missing at ${NATIVE_DIR}; skipping NPU run."
fi
