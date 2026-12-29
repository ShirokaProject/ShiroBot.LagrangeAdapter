#!/bin/sh
set -eu
cd "${1:-/opt/shirobot}"
lib="$(brew --prefix libmsquic)/lib"
if [ ! -r "$lib/libmsquic.2.dylib" ]; then
    echo '请先执行 brew install libmsquic' >&2
    exit 1
fi
export DYLD_LIBRARY_PATH="$lib${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
export DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP3SUPPORT=1
exec ./ShiroBot
