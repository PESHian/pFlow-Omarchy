#!/bin/bash
# Run the shipped hooks against a tiny package under a private test root.
set -eu
umask 022
here=$(cd "$(dirname "$0")" && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
cd "$fixture"
mkdir -p usr/lib/pflow/models/parakeet-v3-int8 var/lib stage/models packaging/{arch,debian}
models=usr/lib/pflow/models
dest=var/lib/pflow/Listeners
mkdir stage/parakeet-engine stage/text-engine
touch stage/{text-engine/llama-completion,parakeet-engine/pflow-parakeet,pflow-whisper}
chmod +x stage/{text-engine/llama-completion,parakeet-engine/pflow-parakeet,pflow-whisper}
printf test >stage/models/ggml-base-q5_1.bin
printf junk >stage/models/ggml-small.bin
digest=$(sha256sum stage/models/ggml-base-q5_1.bin | cut -d' ' -f1)
# Keep every path local, and check ownership against the test runner's uid.
sed -E "s@/usr@./usr@g;s@/var@./var@g;s@(%u .+) = 0 @\\1 = $(id -u) @;s/ [0-9]{5,} [a-f0-9]{64}/ 4 $digest/g" \
    "$here/packaging/arch/pflow.install" >packaging/arch/pflow.install
sed -E "s/59707625/4/g;s/[a-f0-9]{64}/$digest/g" "$here/packaging/stage-app.sh" >packaging/stage-app.sh
cp "$here/packaging/stage-debian.sh" packaging/
touch packaging/debian/{control,postinst,prerm,postrm}
sh packaging/stage-debian.sh pkg stage >/dev/null
test "$(ls -A pkg/usr/lib/pflow/models)" = ggml-base-q5_1.bin
printf junk >stage/models/ggml-base-q5_1.bin
if sh packaging/stage-app.sh stage broken >/dev/null 2>&1; then exit 1; fi
for name in ggml-small.bin parakeet-v3-int8/{encoder.int8.onnx,decoder.int8.onnx,joiner.int8.onnx,tokens.txt};do
    printf test >"$models/$name"
done
source packaging/arch/pflow.install
source "$here/listener-safety.sh"
pre_upgrade
test "$models/ggml-small.bin" -ef "$dest/whisper-small/ggml-small.bin"
test "$(ls "$dest/parakeet-v3-int8" | wc -l)" = 4
# Repair a damaged import without damaging the old hard-linked source.
folder=$dest/whisper-small
rm "$folder/ggml-small.bin"
printf junk > "$folder/ggml-small.bin"
mkdir "$folder.new.abcdef01" "$folder.new.abcdef02" outside
printf test > "$folder.new.abcdef01/ggml-small.bin"
chmod 777 "$folder.new.abcdef02"
printf test > "$folder.new.abcdef02/ggml-small.bin"
printf test > outside/ggml-small.bin
ln -s "$fixture/outside" "$folder.new.abcdef03"
pre_upgrade
test ! -e "$folder.new.abcdef01"
test -f "$folder.new.abcdef02/ggml-small.bin"
test -f outside/ggml-small.bin
! compgen -G "$folder.new.*.previous" >/dev/null || exit 1
cmp "$folder/ggml-small.bin" "$models/ggml-small.bin"
mv "$dest" previous
sh pkg/DEBIAN/preinst upgrade
test -f "$dest/whisper-small/ggml-small.bin"
test -f "$dest/parakeet-v3-int8/tokens.txt"
mv "$dest" second
# A staging failure always gives the save-and-retry advice, never removal.
mkdir failing
for tool in mktemp cp; do
    for cmd in "$tool" ln; do
        printf '#!/bin/sh\nexit 1\n' >"failing/$cmd"
        chmod +x "failing/$cmd"
    done
    if PATH="$PWD/failing:$PATH" sh pkg/DEBIAN/preinst upgrade 2>notice; then exit 1; fi
    grep -Fq "couldn’t save Whisper Small. The update stopped. Free up space, check that you can save files on this drive and run the update again." notice
    rm "failing/$tool"
done
# Only clean a safe file under safe parents, including after the old package is gone.
stage=$folder.new.abcdefgh
mkdir -p "$stage"
printf test >"$stage/ggml-small.bin"
chmod 777 var/lib/pflow
_pflow_tidy whisper-small ggml-small.bin 4 "$digest"
test -f "$stage/ggml-small.bin"
chmod 755 var/lib/pflow
chmod 666 "$stage/ggml-small.bin"
_pflow_tidy whisper-small ggml-small.bin 4 "$digest"
test -f "$stage/ggml-small.bin"
chmod 644 "$stage/ggml-small.bin"
mv "$models/ggml-small.bin" original
sh pkg/DEBIAN/preinst upgrade
test ! -e "$stage"
ln -s "$fixture/original" "$models/ggml-small.bin"
if sh pkg/DEBIAN/preinst upgrade 2>notice; then exit 1; fi
grep -q "couldn’t safely use" notice
test ! -f "$dest/whisper-small/ggml-small.bin"
unlink "$models/ggml-small.bin"
printf junk >"$models/ggml-small.bin"
if sh pkg/DEBIAN/preinst upgrade 2>notice; then exit 1; fi
grep -q "couldn’t verify" notice
pre_upgrade 2>/dev/null
test -d "$dest/whisper-small.failed"
test ! -f "$dest/whisper-small/ggml-small.bin"
test -f "$dest/parakeet-v3-int8/tokens.txt"
