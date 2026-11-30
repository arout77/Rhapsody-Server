#!/bin/sh
# Removes Rhapsody Server's program, menu entry and background service. Your sites and databases are kept.
set -eu
data=${XDG_DATA_HOME:-$HOME/.local/share}
app=${RS_APP_DIR:-$data/rhapsody-server-app}
bindir=${RS_BIN_DIR:-$HOME/.local/bin}

if [ -x "$app/rhapsody-server" ]; then
  "$app/rhapsody-server" stop >/dev/null 2>&1 || true
  "$app/rhapsody-server" uninstall || true
fi
rm -f "$bindir/rhapsody-server"
rm -rf "$app"
echo "Removed. Your data is still in $data/rhapsody-server (delete that folder to remove sites and databases too)."
