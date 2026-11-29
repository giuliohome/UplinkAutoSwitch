# UplinkAutoSwitch

A Windows service that keeps the Wi-Fi as a **reserve for a wired uplink** and keeps **Internet
Connection Sharing (ICS)** pointed at whichever uplink is alive, for a PC that shares its Internet
connection with a second router or a switch.

Written in F# on .NET 10. It runs on one PC (Windows 11): read *Limits and warnings* before trying it.

## What it does

The PC has three connections: a wired uplink, a Wi-Fi uplink to the same home network, and a
private side that ICS serves.

- **Wi-Fi as a reserve.** While the cable works, the Wi-Fi device is disabled. When the cable link
  drops, the service enables the device and connects it to the home network. When the cable is back
  it keeps the Wi-Fi connected for three more minutes (links tend to drop in bursts), then disables
  the device again, but only after reading back that ICS no longer shares it.
- **ICS follows the uplink.** While something is plugged into the private side, ICS shares the
  cable; after three minutes without the cable it shares the Wi-Fi; when the cable is back it
  returns with a single change. With nothing plugged in for ten minutes, ICS is switched off.
  Every change is verified by reading the state back, and retries are limited.
- **Optional Internet probe** (off by default, since 1.1.0). A cable can be up behind a router
  that has lost its Internet access. With `ProbeEnabled`, the service probes each uplink through
  its own interface; when the cable stops answering and the Wi-Fi answers (a phone hotspot, a
  second provider), it demotes the route metric of the cable so that Windows prefers the Wi-Fi,
  and ICS follows. When neither answers, nothing moves. `DESIGN.md`, section 6.8.
- **ICS never survives a reboot switched on.** ICS left enabled across a restart can leave the PC
  itself without Internet access: the service switches it off right after boot and lets the rules
  enable it again.
- **One writer.** Every change to ICS, to the Wi-Fi device and to the adapters happens on one
  thread. Manual commands and shutdown scripts ask the service through a named pipe (one JSON line
  per message) instead of touching ICS themselves, and get back what the service read after the
  change.
- **Shutdown scripts can hold ICS off.** A script that shuts the PC down asks the service to switch
  ICS off and keep it off (`shutdown-prepare`, then `shutdown-confirm`): the hold lasts while the
  connection stays open and, once confirmed, until Windows restarts.
  `tests/UplinkAutoSwitch.Ipc.Tests/ps/UplinkPipeClient.ps1` is a self-contained client of the pipe
  for Windows PowerShell 5.1.

[DESIGN.md](DESIGN.md) is the specification: rules, thresholds, the pipe protocol and the
invariants the tests check.

## Why

ICS is bound to one public connection: when that connection goes away, sharing just stops. The
usual answer is a script that drives `HNetCfg.HNetShare`, plus another one for the Wi-Fi, plus a
shutdown script, each run by a different task and none aware of the others. This service replaces
that with a single component that owns the state.

Two things here are hard to find examples of, and may be useful even if you never run the service:

- ICS driven through COM (`HNetCfg.HNetShare`) **from a LocalSystem service**: late binding on a
  dedicated STA thread, a time limit on every call, no second operation while an abandoned one is
  still alive (`src/UplinkAutoSwitch.Windows`, `IcsCom.fs`, `IcsOps.fs`, `IcsPort.fs`);
- uplink failover as a service whose engine never touches Windows directly: the rules are pure
  functions, the engine talks to an interface, and the tests run it on a simulated PC with a
  virtual clock and check the invariants on the whole trace (`src/UplinkAutoSwitch.Core`,
  `tests/UplinkAutoSwitch.Testing`).

## Build and test

Requires the .NET 10 SDK. PowerShell 7 and Windows PowerShell 5.1 are used by the script tests.

```powershell
dotnet build UplinkAutoSwitch.slnx -c Release --artifacts-path artifacts
dotnet test  UplinkAutoSwitch.slnx -c Release --no-build --artifacts-path artifacts
pwsh -NoProfile -File scripts\tests\Run-ScriptTests.ps1
artifacts\bin\UplinkAutoSwitch.E2E\release_win-x64\UplinkAutoSwitch.E2E.exe --scripts scripts --exe artifacts\bin\UplinkAutoSwitch\release_win-x64\UplinkAutoSwitch.exe
```

