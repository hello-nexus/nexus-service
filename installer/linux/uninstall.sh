#!/usr/bin/env bash
# Remove the Nexus root daemon. Needs sudo.
set -euo pipefail

echo "==> Stopping + disabling the system service (sudo)"
# The service consumes this at its stop and has OpenRGB hand every device back to hardware mode first.
sudo sh -c 'mkdir -p /var/lib/nexus && echo 1 > /var/lib/nexus/release-on-stop' 2>/dev/null || true
sudo systemctl disable --now nexus.service 2>/dev/null || true
sudo rm -f /etc/systemd/system/nexus.service
sudo systemctl daemon-reload 2>/dev/null || true

echo "==> Removing app + menu entry (sudo)"
sudo rm -rf /opt/nexus
# Mirror install.sh: under sudo, $HOME is root's, not where the entry was written.
TARGET_HOME="$HOME"
if [ -n "${SUDO_USER:-}" ]; then
  SUDO_HOME="$(getent passwd "$SUDO_USER" | cut -d: -f6)"
  [ -n "$SUDO_HOME" ] && TARGET_HOME="$SUDO_HOME"
fi
rm -f "$TARGET_HOME/.local/share/applications/nexus.desktop"
# Written by the service, not this installer (the nexus:// scheme handler).
rm -f "$TARGET_HOME/.local/share/applications/nexus-url-handler.desktop"
rm -f "$TARGET_HOME/.local/share/icons/hicolor/512x512/apps/nexus.png"
# Current builds keep the KWin scripts under /var/lib/nexus (never scanned for autoload). Earlier builds wrote them
# into the user's home, where KWin still autoloads them at login, and could leave kwin/ and kwin/scripts/ root-owned.
# Delete as the user so a planted symlink can only reach what they own; root acts only when no path component is a symlink.
sudo rm -rf /var/lib/nexus/kwin-scripts
KWIN_DIR="$TARGET_HOME/.local/share/kwin/scripts"
no_links() {
  for c in "$TARGET_HOME/.local" "$TARGET_HOME/.local/share" "$TARGET_HOME/.local/share/kwin" "$KWIN_DIR" "$@"; do
    [ -L "$c" ] && return 1
  done
  return 0
}
OWNER="${SUDO_USER:-$(id -un)}"
if [ "$OWNER" != root ] && no_links && [ -d "$KWIN_DIR" ]; then
  for d in "$TARGET_HOME/.local/share/kwin" "$KWIN_DIR"; do
    [ "$(stat -c %u "$d")" = 0 ] && sudo chown -h "$OWNER:" "$d"
  done
fi
for id in nexus-panel-y70 nexus-focus; do
  if [ "$OWNER" != root ]; then sudo -u "$OWNER" rm -rf "$KWIN_DIR/$id" 2>/dev/null || true
  else rm -rf "$KWIN_DIR/$id" 2>/dev/null || true; fi
  if [ -e "$KWIN_DIR/$id" ]; then
    if no_links "$KWIN_DIR/$id" "$KWIN_DIR/$id/contents" "$KWIN_DIR/$id/contents/code"; then
      sudo rm -rf "$KWIN_DIR/$id" || echo "Could not remove $KWIN_DIR/$id; remove it by hand."
    else
      echo "Left $KWIN_DIR/$id (symlink in path); remove it by hand."
    fi
  fi
done

echo "Nexus removed. Settings, profiles and media were left in /var/lib/nexus;"
echo "delete it by hand to wipe them. The it87/sensors module config under"
echo "/etc/modules-load.d + /etc/modprobe.d (if installed) and any DKMS module"
echo "were left in place."
