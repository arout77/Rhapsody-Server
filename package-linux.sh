#!/bin/sh
# Builds the Linux download: rhapsody-server-<version>-linux-x64.tar.gz in ./dist-linux
# Needs the .NET 8 SDK. Runs on Linux, macOS, WSL, Git Bash and in CI; package-linux.cmd calls this on Windows.
#   ./package-linux.sh 0.3.0
set -eu
version=${1:-0.0.0-dev}
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out="$root/dist-linux"
stage="$out/rhapsody-server"

rm -rf "$out"
mkdir -p "$stage"

# Self-contained: nobody has to install the .NET runtime.
dotnet publish "$root/src/RhapsodyServer.Host.Linux" -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=false -p:Version="$version" -o "$stage"

cp "$root/packaging/linux/install.sh" "$root/packaging/linux/uninstall.sh" "$stage/"
[ -f "$root/LICENSE" ] && cp "$root/LICENSE" "$stage/"
[ -f "$root/THIRD-PARTY-NOTICES.md" ] && cp "$root/THIRD-PARTY-NOTICES.md" "$stage/"
chmod +x "$stage/install.sh" "$stage/uninstall.sh" "$stage/rhapsody-server" 2>/dev/null || true

name="rhapsody-server-$version-linux-x64.tar.gz"
tar -czf "$out/$name" -C "$out" rhapsody-server
echo
echo "Done: $out/$name"
echo "Users unpack it and run ./install.sh"
