#!/usr/bin/env bash
# Install Nexus as a ROOT system daemon (like coolercontrol's coolercontrold)
# for full hardware access - motherboard pwm, NVML GPU fans, kernel modules,
# raw i2c/hidraw - with no udev rules or group membership to juggle. The daemon
# adopts the active user's login session at startup so the tray, MPRIS media,
# volume, and dashboard still work. Needs sudo.
# Immutable-distro friendly (Bazzite/rpm-ostree): /opt and /etc are writable.
set -euo pipefail

# setup-sensors.sh sets the ACPI kernel parameter that unblocks the chipset
# SMBus (RGB RAM, SMBus board controllers) when it finds the firmware blocking
# it. --no-smbus leaves the boot config alone and prints the command instead.
NEXUS_ENABLE_SMBUS=1
# --update (the in-app updater): the sensor driver and menu entry are already in
# place, and setup-sensors.sh re-probing the buses would keep Nexus stopped for
# minutes with fan control back on the BIOS.
NEXUS_UPDATE=0
for arg in "$@"; do
  case "$arg" in
    --no-smbus) NEXUS_ENABLE_SMBUS=0 ;;
    --update) NEXUS_UPDATE=1 ;;
    -h|--help) echo "usage: install.sh [--no-smbus] [--update]"; exit 0 ;;
  esac
done
export NEXUS_ENABLE_SMBUS

HERE="$(cd "$(dirname "$0")" && pwd)"

# Started without a terminal (file-manager "Launch"): every step below runs
# through sudo, which prompts on /dev/tty and cannot without one. Reopen in a
# terminal window. --update is the in-app updater inside a transient unit and
# must never relaunch.
if ! { : </dev/tty; } 2>/dev/null && [ "$NEXUS_UPDATE" = 0 ] && [ -z "${NEXUS_INSTALL_IN_TERMINAL:-}" ] \
   && { [ -n "${DISPLAY:-}" ] || [ -n "${WAYLAND_DISPLAY:-}" ]; }; then
  # The guard stops a relaunch loop if the new terminal still lacks a tty.
  # The wrapper exits 0: a waiting terminal passes the child status through,
  # and a failed install must not fall through to the next terminal.
  RELAUNCH=(env NEXUS_INSTALL_IN_TERMINAL=1 bash -c \
    '"$@"; echo; read -r -p "Press Enter to close" _; exit 0' \
    _ bash "$HERE/$(basename "$0")" "$@")
  launch_in_terminal() {
    local term="$1"
    shift
    command -v "$term" >/dev/null 2>&1 || return 1
    case "$(basename "$term")" in
      konsole|alacritty|xterm|x-terminal-emulator) "$term" -e "$@" ;;
      gnome-terminal|ptyxis|kgx) "$term" -- "$@" ;;
      xfce4-terminal) "$term" -x "$@" ;;
      wezterm) "$term" start -- "$@" ;;
      kitty|foot) "$term" "$@" ;;
    esac
  }
  for term in konsole gnome-terminal ptyxis kgx xfce4-terminal \
              kitty alacritty foot wezterm xterm x-terminal-emulator; do
    if launch_in_terminal "$term" "${RELAUNCH[@]}"; then
      exit 0
    fi
  done
  command -v notify-send >/dev/null 2>&1 &&
    notify-send "Nexus installer" "No terminal found. Open a terminal and run ./install.sh" || true
  echo "No terminal found. Run ./install.sh from a terminal." >&2
  exit 1
fi
APP_DIR=/opt/nexus
UNIT=/etc/systemd/system/nexus.service
# Under `sudo ./install.sh`, $HOME is root's - resolve the invoking user so the
# menu entry and the data migration below both target the same real home.
TARGET_HOME="$HOME"
if [ -n "${SUDO_USER:-}" ]; then
  SUDO_HOME="$(getent passwd "$SUDO_USER" | cut -d: -f6)"
  [ -n "$SUDO_HOME" ] && TARGET_HOME="$SUDO_HOME"
fi
APPS_DIR="$TARGET_HOME/.local/share/applications"
ICON_DIR="$TARGET_HOME/.local/share/icons/hicolor/512x512/apps"

# Stop a running daemon first: copying onto the live /opt/nexus/Nexus is ETXTBSY
# and would abort the upgrade under set -e, and the migration below must not
# snapshot a store the old daemon is still writing.
sudo systemctl stop nexus.service 2>/dev/null || true

