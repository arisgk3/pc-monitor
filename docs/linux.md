# PC Monitor on Linux

**Fan control is not yet tested on real hardware.** On one real PC only the sensors have been read so far. Go through the steps below in order and stop at the first one that looks wrong.

Needs a 64-bit Intel or AMD PC with systemd (Ubuntu, Debian, Fedora, Arch, Mint and most others).

## Install

Build the package (needs the .NET 10 SDK; Git Bash on Windows works too):

```sh
sh tools/linux/pack.sh out
```

Copy `out/pc-monitor-linux-x64.tar.gz` to the Linux PC, then there:

```sh
tar xzf pc-monitor-linux-x64.tar.gz
sudo sh pc-monitor/install.sh
```

This puts the program in `/opt/pc-monitor`, adds it to the app menu, and starts a small root service, `pc-monitor-helper`. The app itself never runs as root. Only the helper moves fans, and only for the account that installed it. If the app crashes or hangs, the helper hands the fans back.

To take it off again: `sudo sh pc-monitor/install.sh remove`

### Arch Linux

The package is not on the AUR yet, because new AUR accounts are closed. Build the same package from this repository:

```sh
sudo pacman -S --needed base-devel git
git clone -b linux https://github.com/arisgk3/pc-monitor.git
cd pc-monitor/tools/linux/aur
makepkg -si
```

To update, run `makepkg -Csi` there again; it fetches the newest code itself. If you used `install.sh` before, remove that copy first. After installing, start the helper for your own account:

```sh
sudo systemctl enable --now pc-monitor-helper@$(id -u)
```

Only one account per PC can use it.

## First test, on every PC

Close other fan software first (fancontrol, CoolerControl, thinkfan, nbfc): two programs would fight over the fans.

1. **Look only.** Run `pc-monitor --status`. The CPU temperature should match `sensors`, each fan should show a believable speed, and the last line should say `Helper: running`.
2. **Dry run.** Open PC Monitor from the app menu. It starts in dry run and moves nothing. Compare the temperatures for a few minutes.
3. **Let it move the fans.** Turn off dry run in Settings, choose Exit in the tray menu (or run `pc-monitor --exit`), and open it again. Click **Full**: all controllable fans should get loud. Click **Standard**: they should calm down.
4. **Test the guard.** While in Full, run `pkill -9 pc-monitor`. This ends only the app, since the helper belongs to root. Within a few seconds the fans should go back to their normal speed. **If they do not, restart the PC and do not use the app on it.**
5. **Auto-configure.** Run it from the window. It takes several minutes, and fans will stop and start. Watch the CPU temperature.
6. **Sleep.** Put the PC to sleep, wake it, and check that the fans still react.

## If no fans show up

- **Desktop:** install `lm-sensors`, run `sudo sensors-detect` and accept the defaults, restart, and try `--status` again. Many boards need `sudo modprobe nct6775` (Nuvoton chips) or `sudo modprobe it87` (ITE chips).
- **Fans show a speed but "read only":** the driver does not allow control. Check that the fan header is not set to a locked mode in the BIOS.
- **MSI board, fans "read only", and `nct6683` in their names:** Linux loaded its own `nct6683` driver, which only reads on these boards. Install [nct6687d](https://github.com/Fred78290/nct6687d) (Arch: `nct6687d-dkms-git` from the AUR, plus the headers of your kernel), then make it load instead and restart:

  ```sh
  echo "blacklist nct6683" | sudo tee /etc/modprobe.d/nct6683_blacklist.conf
  echo "nct6687" | sudo tee /etc/modules-load.d/nct6687.conf
  ```

  Also remove `nct6683` from `/etc/conf.d/lm_sensors` or `/etc/modules-load.d` if it is listed there. This driver is not part of Linux and not ours.
- **AMD Radeon RX 7000 or newer, graphics card fan "read only":** these cards let a program set the fan only with AMD overdrive on, which is a kernel parameter. It is the value the driver uses now with bit `0x4000` added. This prints it:

  ```sh
  printf '0x%x\n' $(( $(cat /sys/module/amdgpu/parameters/ppfeaturemask) | 0x4000 ))
  ```

  Add `amdgpu.ppfeaturemask=<value>` to the kernel command line, with the printed value, and restart. This also unlocks the card's overclocking controls. Support for these cards is not yet tested on real hardware.
- **Laptop:** many do not let the system control their fans. PC Monitor then only shows temperatures, which is the expected result and not a fault.
- **ASUS laptop, fans "full speed or automatic only":** the firmware only lets programs switch each fan between full speed and its own automatic curve. Full mode and the safety rule use full speed; otherwise the laptop runs them. Auto-configure leaves them out. A fan whose switch the firmware refuses (on some models the GPU fan) is left automatic after three tries.
- **ThinkPad:** control is off by default. Put `options thinkpad_acpi fan_control=1` in `/etc/modprobe.d/thinkpad_acpi.conf` and restart.

## Good to know

- GNOME shows tray icons only with the AppIndicator extension. Without it, opening PC Monitor from the app menu brings the window back, and `pc-monitor --exit` ends it.
- NVIDIA temperatures and fans need NVIDIA's own driver.
- The falling snow is redrawn all the time and can use a lot of CPU where the graphics card does not do the drawing. Turn it off under Christmas theme in Settings.
- Logs: `~/.config/PcMonitor/app.log` for the app, `journalctl -u pc-monitor-helper` for the helper.
- `pc-monitor --help` lists the commands for use without a window.
