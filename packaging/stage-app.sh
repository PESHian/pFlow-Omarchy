#!/bin/sh
set -eu
# Never recursively copy a model cache into a release, even on a reused build machine.
stage=$1
dest=$2
for worker in text-engine/llama-completion pflow-whisper parakeet-engine/pflow-parakeet; do
    [ -x "$stage/$worker" ] || { echo "Missing worker: $worker" >&2; exit 1; }
done
mkdir -p "$dest"
mkdir "$dest/models"
for file in "$stage"/*; do
    [ "${file##*/}" = models ] || cp -a --no-preserve=ownership "$file" "$dest/"
done
base=$dest/models/ggml-base-q5_1.bin
[ "$(stat -Lc %s "$stage/models/ggml-base-q5_1.bin")" = 59707625 ]
install -m644 "$stage/models/ggml-base-q5_1.bin" "$base"
echo "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898  $base" | sha256sum -c -
# Debian builds can inherit a developer's group-writable umask.
find "$dest" \( -type f -o -type d \) -exec chmod go-w {} +
