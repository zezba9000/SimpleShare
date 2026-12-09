#!/bin/sh
set -eu

usage() {
    echo 'Usage: sh publish.sh [win-x86|win-x64|win-arm64|osx-x64|osx-arm64|linux-x64|linux-arm64]' >&2
    exit 2
}

case $# in
    0) set -- win-x86 win-x64 win-arm64 osx-x64 osx-arm64 linux-x64 linux-arm64 ;;
    1) case "$1" in
           win-x86|win-x64|win-arm64|osx-x64|osx-arm64|linux-x64|linux-arm64) ;;
           *) usage ;;
       esac ;;
    *) usage ;;
esac

CDPATH= cd -- "$(dirname -- "$0")"
for target do
    echo "Publishing SimpleShare for $target"
    dotnet publish SimpleShare/SimpleShare.csproj -c Release -r "$target" --self-contained true -p:PublishTrimmed=true -o "artifacts/publish/$target"
done
