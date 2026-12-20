#!/bin/bash
# Run after sourcing the real hook. $models is a private fixture in the test root.
set -eu
reject() {
    local label=$1
    shift
    if "$@"; then echo "Accepted unsafe $label" >&2; exit 1; fi
    echo "Refused $label"
}
platform=arch
sample=$models/ggml-small.bin
chmod 664 "$sample"
reject group-writable _pflow_source "$sample"
chmod 646 "$sample"
reject world-writable _pflow_source "$sample"
chmod 644 "$sample"
ln -s ggml-small.bin "$models/alias"
reject link _pflow_source "$models/alias"
# Linux symlinks normally have mode 0777, which hides a missing link guard.
# Check it independently of the mode check by reporting target metadata.
stat() { command stat -L "$@"; }
reject link-independent-of-mode _pflow_source "$models/alias"
unset -f stat
mkfifo "$models/pipe"
reject nonregular _pflow_source "$models/pipe"
if [ "$(id -u)" = 0 ]; then
    chown 1000 "$sample"
    reject owner _pflow_source "$sample"
    chown 0 "$sample"
else
    stat() {
        if [ "$2" = %u ]; then echo 0; else command stat "$@"; fi
    }
    reject owner _pflow_source "$sample"
    unset -f stat
fi
chmod 777 usr/lib/pflow
reject parent _pflow_pack "$models" whisper-small ggml-small.bin 4 "$digest"
chmod 755 usr/lib/pflow
platform=debian
chmod 664 "$sample"
# Stand in only for the guest's group number when running without privilege.
if [ "$(id -u)" != 0 ]; then
    stat() {
        if [ "$2" = %g ]; then echo "$fixture_group"; else command stat "$@"; fi
    }
fi
getent() {
    if [ "$1" = group ]; then echo "root:x:0:$members"
    else echo "test:x:1000:$gid::/:"; fi
}
members= gid=1000 fixture_group=0
_pflow_source "$sample"
if [ "$(id -u)" = 0 ]; then chgrp 50 "$sample"; else fixture_group=50; fi
reject other-group _pflow_source "$sample"
if [ "$(id -u)" = 0 ]; then chgrp 0 "$sample"; else fixture_group=0; fi
members=test
reject second-member _pflow_source "$sample"
members= gid=0
reject primary-group _pflow_source "$sample"
unset -f getent
unset -f stat || :
chmod 644 "$sample"
