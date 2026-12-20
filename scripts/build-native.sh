#!/usr/bin/env bash
set -euo pipefail

# Build Linux native speech workers (pflow-whisper with read-only ggml-wait.patch + pflow-parakeet)
# and stage checksum-verified speech models for bundled installers.

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CORE="$ROOT/core/pflow"
DOTNET="${DOTNET:-$HOME/.cache/pflow-windows-tools/dotnet/dotnet}"
if [[ ! -x "$DOTNET" ]]; then
  DOTNET="$(command -v dotnet)"
fi

ARCH="${1:-$(uname -m)}"
case "$ARCH" in
  x86_64|x64)   ARCH="x64";   RID="linux-x64" ;;
  aarch64|arm64) ARCH="arm64"; RID="linux-arm64" ;;
  *) echo "Unsupported architecture: $ARCH" >&2; exit 1 ;;
esac

CACHE="${PFLOW_BUILD_CACHE:-$HOME/.cache/pflow-linux-build}"
OUT="${PFLOW_NATIVE_OUT:-$ROOT/artifacts/$RID}"
MODELS_CACHE="$CACHE/models"
WHISPER_CACHE="$CACHE/whisper"
mkdir -p "$MODELS_CACHE" "$WHISPER_CACHE" "$OUT/models" "$OUT/parakeet-engine"

sha256_of() { sha256sum "$1" | awk '{print $1}'; }
size_of()   { stat -c %s "$1"; }

verify_file() {
  local path="$1" expected_size="$2" expected_sha="$3" label="$4"
  if [[ ! -f "$path" ]]; then return 1; fi
  if [[ "$(size_of "$path")" != "$expected_size" ]]; then return 1; fi
  if [[ "$(sha256_of "$path")" != "$expected_sha" ]]; then return 1; fi
  return 0
}

download_verified() {
  local url="$1" dest="$2" expected_size="$3" expected_sha="$4" label="$5"
  if verify_file "$dest" "$expected_size" "$expected_sha" "$label"; then
    return 0
  fi
  echo "Downloading $label..."
  local tmp="$dest.part"
  curl -fL --retry 3 --retry-delay 2 "$url" -o "$tmp"
  if ! verify_file "$tmp" "$expected_size" "$expected_sha" "$label"; then
    rm -f "$tmp"
    echo "Checksum or size mismatch for $label" >&2
    exit 1
  fi
  mv -f "$tmp" "$dest"
}

# 1. Verify whisper.cpp v1.9.5 source tarball and frozen ggml-wait.patch (read-only).
WHISPER_TAR="$WHISPER_CACHE/whisper.cpp-1.9.5.tar.gz"
WHISPER_SHA="ff1a9053feb509ff9d7729703355541ae9690073a6b1c40eb692c962e0dc1720"
if [[ ! -f "$WHISPER_TAR" ]] || [[ "$(sha256_of "$WHISPER_TAR")" != "$WHISPER_SHA" ]]; then
  echo "Downloading whisper.cpp v1.9.5..."
  curl -fL --retry 3 'https://github.com/ggml-org/whisper.cpp/archive/refs/tags/v1.9.5.tar.gz' -o "$WHISPER_TAR.part"
  if [[ "$(sha256_of "$WHISPER_TAR.part")" != "$WHISPER_SHA" ]]; then
    rm -f "$WHISPER_TAR.part"
    echo "whisper.cpp v1.9.5 checksum mismatch" >&2
    exit 1
  fi
  mv -f "$WHISPER_TAR.part" "$WHISPER_TAR"
fi

PATCH="$CORE/windows/native/patches/ggml-wait.patch"
PATCH_SHA="fb405ff1137a447d7be6ebf7fd3682303e0848607c0853dc95b3dd31bfb610b7"
if [[ "$(sha256_of "$PATCH")" != "$PATCH_SHA" ]]; then
  echo "ggml-wait.patch checksum mismatch" >&2
  exit 1
fi

WHISPER_SRC="$WHISPER_CACHE/whisper.cpp-1.9.5"
rm -rf "$WHISPER_SRC"
tar -xf "$WHISPER_TAR" -C "$WHISPER_CACHE"
git -C "$WHISPER_SRC" apply --check "$PATCH"
git -C "$WHISPER_SRC" apply "$PATCH"

