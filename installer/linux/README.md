# Nexus for Linux (x86-64)

A single `linux-x64` build covers mainstream **glibc x86-64 desktop Linux** -
Ubuntu/Debian, Fedora (incl. Bazzite/SteamOS-like), Arch, openSUSE, Pop!_OS,
Mint. Not covered: musl distros (Alpine) and ARM64.

## Install

```sh
tar xf Nexus-Linux-x64.tar.gz
cd nexus
./install.sh
```

This installs Nexus as a **root systemd daemon** for full hardware access
(motherboard PWM, NVML GPU fans, kernel modules, raw i2c/hidraw) with no
udev rules or group membership to juggle:

- app in `/opt/nexus`, unit at `/etc/systemd/system/nexus.service`
  (enabled and started immediately)
- data in `/var/lib/nexus` - settings, profiles, device media, apps, caches
  and logs, one machine-scope root like `%ProgramData%` on Windows
- an application menu entry that opens the dashboard
- the chipset SMBus (`i2c-dev` plus the host driver) and the motherboard
  Super-I/O sensor driver, both via `setup-sensors.sh`

Some boards' firmware claims the SMBus region in ACPI, which stops the kernel
driver binding and hides RGB RAM and SMBus board controllers. Where that is the
cause, `install.sh` sets `acpi_enforce_resources=lax` and asks you to reboot;
`./install.sh --no-smbus` leaves the boot config alone and prints the command
instead.

Upgrading from a build that stored data under your home (`~/.config/Nexus`,
`~/.local/share/Nexus`, `~/.cache/Nexus`, `~/.local/state/nexus/logs`)?
`install.sh` copies it into `/var/lib/nexus` the first time, and leaves the
originals alone so you can delete them once the upgrade looks right.

Needs `sudo`. Immutable-distro friendly (Bazzite/rpm-ostree): `/opt` and
`/etc` are writable there.

Three things Nexus cannot bundle, all checked by `install.sh`, which prints a
warning naming the package if any is missing:

- **hidapi + libusb**, for the RGB engine. Fedora/Bazzite and Arch ship them;
  Debian/Ubuntu/Mint need `sudo apt install libhidapi-hidraw0 libhidapi-libusb0
  libusb-1.0-0` (libhidapi-libusb0 reaches USB devices hidraw cannot, such as
  the HyperX Quadcast S).
- **fontconfig**, for the device-screen renderer (Stream Deck keys, LCD
  screens). Desktop installs ship it; otherwise `sudo apt install libfontconfig1`
  (`fontconfig` on Fedora/Bazzite and Arch).
- **A browser** for the Y70 panel and promoted-monitor kiosks. A
  Chromium-family browser is used when one is installed (`chromium`, `chrome`,
  `brave`, `edge`, `vivaldi` and the ungoogled-chromium forks), otherwise
  Firefox in `--kiosk` mode; any of them installed by package, flatpak or
  snap. Nexus searches the system, flatpak, snap and `~/.local/bin` prefixes.
  Streamed LCD panels (such as the Universal Screen 8.8) render in a headless
  Chromium-family browser instead, so they need a native package of one; a
  Flatpak browser cannot render them and Firefox is not used.

Open the dashboard at <http://localhost:9400>.

> Hardware control - fans, pump, RGB - comes up at boot and never waits for a
> login. The tray, MPRIS media, volume and dashboard need a graphical session,
> so the daemon adopts yours as soon as one appears, whether that is at
> startup or when you log in later.

## Manage

```sh
systemctl status nexus            # state
sudo systemctl restart nexus      # restart
journalctl -u nexus -f            # logs
```

Installing an update from the dashboard downloads the new tarball and re-runs
its `install.sh --update` (no sensor setup, no menu entry) in a transient
`nexus-ota-install` systemd unit, logging to
`/var/lib/nexus/updates/ota-install-<version>.log`.

## Uninstall

From the extracted tarball directory (`uninstall.sh` is not copied to
`/opt/nexus`):

```sh
./uninstall.sh
```

