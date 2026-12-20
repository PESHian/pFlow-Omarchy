#!/usr/bin/env bash
# The model itself is downloaded only when the user asks for it.
set -euo pipefail
arch=$1
cache=$2
dest=$3
case "$arch" in
  x64) sha=8c08b19bee40d118b803d58fd8f6633ba311ce3c7f1f0138262e636f02aa11f0 ;;
  arm64) sha=8cbdc3e5df1e7f37de5c1be4ef93dd4fadea9e0b958f92af6f9c4c84c9882519 ;;
  *) exit 1 ;;
esac
name="llama-b11716-bin-ubuntu-$arch.tar.gz"
mkdir -p "$cache" "$dest"
archive="$cache/$name"
if ! echo "$sha  $archive" | sha256sum --status -c -; then
    curl -fL --retry 3 "https://github.com/ggml-org/llama.cpp/releases/download/b11716/$name" -o "$archive.part"
    echo "$sha  $archive.part" | sha256sum -c -
    mv "$archive.part" "$archive"
fi
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
tar -xzf "$archive" --strip-components=1 -C "$stage"
cp -a "$stage"/{LICENSE,llama-completion,libllama-completion-impl.so,libllama-common.so*,libllama.so*,libggml-base.so*,libggml.so*,libggml-cpu*.so} "$dest/"
