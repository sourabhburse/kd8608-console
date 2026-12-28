# KD8608 console

A plain replacement for the vendor's EV8K/KD8K tool, for KD8608 G3-PLC modems. Runs on Windows and Linux.

## Start it

The programs are not in the repository. Build them first, see [Build](#build).

| System | Run |
| --- | --- |
| Windows | `dist\win-x64\kd8608-console.exe` |
| Linux | `dist/linux-x64/kd8608-console` |

The app opens in its own window through Edge, Chrome or Chromium, or in your default browser if none of them is installed. It listens on this computer only (127.0.0.1). Closing the window ends it.

Options: `--no-window` prints the address instead of opening a window, `--port N` fixes the local port.

**Linux serial ports:** your user must be in the `dialout` group. Run `sudo usermod -aG dialout $USER`, then log in again.

## Connect through the DCU (ser2net)

```yaml
connection: &kd8608
  accepter: tcp,5001
  connector: serialdev,/dev/ttyUSB0,115200n81,local
```

Replace `/dev/ttyUSB0` with the modem's device on the DCU. Use plain `tcp`, without telnet and without a banner. Only one program can use the modem at a time.

## What it does and does not do

- **Network** shows every node as a table or as a map. Pick one to ping it, find its path, remove it or send it messages. Its replies stay next to it. On a modem with radio, every link says PLC (power line) or RF (radio), and you can filter by it. Nodes behind another node say Unknown until you use **Find path**, because the modem lists only the first hop.
- **Firmware**, **Registers**, **Set up** and, in Expert mode, **Console**.
- On modems with radio, **Registers** also shows the radio settings. Other modems do not list them.
- Register changes and set up last until the modem restarts.
- Register changes and set up never write flash. Only **Firmware > Write to modem** does.

**Light or dark:** use the link at the top right. The app remembers it.

## Update firmware

Open **Firmware** and choose a folder. The app looks in it and in the folders inside it, three levels down, and lists every MAC (`envspfw*.eif`) and PHY (`envdspfw*.eif`) file with its version. Pick the ones to write, or leave a part on **No change**.

- Picking a MAC also picks the PHY the supplier paired it with, if its activation record (`.eaf`) is there. The app warns about pairs the supplier did not make, and about going back to an older version.
- The app makes the activation record itself from the versions you picked, so you do not choose an `.eaf` file.
- Files that are damaged or that the app refuses are under **files left out**, with the reason.
- The modem reports only three parts of a version. It shows both 5.0.46 and 5.0.46-1 as 5.0.46, so the app says when it cannot confirm which one runs.

The images go to the spare copies and the activation record goes last. If anything fails before that, or you press Stop, the modem keeps its current firmware.

- The app never locks or unlocks flash. If a board is write protected, the update does not start.
- It does not write the boot loader, device table or access list.
- Folders for modems wired over SPI are refused, because that firmware does not answer on the serial port.
- Closing the window during an update does not stop it.
- The limits are enforced in `Mid.IsPlainUpdate` and `ModemClient.WriteFlashAsync`, below every screen. The Console cannot send flash messages at all.

### MIP and PDT files

PDT (`.pdtt`, `.pdt`) holds default values. MIP (`.ecft`, `.ecf`) holds what the modem does at every start, such as its MAC address and joining or starting a network. Pick them on the same screen, with or without firmware. They are left alone unless you choose one.

- The modem keeps only one copy of each. The app saves the old ones first in `backups` in its settings folder, writes the new ones, and reads them back to compare. To go back, choose the backup folder in the same screen.
- If writing fails, write the file again before the modem restarts.
- A PDT with “SC” in its name keeps the radio on a single channel, without frequency hopping. The app says so when you pick it. Give every modem in a network the same kind.
- A MIP file can set the MAC address. Change it in the text file for each modem, because two modems with the same address cannot share a network. The app checks each line's checksums.
- Files that write flash, restart the modem at every start, or silence its replies are refused.

Settings and known node addresses are kept in `%APPDATA%\kd8608-console` or `~/.config/kd8608-console`. Set `KD8608_DATA` to use another folder.

## Build

Needs the .NET 10 SDK. `publish.ps1` or `publish.sh` builds both programs into `dist`. Add `linux-arm64` to build for an ARM board.

- `src/Core`: protocol, serial and TCP links, modem session
- `src/App`: local server and screens
- `src/Sim`: a pretend modem. `dotnet run --project src/Sim -- 5001`, then connect to 127.0.0.1 port 5001
- `tests`: `dotnet test tests`
