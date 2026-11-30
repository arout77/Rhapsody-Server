#!/bin/sh
# Installs Rhapsody Server for the current user. No root needed.
#   ./install.sh            install (or upgrade), add it to the applications menu
#   ./install.sh --enable   the same, and start it automatically when you log in
set -eu

here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
data=${XDG_DATA_HOME:-$HOME/.local/share}
app=${RS_APP_DIR:-$data/rhapsody-server-app}      # the program's files; your sites and databases live in $data/rhapsody-server and are never touched here
bindir=${RS_BIN_DIR:-$HOME/.local/bin}

if [ ! -f "$here/rhapsody-server" ]; then
  echo "rhapsody-server was not found next to install.sh. Run this from the unpacked folder." >&2
  exit 1
fi

# An older copy that is running has to stop before its files are replaced.
if [ -x "$app/rhapsody-server" ]; then
  "$app/rhapsody-server" stop >/dev/null 2>&1 || true
fi

mkdir -p "$(dirname -- "$app")" "$bindir"
rm -rf "$app.new"
mkdir -p "$app.new"
cp -a "$here/." "$app.new/"
chmod +x "$app.new/rhapsody-server"        # an archive made on Windows doesn't keep the executable bit
rm -rf "$app.old"
[ -d "$app" ] && mv "$app" "$app.old"
mv "$app.new" "$app"
rm -rf "$app.old"

ln -sf "$app/rhapsody-server" "$bindir/rhapsody-server"
"$app/rhapsody-server" install "$@"

case ":$PATH:" in
  *":$bindir:"*) ;;
  *) echo "Note: $bindir is not on your PATH yet, so the 'rhapsody-server' command works after you log out and in again. The applications-menu entry works now." ;;
esac

echo
echo "Rhapsody Server also needs these from your distribution (it tells you the exact command when one is missing):"
echo "  nginx or Apache, PHP-FPM, Redis. MariaDB, Mailpit and the rest are downloaded by the app."