The tests change nothing on the PC: the engine runs on a simulated PC, the pipe tests use random
pipe names, and the real Windows calls are only ever used to read. Run them without elevation,
from a clone in a folder where your account has Full Control (anywhere under your user profile):
one test changes the owner of files below the build output, which a folder created under `C:\`
does not allow. The last command is the end-to-end run: the real engine and pipe server on a
simulated PC, driven by the real executable and scripts. It also drives a shutdown script when a
`Pre-Shutdown.ps1` is in the scripts folder; this repository does not ship one.

| Project | Content |
|---|---|
| `src/UplinkAutoSwitch.Core` | domain, pure rules (`Decide.fs`), engine, pipe protocol |
| `src/UplinkAutoSwitch.Ipc` | named pipe server (access list, identity of the client) and client |
| `src/UplinkAutoSwitch.Windows` | the real ports: ICS through COM, Plug and Play, adapters, WLAN, registry markers |
| `src/UplinkAutoSwitch` | the executable: configuration, service host, command line, `install` / `uninstall` / `check` |
| `tests/` | simulated PC and invariant checkers, tests of each project, and an end-to-end run |
| `scripts/` | `SetICS.ps1` and `UnsetICS.ps1` (manual commands, messages in Italian) and their tests |

## Install

1. Publish, without elevation:

   ```powershell
   dotnet publish src\UplinkAutoSwitch\UplinkAutoSwitch.fsproj -c Release -r win-x64 --self-contained false -o publish
   ```

2. From an elevated prompt, copy the content of `publish` into a folder of its own whose name
   starts with `UplinkAutoSwitch`, for example `C:\Program Files\UplinkAutoSwitch` (`install`
   replaces the permissions of everything in that folder). The .NET 10 runtime must be installed.
3. Copy `appsettings.sample.json` to `appsettings.json` next to the executable and set the five
   keys that describe your PC. They have no built-in value: without them the service does not
   start and `install` refuses.

   | Key | What to write |
   |---|---|
   | `UsbAdapter` | name of the wired uplink connection (any Ethernet connection, whatever the key is called) |
   | `WifiAdapter` | name of the Wi-Fi connection used as a reserve |
   | `PrivateAdapter` | name of the connection ICS serves, where the second router is plugged in |
   | `HomeSsid` | the home Wi-Fi network; a WLAN profile with this name must exist |
   | `WifiDeviceInstanceId` | Plug and Play instance id of the Wi-Fi device (`Get-PnpDevice -Class Net`) |

   The sample explains where to read each value and lists every other key with its default.
4. Check, without elevation (one `OK`, `WARNING` or `ERROR` line per topic; nothing is changed):

   ```powershell
   & 'C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe' check
   ```

5. From an elevated prompt, lock the folders, register the service and start it. `--allow-user`
   admits one account on the control pipe without elevation (`whoami /user` prints your SID):

   ```powershell
   & 'C:\Program Files\UplinkAutoSwitch\UplinkAutoSwitch.exe' install --allow-user <SID>
   ```

`UplinkAutoSwitch.exe status` says what the service knows; `ics on`, `ics off`, `ics auto`, `pause`
and `resume` need an elevated prompt; `uninstall` stops and removes the service and leaves files,
log and configuration. `--help` lists everything. The log is
`%ProgramData%\UplinkAutoSwitch\logs\UplinkAutoSwitch.log`.

## Limits and warnings

- **It runs as LocalSystem and changes the network configuration of the PC**: it enables and
  disables ICS, disables and enables the Wi-Fi device, restarts the private adapter. With the wrong
  names in `appsettings.json` it acts on the wrong connections. Read `DESIGN.md` first, and keep a
  way to reach the PC that does not depend on the connections it manages.
- **Tested on one PC**: Windows 11, one Wi-Fi card, one topology (cable and Wi-Fi to the same home
  router, ICS towards a second router). Nothing is known about other Windows versions, other
  drivers or other uses of ICS.
- **ICS is driven through COM** (`HNetCfg.HNetShare`), the interface behind `ncpa.cpl`. It is old,
  it is slow, and on its own it fails silently: that is why every change here is read back. Each
  change restarts the private adapter, so whatever is behind it loses its link for a few seconds.
- When the cable is really unplugged, what is behind ICS stays without Internet for about three
  minutes before ICS moves to the Wi-Fi. That is the price of not moving it at every short drop;
  `UplinkSwitchDelaySeconds` changes it.
- Windows disconnects a Wi-Fi network by itself while Ethernet is connected
  (`fMinimizeConnections`). On the PC this was written for that policy is turned off; with the
  default, Windows and the service may disagree during the minutes in which the Wi-Fi is kept as a
  reserve.
- The Internet probe only helps when the Wi-Fi is an **independent uplink** in another IPv4
  subnet. With cable and Wi-Fi in the same subnet (both behind one router) the service moves
  nothing: Windows does not keep a socket on one of two interfaces of the same network, so the
  probe could not tell them apart, and there is nothing better to move to. While the cable
  is demoted the service changes the IPv4 interface metric of the wired connection, in the active
  store only: it puts the automatic metric back when the cable answers again, at `pause`, when
  the service stops and when it starts, and a restart of Windows clears it anyway. A metric set
  by hand is left alone, and then the route cannot follow the probe. The probe is a TCP
  handshake to public addresses: a network that answers every connection itself (a captive
  portal) passes it.
- The tests prove the rules, the protocol and the command line. What only a real installation can
  show (COM from session 0, device and adapter actions, timing at boot and at shutdown) is listed
  in `DESIGN.md`, section 15.

## License

MIT: see [LICENSE](LICENSE).
