#!/bin/sh
set -eu
bin=$(CDPATH= cd "$(dirname "$0")" && pwd)
# Managed installs use a persistent working directory and an explicit config.
if [ "$#" -eq 0 ]; then cd "$bin"; fi
umask 077
# Some minimal 1Panel hosts have no ICU. Keep the fallback local to the
# server, and respect both an explicit operator setting and a bundled ICU.
if [ -z "${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT+x}" ] && [ -z "${DOTNET_SYSTEM_GLOBALIZATION_APPLOCALICU:-}" ]; then
    have_icu=no
    for lib in "$bin"/libicuuc.so.* /lib*/libicuuc.so.* /usr/lib*/libicuuc.so.* /usr/lib/*-linux-gnu/libicuuc.so.* /usr/local/lib/libicuuc.so.*; do
        if [ -r "$lib" ]; then have_icu=yes; break; fi
    done
    if [ "$have_icu" = no ] && ! (ldconfig -p 2>/dev/null | grep -q 'libicuuc\.so'); then
        echo '[RimSphere] ICU not found. Using invariant globalization for this server process.' >&2
        export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
    fi
fi
exec "$bin/RimSphere.Server" "$@"