echo "==> Installing Nexus (root daemon) to $APP_DIR (sudo)"
sudo mkdir -p "$APP_DIR"
for entry in "$HERE"/* "$HERE"/.[!.]*; do
  [ -e "$entry" ] || continue
  case "$(basename "$entry")" in
    install.sh|uninstall.sh|README.md|nexus.service|setup-sensors.sh) continue ;;
  esac
  sudo cp -a "$entry" "$APP_DIR/"
done
sudo chmod +x "$APP_DIR/Nexus"
[ -f "$APP_DIR/openrgb/openrgb-headless" ] && sudo chmod +x "$APP_DIR/openrgb/openrgb-headless" || true
[ -f "$APP_DIR/tools/dfu-util/dfu-util" ] && sudo chmod +x "$APP_DIR/tools/dfu-util/dfu-util" || true
# SELinux: a system service can't exec from a user home (user_home_t). restorecon
# stamps the default context so systemd can launch it - except on ostree distros
# (Bazzite/Silverblue), where /opt is a symlink to /var/opt and the default there
# is var_t, which systemd refuses to exec (203/EXEC). Pin bin_t on the physical
# path first so restorecon stamps the right label.
APP_REAL="$(readlink -f "$APP_DIR")"
if [ "$APP_REAL" != "$APP_DIR" ] && command -v semanage >/dev/null 2>&1; then
  sudo semanage fcontext -a -t bin_t "${APP_REAL}(/.*)?" >/dev/null 2>&1 || true
fi
sudo restorecon -R "$APP_REAL" 2>/dev/null || true
# No semanage (or a policy that still resolves to var_t): label it directly.
if command -v selinuxenabled >/dev/null 2>&1 && selinuxenabled 2>/dev/null \
   && ! ls -Z "$APP_REAL/Nexus" 2>/dev/null | grep -q bin_t; then
  sudo chcon -R -t bin_t "$APP_REAL" 2>/dev/null || true
fi

# Desktop menu entry just opens the dashboard - the binary is the service now,
# not a user-launched app. (The tray's "Open Dashboard" gives the --app window.)
if [ "$NEXUS_UPDATE" = 0 ]; then
mkdir -p "$APPS_DIR" "$ICON_DIR"
[ -f "$APP_DIR/nexus.png" ] && cp "$APP_DIR/nexus.png" "$ICON_DIR/nexus.png" 2>/dev/null || true
cat > "$APPS_DIR/nexus.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Nexus
Comment=Nexus hardware monitoring and control
Exec=xdg-open http://localhost:9400
Icon=nexus
Terminal=false
Categories=Utility;System;
EOF
fi

# The daemon keeps everything under one machine-scope root - settings.json, db/,
# devices/, media/, apps/, firmware/, drivers/, logs/ - the way the Windows
# service uses %ProgramData%. It has no home of its own, and the logged-in
# user's home is unknowable before login, so deriving these from $HOME gave the
# daemon one config when it started at boot and a different one after a
# restart. World-readable so you can open logs/ in a file manager; the service
# chmods settings.json and the HTTPS key to 0600 itself.
DATA_DIR=/var/lib/nexus
echo "==> Preparing $DATA_DIR (sudo)"
# The unit's StateDirectory= creates this on every start; doing it here too lets
# the migration below run before the first start.
sudo install -d -m 0755 "$DATA_DIR"

# One-shot upgrade from the pre-machine-root layout: move the installing user's
# existing stores in. Only ever runs while $DATA_DIR is still empty, so a
# re-install can't bury the live config under a stale copy.
# TARGET_HOME (resolved at the top) matters here: migrating /root instead of the
# user's home would hand them a blank config - the very failure this removes.
if [ -z "$(sudo ls -A "$DATA_DIR" 2>/dev/null)" ]; then
  MIGRATED=0
  # <old dir>:<name under DATA_DIR>, empty name = merge at the root.
  for spec in \
    "$TARGET_HOME/.config/Nexus:" \
    "$TARGET_HOME/.local/share/Nexus:" \
    "$TARGET_HOME/.cache/Nexus:" \
    "$TARGET_HOME/.local/state/nexus/logs:logs"; do
    src="${spec%:*}"
    dest="${spec##*:}"
    [ -d "$src" ] || continue
    if [ -n "$dest" ]; then
      sudo cp -a "$src" "$DATA_DIR/$dest"
    else
      sudo cp -a "$src/." "$DATA_DIR/"
    fi
    echo "    migrated $src"
    MIGRATED=1
  done
  if [ "$MIGRATED" = 1 ]; then
    # cp -a preserves ownership, permissions AND the SELinux context, so the
    # copies arrive owned by the user and labelled user_home_t - unusable to a
    # confined system service. Re-stamp all three.
    sudo chown -R root:root "$DATA_DIR"
    sudo chmod -R go-w "$DATA_DIR"
    sudo find "$DATA_DIR" -type d -exec chmod go+rx {} +
    [ -d "$DATA_DIR/db" ] && sudo chmod -R go-rwx "$DATA_DIR/db"
    # The glob matters: .tmp (stranded by a crash mid-write) and .corrupt carry
    # the same auth and cloud tokens as settings.json itself.
    sudo chmod go-rwx "$DATA_DIR"/settings.json* 2>/dev/null || true
    [ -f "$DATA_DIR/nexus-local-https.pfx" ] && sudo chmod go-rwx "$DATA_DIR/nexus-local-https.pfx"
    sudo restorecon -R "$DATA_DIR" 2>/dev/null || true
    echo "    old copies left in place - delete them once you have confirmed the upgrade"
  fi
fi

# Load the motherboard Super-I/O fan driver (it87 etc.). Root daemon reads/writes
# hwmon directly; this only ensures the kernel module is present.
# sudo's env_reset drops exported variables, so the opt-out is passed explicitly.
if [ "$NEXUS_UPDATE" = 0 ]; then
  sudo NEXUS_ENABLE_SMBUS="$NEXUS_ENABLE_SMBUS" bash "$HERE/setup-sensors.sh" \
    || echo "   (sensor driver setup skipped)"
fi

echo "==> Installing + enabling the system service (sudo)"
sudo cp "$HERE/nexus.service" "$UNIT"
sudo restorecon "$UNIT" 2>/dev/null || true
# An older unit was WantedBy=multi-user.target. `systemctl enable` only manages
# the symlinks the CURRENT [Install] names, so that one survives every upgrade
# and forms an ordering cycle (graphical.target is after multi-user.target),
# which systemd breaks by deleting this unit's start job: Nexus then never
# starts at boot and has to be started by hand after every reboot.
# Only where graphical.target is the default - on a headless box it never
# activates, so that symlink is the only thing that starts the service.
STALE_WANTS=/etc/systemd/system/multi-user.target.wants/nexus.service
if [ -e "$STALE_WANTS" ]; then
  if [ "$(systemctl get-default 2>/dev/null)" = "graphical.target" ]; then
    sudo rm -f "$STALE_WANTS"
    echo "   removed a stale multi-user.target link that stopped Nexus starting at boot"
  else
    echo "   this system boots to $(systemctl get-default 2>/dev/null); keeping the"
    echo "   multi-user.target link so Nexus still starts without a graphical session"
  fi
fi
sudo systemctl daemon-reload
sudo systemctl enable nexus.service
# restart, not `enable --now`: --now leaves an already-running unit alone, so an
# upgrade would keep serving the old binary until the next boot.
sudo systemctl restart nexus.service

# Preflight the runtime dependencies Nexus cannot bundle. Each fails silently
# at the far end otherwise - openrgb-headless exits before it opens its port
# (RGB just never appears), libSkiaSharp does not load (device screens stay
# blank), and the panel kiosk has nothing to spawn - so say it here, once,
# while the user is still looking at a terminal.
echo
MISSING_LIBS="$(ldd "$APP_DIR/openrgb/openrgb-headless" 2>/dev/null | awk '/not found/ {print $1}' | sort -u || true)"
if [ -n "$MISSING_LIBS" ]; then
  echo "WARNING: the RGB engine is missing shared libraries, so lighting will not come up:"
  printf '  %s\n' $MISSING_LIBS
  echo "  Debian/Ubuntu/Mint: sudo apt install libhidapi-hidraw0 libusb-1.0-0"
  echo "  Fedora/Bazzite:     sudo dnf install hidapi libusb1"
  echo "  Arch:               sudo pacman -S hidapi libusb"
fi
# openrgb-headless dlopen()s libhidapi-libusb, so ldd above cannot see it; the
# HID devices only libusb can reach (HyperX Quadcast S, DuoCast) need it.
LDCONFIG="$(command -v ldconfig || echo /sbin/ldconfig)"
# Captured first: grep -q exits on the first match, and under pipefail the
# SIGPIPE it leaves ldconfig would read as "not installed".
LDCACHE="$([ -x "$LDCONFIG" ] && "$LDCONFIG" -p 2>/dev/null || true)"
if [ -n "$LDCACHE" ] && ! grep -q 'libhidapi-libusb\.so\(\.0\)\? ' <<<"$LDCACHE"; then
  echo "WARNING: libhidapi-libusb is not installed, so some USB RGB devices (e.g. HyperX Quadcast S) will not be detected:"
  echo "  Debian/Ubuntu/Mint: sudo apt install libhidapi-libusb0"
  echo "  Fedora/Bazzite:     sudo dnf install hidapi"
  echo "  Arch:               sudo pacman -S hidapi"
fi
MISSING_RENDER_LIBS="$(ldd "$APP_DIR/libSkiaSharp.so" 2>/dev/null | awk '/not found/ {print $1}' | sort -u || true)"
if [ -n "$MISSING_RENDER_LIBS" ]; then
  echo "WARNING: the device-screen renderer is missing shared libraries, so Stream Deck keys and LCD screens will not draw:"
  printf '  %s\n' $MISSING_RENDER_LIBS
  echo "  Debian/Ubuntu/Mint: sudo apt install libfontconfig1"
  echo "  Fedora/Bazzite:     sudo dnf install fontconfig"
  echo "  Arch:               sudo pacman -S fontconfig"
fi

# Mirrors LinuxBrowsers.FixedSearchDirs and the DesktopBrowserCatalog Linux
# lists (InstallShBrowserListTests): a narrower list here would warn about a
# browser the service goes on to find.
HAVE_BROWSER=0
# Streamed panels render only in a non-Flatpak Chromium-family browser
# (LinuxStreamRenderHost); Firefox, its forks and Flatpaks serve the kiosks alone.
HAVE_PANEL_RENDERER=0
BROWSER_DIRS=(
  "$TARGET_HOME/.local/share/flatpak/exports/bin" /var/lib/flatpak/exports/bin
  /usr/bin /usr/local/bin /bin /opt/bin /snap/bin /var/lib/snapd/snap/bin
  "$TARGET_HOME/.local/bin"
)
CHROMIUM_NAMES=(
  org.chromium.Chromium com.google.Chrome com.brave.Browser com.microsoft.Edge
  chromium chromium-browser chromium-freeworld ungoogled-chromium
  google-chrome google-chrome-stable brave brave-browser
  brave-browser-stable brave-browser-beta brave-browser-nightly
  brave-origin brave-origin-stable brave-origin-beta brave-origin-nightly
  microsoft-edge microsoft-edge-stable vivaldi vivaldi-stable
  thorium-browser helium yandex-browser yandex-browser-stable
)
FIREFOX_NAMES=(
  org.mozilla.firefox firefox firefox-esr
  zen-browser zen librewolf floorp cachy-browser waterfox
  app.zen_browser.zen io.gitlab.librewolf-community one.ablaze.floorp
  net.waterfox.waterfox
)
for dir in "${BROWSER_DIRS[@]}"; do
  for name in "${CHROMIUM_NAMES[@]}"; do
    [ -e "$dir/$name" ] || continue
    HAVE_BROWSER=1
    case "$dir" in
      */flatpak/exports/bin) ;;
      *) HAVE_PANEL_RENDERER=1 ;;
    esac
  done
  for name in "${FIREFOX_NAMES[@]}"; do
    [ -e "$dir/$name" ] || continue
    HAVE_BROWSER=1
  done
done
if [ "$HAVE_BROWSER" = 0 ]; then
  echo "WARNING: no supported browser found. The Y70 panel and any promoted"
  echo "  monitor run as a browser kiosk window and cannot open without one."
  echo "  Install firefox, chromium, chrome, brave, edge or vivaldi (package,"
  echo "  flatpak or snap), then: sudo systemctl restart nexus"
fi
if [ "$HAVE_PANEL_RENDERER" = 0 ]; then
  echo "WARNING: no Chromium-family browser installed as a package or snap, so"
  echo "  streamed panels (fan, AIO and LCD screens) stay dark. Firefox and"
  echo "  Flatpak browsers cannot draw them. Install chromium, chrome, brave,"
  echo "  edge or vivaldi as a package or snap."
fi

echo
echo "Nexus installed as a root daemon. Dashboard: http://localhost:9400"
echo "Data lives in $DATA_DIR. Hardware control starts at boot; the tray and"
echo "media controls attach to your login session as soon as you log in."
