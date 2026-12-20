#!/bin/sh
set -eu
here=$(dirname "$0")
root=$1
mkdir -p "$root/DEBIAN"
cp "$here/debian/"* "$root/DEBIAN/"
{
    echo '#!/bin/sh'
    sed -n '1,/^# End shared preservation/p' "$here/arch/pflow.install"
    echo 'if [ "$1" = upgrade ]; then platform=debian _pflow_preserve; fi'
} > "$root/DEBIAN/preinst"
chmod 755 "$root/DEBIAN/preinst" "$root/DEBIAN/postinst" "$root/DEBIAN/prerm" "$root/DEBIAN/postrm"
sh "$here/stage-app.sh" "$2" "$root/usr/lib/pflow"