Your data in `/var/lib/nexus` is left in place - remove it by hand to wipe
settings, profiles and media. The sensors module config under
`/etc/modules-load.d` + `/etc/modprobe.d` and any DKMS module are left too.

## What works on Linux

Sensors (hwmon), CPU/GPU performance, network, USB enumeration, screen-time,
shortcuts, weather, audio-reactive lighting, system tray, start at boot -
plus, in this build: RGB (OpenRGB, native i2c/hidraw), HYTE serial devices
(NP50 / MiniHub / CNVS / Q-series cooler / Y70), the Q-series panel (Q60 /
Q80, driven over the bundled adb; no USB-reset recovery on Linux yet),
motherboard fan control (hwmon PWM), keyboard macros (uinput), media (MPRIS), volume
(PipeWire/PulseAudio), display brightness (backlight + DDC/CI), and
screen-mirror lighting (xdg-desktop-portal ScreenCast).

The Y70 panel and any promoted monitor run as a browser kiosk window
(Chromium-family, else Firefox). Both X11 and Wayland sessions work: the daemon
reads the session type from logind and hands a Chromium kiosk the matching
`--ozone-platform`, plus
`DISPLAY`/`XAUTHORITY` taken from the session leader on X11. Display layout is
the compositor's, and Nexus renders to whatever geometry it gives the kiosk:

- Rotate the Y70 to portrait and keep your main monitor primary in the
  desktop's display settings (KDE persists this in `kwinoutputconfig.json`).
- On X11 the service reads the output layout from `xrandr` and positions each
  Chromium kiosk on its own monitor, under any window manager. Firefox has no
  window-position flag, so outside KDE it opens where the window manager puts it.
- On X11 the service also maps the Y70 touchscreen to its own monitor with
  `xinput`, each time the kiosk opens and from "Repair touch mapping" on the Y70
  settings page. While a Chromium kiosk is open, a touch neither moves the
  desktop cursor nor takes keyboard focus; the touchscreen is detached from the
  desktop pointer for that time, so other windows on the Y70 do not receive it.
  With Firefox only the mapping is applied. Install the `xinput` package
  (`xorg-xinput` on Arch) if the repair reports that the helper is not available;
  if it is installed, the service log names the `xinput` or `xrandr` call that failed.
  - A Chromium kiosk takes no keyboard input, so fill in text fields (for example
    Home Assistant setup) from the dashboard on another monitor. Flatpak browsers
    are not covered: there a touch still takes keyboard focus.
  - After changing the monitor layout or reconnecting the Y70's USB cable while
    the kiosk is open, use "Repair touch mapping".
  - If Nexus is killed, the touchscreen can stay detached. Start Nexus again and,
    if touch does not come back, use "Repair touch mapping". For the same reason, a
    Y70 touchscreen you detached yourself with `xinput float` is reattached.
  - Turning "Show Panel" off does not close an open kiosk yet; restart Nexus to use
    the Y70 as a normal touchscreen.
- Wayland gives clients no way to pick an output, and KWin puts a new
  fullscreen window on the primary screen. On KDE the service loads a small
  KWin script (`nexus-panel-y70`, alongside the `nexus-focus` one) that moves
  the kiosk onto the Y70's output and keeps it fullscreen. The daemon writes
  both under `/var/lib/nexus/kwin-scripts` (root-owned, so it never writes into
  your home) and loads them by path over D-Bus on every start; KWin does not
  autoload them from there. Copies that earlier versions left in
  `~/.local/share/kwin/scripts` are removed on start; the daemon also hands a
  root-owned `kwin/` and `kwin/scripts/` back to you and removes a root-owned
  `nexus-focus` package, without following symlinks, and skips that repair if it
  finds one. `uninstall.sh` removes both locations and does the same ownership repair. Other Wayland
  compositors expose no equivalent, so there the kiosk opens on whichever
  screen the compositor picks.

Not available on Linux: the in-game FPS overlay and the floating
desktop-widget overlay (no viable host).
