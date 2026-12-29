#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# setup-onnx-runtimes.sh
# Downloads and configures:
#   1. Official OpenVINO & ONNX Runtime native libraries (Linux x86_64) into
#      src/IdempotencyEngine.Data/Runtimes/linux-x64/native/
#   2. The ONNX embedding model (all-MiniLM-L6-v2.onnx) into
#      src/IdempotencyEngine.Data/Models/
# ==============================================================================

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
RUNTIMES_DIR="${REPO_ROOT}/src/IdempotencyEngine.Data/Runtimes/linux-x64/native"
MODELS_DIR="${REPO_ROOT}/src/IdempotencyEngine.Data/Models"
TMP_DIR="$(mktemp -d)"

# --cpu-only skips the Intel NPU compiler (used by the container image).
CPU_ONLY=0
if [ "${1:-}" = "--cpu-only" ]; then CPU_ONLY=1; fi

mkdir -p "${RUNTIMES_DIR}" "${MODELS_DIR}" "${TMP_DIR}"
trap 'rm -rf "${TMP_DIR}"' EXIT

echo "=========================================================================="
echo " Setting up ONNX Runtime, OpenVINO NPU Compiler, and Embedding Model"
echo "=========================================================================="

# ------------------------------------------------------------------------------
# 1. Download official ONNX Runtime OpenVINO Linux C++ libraries
# ------------------------------------------------------------------------------
ORT_OV_VERSION="1.24.1"
ORT_OV_URL="https://files.pythonhosted.org/packages/50/cf/17ba72de2df0fcba349937d2788f154397bbc2d1a2d67772a97e26f6bc5f/onnxruntime_openvino-${ORT_OV_VERSION}-cp312-cp312-manylinux_2_28_x86_64.whl"
ORT_OV_SHA256="d617fac2f59a6ab5ea59a788c3e1592240a129642519aaeaa774761dfe35150e"

echo "--> [1/3] Downloading Intel ONNX Runtime + OpenVINO C++ libraries (v${ORT_OV_VERSION})..."
curl -fsSL "${ORT_OV_URL}" -o "${TMP_DIR}/ort-openvino.whl"
echo "${ORT_OV_SHA256}  ${TMP_DIR}/ort-openvino.whl" | sha256sum -c --quiet -

python3 -c "
import zipfile, os

whl_path = '${TMP_DIR}/ort-openvino.whl'
target_dir = '${RUNTIMES_DIR}'

with zipfile.ZipFile(whl_path, 'r') as z:
    for name in z.namelist():
        if name.startswith('onnxruntime/capi/') and (name.endswith('.so') or '.so.' in name):
            fn = os.path.basename(name)
            if not fn or fn.startswith('onnxruntime_pybind11'):
                continue
            with open(os.path.join(target_dir, fn), 'wb') as f:
                f.write(z.read(name))
"

cd "${RUNTIMES_DIR}"
ln -sf "libonnxruntime.so.${ORT_OV_VERSION}" libonnxruntime.so

if [ "${CPU_ONLY}" -eq 0 ]; then
# ------------------------------------------------------------------------------
# 2. Download official Intel NPU Driver & Graph Compiler (v1.38.0)
# ------------------------------------------------------------------------------
NPU_VERSION="1.38.0.20260910-34487311128"
NPU_URL="https://github.com/intel/linux-npu-driver/releases/download/v1.38.0/linux-npu-driver-v1.38.0.20260910-34487311128-ubuntu2404.tar.gz"
# SHA-256 published by GitHub for this release asset; the libraries extracted from it are loaded into the API process.
NPU_SHA256="1efcd4b60c22abee751d8f2705962cbcc2a569de45c7e0e670cf08afbfcdc1d2"

echo "--> [2/3] Downloading Intel NPU standalone graph compiler (v1.38.0)..."
curl -fsSL "${NPU_URL}" -o "${TMP_DIR}/intel-npu.tar.gz"
echo "${NPU_SHA256}  ${TMP_DIR}/intel-npu.tar.gz" | sha256sum -c --quiet -

cd "${TMP_DIR}"
tar -xf intel-npu.tar.gz
ar -x "intel-driver-compiler-npu_${NPU_VERSION}~ubuntu24.04_amd64.deb"
tar -xf data.tar.*

cp ./usr/lib/x86_64-linux-gnu/libopenvino_intel_npu_compiler*.so "${RUNTIMES_DIR}/"
cd "${RUNTIMES_DIR}"
ln -sf libopenvino_intel_npu_compiler_loader.so libnpu_driver_compiler.so
chmod +x *.so*
fi

# ------------------------------------------------------------------------------
# 3. Ensure ONNX Embedding Model (all-MiniLM-L6-v2.onnx) is present
# ------------------------------------------------------------------------------
# Pinned to one commit of the model repository, with checksums, so every build gets identical embeddings.
HF_COMMIT="1110a243fdf4706b3f48f1d95db1a4f5529b4d41"
HF_BASE="https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/resolve/${HF_COMMIT}"
MODEL_PATH="${MODELS_DIR}/all-MiniLM-L6-v2.onnx"
MODEL_URL="${HF_BASE}/onnx/model.onnx"
MODEL_SHA256="6fd5d72fe4589f189f8ebc006442dbb529bb7ce38f8082112682524616046452"
VOCAB_PATH="${MODELS_DIR}/vocab.txt"
VOCAB_URL="${HF_BASE}/vocab.txt"
VOCAB_SHA256="07eced375cec144d27c900241f3e339478dec958f92fddbc551f295c992038a3"

# fetch_verified <label> <url> <sha256> <destination>
fetch_verified() {
    local label="$1" url="$2" sha="$3" dest="$4"
    if [ -f "${dest}" ]; then
        if echo "${sha}  ${dest}" | sha256sum -c --quiet - 2>/dev/null; then
            echo "--> ${label} already present and verified: ${dest}"
            return
        fi
        echo "ERROR: ${dest} exists but does not match the pinned checksum. Delete it and rerun." >&2
        exit 1
    fi
    echo "--> Downloading ${label}..."
    curl -fsSL "${url}" -o "${TMP_DIR}/download"
    echo "${sha}  ${TMP_DIR}/download" | sha256sum -c --quiet -
    mv "${TMP_DIR}/download" "${dest}"
}

fetch_verified "all-MiniLM-L6-v2.onnx model (~87 MB)" "${MODEL_URL}" "${MODEL_SHA256}" "${MODEL_PATH}"
fetch_verified "WordPiece vocab" "${VOCAB_URL}" "${VOCAB_SHA256}" "${VOCAB_PATH}"

echo "=========================================================================="
echo " Installation Complete!"
echo " Native Libraries: ${RUNTIMES_DIR}"
echo " ONNX Model:       ${MODEL_PATH}"
echo ""
echo " To enable Linux Level Zero driver to locate the NPU compiler directly"
echo " without sudo or system symlinks, export LD_LIBRARY_PATH in your shell:"
echo ""
echo "   export LD_LIBRARY_PATH=\"${RUNTIMES_DIR}:\$LD_LIBRARY_PATH\""
echo "=========================================================================="