# 2. Build pflow-whisper (baseline + AVX2 variant on x64).
build_whisper_variant() {
  local name="$1"; shift
  local build_dir="$WHISPER_CACHE/build-$RID-$name"
  rm -rf "$build_dir"
  cmake -G Ninja \
    -S "$CORE/windows/native" \
    -B "$build_dir" \
    -DCMAKE_BUILD_TYPE=Release \
    -DPFLOW_WHISPER_SOURCE="$WHISPER_SRC" \
    -DBUILD_SHARED_LIBS=OFF \
    -DGGML_NATIVE=OFF \
    -DGGML_OPENMP=OFF \
    -DGGML_BACKEND_DL=OFF \
    -DWHISPER_BUILD_TESTS=OFF \
    -DWHISPER_CURL=OFF \
    "$@"
  cmake --build "$build_dir" --target pflow-whisper --parallel
  cp -f "$build_dir/bin/pflow-whisper" "$OUT/$name"
  strip --strip-unneeded "$OUT/$name"
  if strings "$OUT/$name" | grep -Fq "$HOME"; then
    echo "Privacy failure: host home path found in $OUT/$name" >&2
    exit 1
  fi
}

if [[ "$ARCH" == "x64" ]]; then
  build_whisper_variant "pflow-whisper" \
    -DGGML_SSE42=OFF -DGGML_AVX=OFF -DGGML_AVX2=OFF -DGGML_BMI2=OFF -DGGML_FMA=OFF -DGGML_F16C=OFF
  build_whisper_variant "pflow-whisper-avx2" \
    -DGGML_SSE42=ON -DGGML_AVX=ON -DGGML_AVX2=ON -DGGML_BMI2=ON -DGGML_FMA=ON -DGGML_F16C=ON
else
  build_whisper_variant "pflow-whisper"
fi

# 3. Publish pflow-parakeet (linked to core/pflow/windows/PFlow.Parakeet/Program.cs) and verify pinned .so hashes.
DOTNET_CLI_TELEMETRY_OPTOUT=1 "$DOTNET" publish "$ROOT/src/PFlow.Parakeet.Linux/PFlow.Parakeet.Linux.csproj" \
  -c Release -r "$RID" --self-contained true \
  -p:RestoreLockedMode=true \
  -p:DebugType=None -p:DebugSymbols=false \
  -p:PathMap="$ROOT=/_/" \
  -o "$OUT/parakeet-engine"

if [[ "$ARCH" == "x64" ]]; then
  verify_file "$OUT/parakeet-engine/libonnxruntime.so" 27026609 "4b3607aebd1784b26b6f9b20e4bd974c7ab8287043e4d095cb7d2cb40b5e566e" "libonnxruntime.so"
  verify_file "$OUT/parakeet-engine/libsherpa-onnx-c-api.so" 5801096 "641cea8ebc697d550212f781852d400a58295b51f4f55ee7854e84a82020fb4e" "libsherpa-onnx-c-api.so"
else
  verify_file "$OUT/parakeet-engine/libonnxruntime.so" 34606912 "cfc800d4438f15e8d9017521326776ca7117d8783cb847ccccc2fc61ac4d540f" "libonnxruntime.so"
  verify_file "$OUT/parakeet-engine/libsherpa-onnx-c-api.so" 5236496 "3aa964fa128df4a6cf23a48d03802c7f216c3ecdb6c27fe92b5f6c183dd0c3cc" "libsherpa-onnx-c-api.so"
fi

bash "$ROOT/scripts/stage-text-engine.sh" "$ARCH" "$CACHE/llama-b11716" "$OUT/text-engine"

# 4. Base is the only bundled model.
if [[ "${PFLOW_SKIP_MODELS:-0}" != "1" ]]; then
  download_verified \
    "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base-q5_1.bin" \
    "$MODELS_CACHE/ggml-base-q5_1.bin" \
    59707625 "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898" \
    "Whisper live model (ggml-base-q5_1.bin)"

  if [ -L "$OUT/models/ggml-base-q5_1.bin" ]; then unlink "$OUT/models/ggml-base-q5_1.bin"; fi
  install -m644 "$MODELS_CACHE/ggml-base-q5_1.bin" "$OUT/models/ggml-base-q5_1.bin"
fi
echo "Built Linux native workers and verified models for $RID at $OUT"
