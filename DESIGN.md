# UplinkAutoSwitch — design

A Windows service in F# for a PC that shares its Internet connection with a second router: it
keeps the Wi-Fi as a reserve for the wired uplink and is **the only component that changes
ICS** (Internet Connection Sharing). It was written to replace a PowerShell controller run by
a scheduled task, called the "v2 controller" here. This document is the specification: code
and tests follow it, and where they differ the specification wins until it is corrected here.

Status: version 1.1.0, in use on one PC (the "development PC"). The Internet probe of §6.8 is
new in 1.1.0 and off by default.

Terms: **the cable** is the wired uplink (`UsbAdapter`); **the Wi-Fi** is the reserve uplink
(`WifiAdapter`); **the private side** is the connection ICS serves (`PrivateAdapter`), where
the WAN port of the **second router** is plugged in; **the shutdown script** is the script the
user shuts the PC down with, which talks to the service before shutting down (§8).

## 1. Goals

1. Keep the Wi-Fi behaviour of the v2 controller, already proven in use (§5).
2. Keep ICS aligned with two facts: whether the second router is connected to the private
   side, and which one is the home uplink (§6).
3. Guarantee two properties, proven by the tests:
   - **P1** — after the confirmation given to the shutdown script, ICS stays off until the PC
     shuts down.
   - **P2** — when the cable comes back, the Wi-Fi device is disabled only after verifying
     that ICS no longer shares the Wi-Fi.
4. Route the manual commands through the service too, and have them report the actual outcome.
5. Keep the experience of the shutdown script: same steps, same messages, same exit codes;
   ICS no longer needs the UAC prompt.

Out of scope: the topology, DNS (which stays with DnsAutoSwitch), tying the wired uplink to
one specific gateway, a fixed delay after boot. The last two remain ideas for field testing.

## 2. Architecture

One process, `UplinkAutoSwitch.exe`, the service `UplinkAutoSwitch` running as LocalSystem.

```
            shutdown script (PowerShell 5.1, not elevated)
            SetICS.ps1 / UnsetICS.ps1 / UplinkAutoSwitch.exe <command>
                              |
                    named pipe \\.\pipe\UplinkAutoSwitch   (JSON, one line per message)
                              |
   +--------------------------v---------------------------+
   |  PipeServer   (one connection = one session)         |
   |        |  queued requests                            |
   |  EngineRunner (ONE thread: a tick every 2 s +        |
   |                requests; ICS, PnP and Wi-Fi are      |
   |                changed here and only here)           |
   |        |                                             |
   |  IPorts: ICS (COM)  PnP  adapters  WLAN  markers  log|
   +------------------------------------------------------+
```

- **Single writer.** Every change to ICS, to the PnP device and to the Wi-Fi happens on the
  engine thread (`EngineRunner`). Client requests are queued and run between two ticks: a
  request always waits for the operation in progress to end. No locks, hold files or
  cross-confirmations are needed.
- **A core without Windows.** `UplinkAutoSwitch.Core` holds the domain, the pure rules
  (`Decide`), the engine and the protocol. It talks to the system only through the `IPorts`
  interface. The tests use a fake world with a virtual clock.
- **Windows ports** in `UplinkAutoSwitch.Windows` (§11).
- **Channel** in `UplinkAutoSwitch.Ipc`: server and client of the named pipe. The server hands
  every request to `IRequestHandler`, which `EngineRunner` implements.

Projects (solution `UplinkAutoSwitch.slnx`, common properties in `Directory.Build.props`:
`net10.0`, warnings treated as errors):

| Project | Content |
|---|---|
| `src/UplinkAutoSwitch.Core` | domain (`Domain.fs`), ports (`Ports.fs`), protocol and JSON codec (`Protocol.fs`), pure rules and attempt limit (`Decide.fs`), engine (`Engine.fs`), engine thread (`EngineRunner.fs`) |
| `src/UplinkAutoSwitch.Ipc` | pipe server with access list and identity of the client, client for the CLI |
| `src/UplinkAutoSwitch.Windows` | the real implementation of `IPorts` |
| `src/UplinkAutoSwitch` | executable: configuration, service host, CLI, `install` / `uninstall` / `check` |
| `tests/UplinkAutoSwitch.Testing` | fake world (`FakeWorld`), invariant checkers, settings of the tests (`TestSettings`) |
| `tests/UplinkAutoSwitch.Core.Tests` | rules, engine scenarios, invariants, protocol |
| `tests/UplinkAutoSwitch.Ipc.Tests` | real pipes with random names: identity, access list, sessions |
| `tests/UplinkAutoSwitch.Windows.Tests` | real ports, reads only, not elevated |
| `tests/UplinkAutoSwitch.App.Tests` | CLI, configuration, installation logic with stand-in commands |
| `tests/UplinkAutoSwitch.E2E` | engine + pipe on a simulated PC, to exercise the real executable and PowerShell scripts |
| `scripts/` | `SetICS.ps1`, `UnsetICS.ps1` and their tests |

The engine thread is never blocked indefinitely: every COM, WMI or `netsh` call has a time
limit (`OperationTimeoutSeconds`); when it expires the port returns an error.

## 3. Time

The engine uses one clock: the **seconds since Windows started** (`Environment.TickCount64`).
It is monotonic, unaffected by time changes or corrections of the system clock, and comparable
across restarts of the service within the same boot. The system time is used only for the
date in the log lines and to recognise a v2 controller that is still active (§10).

## 4. Names and thresholds (configurable)

The first five keys describe the PC and **have no built-in value**: the code holds the name
of no connection, network or device. They must be written in `appsettings.json` (§12). While
one of them is missing, or empty, the service does not start, `install` refuses and `check`
reports an error; the commands that talk to a service already running do not need them. Every
other key has the built-in value of the table.

| Key | Value | Meaning |
|---|---|---|
| `UsbAdapter` | none | name of the connection of the wired uplink |
| `WifiAdapter` | none | name of the Wi-Fi connection, the reserve uplink |
| `PrivateAdapter` | none | name of the connection of the ICS private side, towards the WAN port of the second router |
| `HomeSsid` | none | WLAN profile and SSID of the home network |
| `WifiDeviceInstanceId` | none | Plug and Play instance id of the Wi-Fi device |
| `TickSeconds` | 2 | period of the engine |
| `ConnectIntervalSeconds` | 15 | shortest interval between two WLAN connection requests |
| `EnableDelaySeconds` | 10 | how long the private side and the uplink must have been stable before ICS is enabled |
| `UplinkSwitchDelaySeconds` | 180 | how long the link of the cable must have been missing before ICS is shared from the Wi-Fi (§6.3, §6.7) |
| `WifiOffDelaySeconds` | 180 | how long the link of the cable must have been Up, without a break, before the Wi-Fi device is switched off; until then the Wi-Fi stays connected as a reserve (§5, §6.7) |
| `DisableDelaySeconds` | 600 | how long the private side must have been down before the switch-off |
| `DisableUplinkDelaySeconds` | 120 | how long the uplink must have been stable before the switch-off |
| `IcsReadIntervalSeconds` | 10 | how often the ICS state is read |
| `ActionSpacingSeconds` | 15 | pause after an ICS change that succeeded |
| `FailureSpacingSeconds` | 60 | pause after an ICS change that failed |
| `MaxAttempts` / `AttemptWindowSeconds` | 3 / 600 | activations per source within the window; for switch-offs, number of restarts of `PrivateAdapter` (§6.5) |
| `SettleClearSeconds` | 60 | wanted state kept this long = lasting success, the attempts are forgotten |
| `BootRepairUptimeSeconds` | 600 | a service started within this time from boot opens the repair of an ICS left on; a service that stayed inactive beyond this time gives the repair up (§6.6) |
| `BootRepairDelaySeconds` | 60 | the repair starts this long after the start of the service at the latest |
| `ConfirmedHoldSeconds` | 1800 | longest duration of the suspension after a shutdown is confirmed |
| `MarkerRetrySeconds` | 60 | for how long, when the service starts, a marker that cannot be read is read again before it counts as not set (§9.5) |
| `OperationTimeoutSeconds` | 20 | time limit of a COM, WMI or `netsh` call |
| `DisableIcsOnSystemShutdown` | false | when true, the service tries to switch ICS off when Windows shuts down (§9.4) |
| `LegacyLogPath` / `LegacyHeartbeatSeconds` / `LegacyCheckIntervalSeconds` | `C:\ProgramData\AutoWiFi.log` / 150 / 30 | detection of a v2 controller that is still active, and how often it is checked (§10) |
| `StateLogIntervalSeconds` / `IcsStateLogIntervalSeconds` | 60 / 600 | how often a state line that has not changed is repeated |
| `PipeName` | `UplinkAutoSwitch` | name of the pipe |
| `AllowedUserSids` | empty | users admitted on the pipe without elevation, in addition to the ones `install --allow-user` records in the command line of the service (§12) |
| `ProbeEnabled` | false | turns the Internet probe of §6.8 on |
| `ProbeTargets` | `1.1.1.1:443`, `8.8.8.8:443` | where the probe connects: IPv4 literals with a port, at least one while the probe is on |
| `ProbeIntervalSeconds` | 10 | time between two rounds of probes |
| `ProbeTimeoutSeconds` | 3 | time limit of a round; less than the interval |
| `ProbeFailCount` | 3 | failures in a row that make a verdict `Failing` |
| `ProbeRecoverCount` | 3 | passes in a row that make a verdict `Passing` |
| `DemotedMetric` | 9000 | interface metric of the cable while it is demoted (1000–9999) |

## 5. Wi-Fi: same behaviour as the v2 controller

Reference: the v2 controller. In the examples of log lines `Ethernet_Uplink`, `Wi-Fi 9` and
`Ethernet_Private` are the names the tests give to `UsbAdapter`, `WifiAdapter` and
`PrivateAdapter`. At every tick, in this order:

- **W1** — Wi-Fi device not present: state line
  `WAIT: Wi-Fi device is not physically present. Ethernet=<state>.` No action.
- **W2** — `UsbAdapter` Up:
  - device already disabled (problem 22): state line
    `STATE: Ethernet Up; Wi-Fi disabled (PnP 22).` A device that is already off is not
    switched on again just because the cable came back a moment ago;
  - the link of the cable has been Up for less than `WifiOffDelaySeconds` in a row: the Wi-Fi
    stays on and connected **as a reserve**, and the block behaves as in W3 (below). The time
    counts from the first tick that sees the link Up; an engine that has just started, or has
    just become active again after a pause or the passive state, counts from that moment.
    With the Wi-Fi connected to `HomeSsid` the state line is
    `STANDBY: Ethernet Up for less than 180 s; Wi-Fi kept as reserve; SSID=<ssid>.`
  - otherwise (cable Up for at least `WifiOffDelaySeconds`) the device is to be disabled, but
    only through **W2-P2**:
    1. ICS state (the cached one will do, §6.1). Read failed →
       `WAIT: Ethernet Up, but the ICS state is unknown (...); Wi-Fi left enabled.`
    2. the read **does not list** the Wi-Fi connection (§6.1): its role is unknown →
       `WAIT: Ethernet Up, but ICS does not list Wi-Fi 9 (role unknown); Wi-Fi left enabled.`
    3. the Wi-Fi is listed and is not a public side → step 5;
    4. the Wi-Fi is a public side:
       - if the ICS rules are about to **move** the sharing to the cable (private side Up, no
         suspension, no boot repair open, activation on the cable not at the limit of §6.5):
         the device stays on and waits for the move, which is a single change (§6.3). Line
         `WAIT: Ethernet Up; ICS still shares Wi-Fi 9 and moves to Ethernet_Uplink as soon as it is stable; Wi-Fi left enabled.`
         During this wait the SSID is observed: if the Wi-Fi is on a foreign network, rule 1
         of §6.3 applies;
       - otherwise a verified switch-off of ICS (goal `Release`, §6.5), then step 5; if the
         switch-off fails or is not allowed yet,
         `WAIT: Ethernet Up, but ICS still shares Wi-Fi 9; Wi-Fi left enabled.`
    5. **right before** disabling, a **fresh** read that succeeds must list the Wi-Fi and
       show that it is not a public side; only then, with no other action in between,
       `DisableWifiDevice` and `ACTION: Ethernet Up; disabled Wi-Fi hardware.` If the fresh
       read does not confirm it, the `WAIT` line of the corresponding case applies.
  - the time of the last connection request is cleared.
- **W3** — `UsbAdapter` not Up, or Up for less than `WifiOffDelaySeconds` (reserve):
  1. device disabled (22) → `EnableWifiDevice`,
     `ACTION: Ethernet=<state>; enabled Wi-Fi hardware from PnP 22 (adapter Status was <state>).`
     and the time of the last request is cleared;
     otherwise, adapter administratively disabled → `EnableAdapter`,
     `ACTION: enabled administratively disabled Wi-Fi adapter.`
  2. WLAN AutoConfig service not running → it is started, `ACTION: started WLAN AutoConfig service.`
  3. the adapter is read again; absent or disabled → `WAIT: Wi-Fi driver starting; adapter=<state>.`
  4. adapter Up and SSID equal to `HomeSsid` → `CONNECTED: SSID=<ssid>; Ethernet=<state>; Wi-Fi=Up.`
     The Wi-Fi counts as an uplink. With the cable Up the line is `STANDBY` (see W2) and the
     uplink stays the cable (§6.2).
  5. otherwise: if the adapter is Up with another SSID that is not empty, the Wi-Fi is on a
     **foreign network** (§6.3). If at least `ConnectIntervalSeconds` have passed since the
     last request: `netsh wlan connect`, `CONNECT REQUEST: profile=<profile>; exit=<n>; <text>` and
     `WAIT: connecting to <profile>; current SSID=<ssid>; adapter=<state>.`
- An action that fails in W3 (switching the device or the adapter on, starting the WLAN
  service) gives `ERROR: <what> failed: <message>` and ends the Wi-Fi block for that tick, as
  in v2: at most one Wi-Fi state line per tick.
- An unexpected error in this block gives `ERROR: <message>` and does not stop the ICS block,
  which in that tick takes the Wi-Fi as not connected.

Intended differences from v2:

- when the cable comes back the Wi-Fi device is **not** switched off at once: it stays
  connected as a reserve until the link of the cable has been Up for `WifiOffDelaySeconds` in
  a row (v2 switched it off at the first cycle). The link drops in bursts (§6.7): switching
  it off at every return meant switching it on from scratch at the next drop;
- when the device is then to be switched off, the disabling goes through W2-P2 (in v2 it was
  immediate): when ICS shares the Wi-Fi and is about to be moved to the cable, the device
  stays on for the seconds the move takes; when ICS does not list the Wi-Fi connection (driver
  starting, or a device with a problem other than 22) the device is **not** disabled until
  its role can be read. v2 disabled it anyway, and that off/on cycle was its implicit recovery
  of a stuck driver;
- the state of an adapter is printed as one of four: adapter absent → `Not Present`, `Up`,
  `Disabled` (administratively disabled), every other case → `Disconnected`. v2 printed the
  text of `Get-NetAdapter`, which is empty for an absent adapter;
- a PnP state that cannot be read is an `ERROR` line, not "not present";
- the SSID is compared exactly, case included (in v2 PowerShell ignored case): two networks
  that differ by one capital letter are different networks;
- the SSID is read from `netsh wlan show interfaces` with the expressions of v2, but an empty
  `SSID :` line gives an empty SSID (the expression of v2 captured the following line);
- separate state lines per channel (Wi-Fi, ICS, limit, general) and a log of its own for the
  service (§12): the log of v2 stays with the v2 controller.

"Connected" means an observed SSID: the outcome of the connect command does not count.

## 6. ICS

### 6.1 Observed state

`IcsState = { Public: names; Private: names; Listed: names }`, limited to the three
connections. `Listed` says which of the three the read found in the list of Windows and
examined; it always contains the names of `Public` and `Private`. The read goes through COM
and **fails** if `PrivateAdapter` is not among the listed connections, as well as for any COM
error; the engine also treats as failed a successful read that does not list
`PrivateAdapter`. The two public sides may be missing from the list without an error, but **a
connection that is not listed has an unknown role**, not "not shared": the engine deduces
nothing from it (W2-P2, §5) and marks it in the state lines with `not-listed=[...]`.

The state is read again every `IcsReadIntervalSeconds`, after every change and before every
action. A read that fails is logged (`ICS READ ERROR: ...`) and tried again at the next tick:
**it uses up no attempt and blocks nothing**.

### 6.2 Uplink

- `UsbAdapter` Up → uplink = cable;
- otherwise Wi-Fi Up on `HomeSsid` (W3.4) → uplink = Wi-Fi;
- otherwise none.

The uplink is **stable** from the moment it also has an IPv4 gateway, without breaks and
without changes of name. For the cable the current rule holds: an IPv4 gateway is enough.
Whether the Internet answers behind that gateway is not looked at, unless the optional probe
of §6.8 is on: it changes what "the cable is Up" means in this section and in §5.

The engine also remembers **for how long the link of the cable has been missing** (zero
while it is Up). An engine that has just started, or has just become active again after a
pause or the passive state, does not know and assumes "since now": it is the choice that
moves ICS the least.

### 6.3 Decision rules (pure function `Decide.ics`)

In order:

1. **Foreign network.** The public side is the Wi-Fi and the Wi-Fi is on an observed SSID
   other than the home one → `Disable` (goal `Revoke`), also during a suspension and also
   with the boot repair open (§6.6). It starts at the first tick the spacing of §6.5 allows:
   at most `ActionSpacingSeconds` after a change that succeeded, `FailureSpacingSeconds`
   after one that failed. Sharing the Wi-Fi of the second router back to that router makes a
   loop. An empty SSID or a missing gateway do **not** switch anything off.
2. **Suspension** (a shutdown in progress §8, or a manual `ics off` §9): no activations.
   If ICS turns out to be on → `Disable` (goal `Enforce`).
3. **Private side Up:**
   - ICS already shares the current uplink towards `PrivateAdapter` → nothing (`in sync`,
     wanted state);
   - private side Up for less than `EnableDelaySeconds` → wait;
   - no uplink stable for `EnableDelaySeconds` → wait;
   - the uplink is the Wi-Fi and the link of the cable has been missing for less than
     `UplinkSwitchDelaySeconds` → wait: ICS goes to the Wi-Fi only when the cable has really
     been missing for a while (§6.7);
   - otherwise → `Enable <uplink>`. Towards the cable there is no other wait: as soon as the
     cable has been stable for `EnableDelaySeconds` ICS goes back to it, with a single change
     even when the public side was the Wi-Fi.
4. **Private side down:**
   - ICS off → nothing (wanted state);
   - down for less than `DisableDelaySeconds` → wait;
   - uplink not stable for `DisableUplinkDelaySeconds` → wait;
   - otherwise → `Disable`.

Before carrying out an action decided on a cached state, the engine reads the state again and
decides again.

### 6.4 Verified changes

- **Verified activation** (`Enable <source>`): it switches off the existing sharing on the
  three connections, enables the source as public and `PrivateAdapter` as private, **reads
  the state back** and requires exactly those roles; then it restarts `PrivateAdapter` (as
  SetICS/UnsetICS used to do). If what is read back does not match, the operation has failed.
- **Verified switch-off** (`Disable`): it switches the sharing off, **reads back** and
  requires that none of the listed connections shares; if it changed something it restarts
  `PrivateAdapter` (except for the limit of §6.5). The restart only follows a verified
  switch-off.
- A restart of the adapter that fails after a verified change is a warning, not a failure: it
  goes to the log and, if the change was asked for by a client, to the `warnings` field of
  the answer (§7).

### 6.5 Spacing and attempt limit

Every change the engine decides has a **goal**: `Enable:<source>`, `Disable`, `Revoke`,
`Release`, `Repair`, `Enforce`.

- **Spacing.** Between two changes at least `ActionSpacingSeconds` pass (after a success) or
  `FailureSpacingSeconds` (after a failure). It applies to every goal.
- **Activations** (`Enable:<source>`): at most `MaxAttempts` in `AttemptWindowSeconds` per
  source, whether they succeeded or failed. Beyond that, the line
  `ICS LIMIT: 'Enable:<source>' tried 3 times in 600 s without lasting success; waiting.`
  and a wait. It is the limit that prevents a loop of adapter restarts when an activation
  does not last.
- **Switch-offs** (every other goal): no limit on their number. An ICS that must stay off is
  switched off: a switch-off that fails restarts nothing and is tried again after
  `FailureSpacingSeconds`; one that succeeds leaves nothing to switch off, unless someone
  enables ICS again. The limit applies to the **restart of `PrivateAdapter`** that follows the
  switch-off: beyond `MaxAttempts` switch-offs for the same goal in `AttemptWindowSeconds`,
  the switch-off happens without the restart, with the line
  `ICS LIMIT: '<goal>' ran <n> times in 600 s: ICS is switched off again, Ethernet_Private is not restarted.`
- The counts are forgotten only when the wanted state (`in sync`, ICS off with the private
  side down, or ICS off during a suspension) has lasted for `SettleClearSeconds` in a row.
  One good sample is not enough: an activation that does not last does not produce a loop of
  adapter restarts.
- The changes a client asks for (§8, §9) do not go through spacing and limit: they are
  explicit requests.

### 6.6 Boot repair

ICS left on across a restart can leave the PC without Internet access (seen on the
development PC).

Two volatile markers (§9.5) track it: `BootHandled` (the repair of this boot is closed: done,
or not needed) and `BootPending` (the decision is still open).

- When the service starts: `BootHandled` present → `NotNeeded`. Otherwise, if the uptime is
  below `BootRepairUptimeSeconds` **or** `BootPending` is present → `Unknown`, and the
  service writes `BootPending`. Otherwise `NotNeeded`: a service started for the first time
  long after boot (an installation) does not touch an ICS that works.
- `Unknown` is settled at the **first ICS read that succeeds**, not at the start: ICS off →
  closed; ICS on → `Pending`.
- `Pending`: as soon as the uplink has been stable for `EnableDelaySeconds`, or
  `BootRepairDelaySeconds` after the start of the service, or at once if there is a
  suspension or if the public side is the Wi-Fi on a foreign network: a fresh read, then a
  verified switch-off (goal `Repair`). Only **after the verification** is the repair closed.
  If the switch-off fails it stays `Pending` and is tried again after
  `FailureSpacingSeconds`, with no limit on the number (§6.5). While it is `Pending` the
  other ICS rules do not run.
- Any successful read that shows ICS off closes the repair, also from `Pending`: there is
  nothing left to repair. A verified switch-off asked for by a client and a successful
  `ics-on` close it too.
- **Closing** = state `NotNeeded`, `BootHandled` written, `BootPending` removed.
- Restart of the service within the same boot: with `BootHandled` the repair is not repeated;
  with `BootPending` and without `BootHandled` it is resumed, at any uptime.
- If the service stays passive (§10) or paused until more than `BootRepairUptimeSeconds`
  after boot, the repair still open is given up (closed): a boot the service did not handle
  must not be "repaired" hours later, when ICS has been put right by hand.
- The markers are volatile (§9.5): they disappear when Windows restarts. A `BootHandled` or a
  `BootPending` that cannot be read counts as not set.

### 6.7 Short drops of the cable

From the real log of the v2 controller on the development PC, over three weeks: the link of
the cable drops **in bursts**. 108 drops, nearly all of 9–23 seconds and six between 65 and
196 seconds; between one drop and the next the link often comes back for a few seconds (47 of
the 102 intervals last less than 15 seconds). Moving ICS at every drop would mean
reconfiguring it, and restarting `PrivateAdapter`, several times a minute.

That is why the two directions have different thresholds:

- **towards the Wi-Fi** ICS moves (or is enabled) only when the link of the cable has been
  missing for `UplinkSwitchDelaySeconds` (180 seconds). A shorter drop does not touch ICS:
  when the cable is back the state is already the wanted one. The price: when the cable is
  really unplugged, the second router stays without Internet access for about three minutes
  before it goes to the Wi-Fi. This also holds right after the service starts: in the first
  180 seconds ICS is not enabled on the Wi-Fi.
- **towards the cable** ICS goes back as soon as the cable has been stable for
  `EnableDelaySeconds` (10 seconds), with **one** change: the activation on the cable removes
  the sharing from the Wi-Fi by itself. Meanwhile the Wi-Fi device stays on (W2-P2, §5): if
  the link drops again before the 10 seconds the sharing from the Wi-Fi is still there, and
  nothing has happened.

A long interruption therefore costs two reconfigurations in all, there and back, however many
times the link bounces in between. The threshold is configuration: lowering it shortens the
wait of the second router when the cable is really missing and makes useless moves more
likely.

The Wi-Fi device follows the same idea (§5): it is switched on as soon as the cable drops and
is switched off only when the link of the cable has been Up for `WifiOffDelaySeconds` (180
seconds) without a break. Inside a burst it therefore stays connected all the time: from the
second drop on the PC goes to the Wi-Fi at once, and when the cable is back what was using
the Wi-Fi is not cut off straight away. With a stable cable the Wi-Fi is off, as with v2: the
first drop after a quiet period still costs the seconds the device takes to come on, and it
shows.

In the 180 seconds with cable and Wi-Fi both active it is Windows that picks the route, by
the automatic metric: 20 for the cable at 2.5 Gbps (read on the development PC), 25 at
1 Gbps, 35 at 100 Mbps; for the Wi-Fi, according to the table of Windows, 30 between 500 Mbps
and 2 Gbps. From the event log of the same PC, over three weeks, the link of the cable came
up 297 times at 2.5 Gbps, 24 at 1 Gbps and 4 at 100 Mbps: so the cable is preferred, except
for the rare return at 100 Mbps. The Windows policy that disconnects the Wi-Fi while the
cable is there is turned off on that PC (`fMinimizeConnections=0`): the reserve stays
connected.

### 6.8 Internet probe (optional)

Since version 1.1.0. With `ProbeEnabled=false`, the built-in value, nothing of this section
happens and the service behaves exactly as the rest of this document says: no probe is sent
and no metric is read or changed (I12).

**The gap.** §6.2 takes the cable as working when its link is Up and it has an IPv4 gateway.
A cable that is up behind a router that has lost Internet access still counts as good: ICS
stays on it and the Wi-Fi reserve is switched off. When the cable and the Wi-Fi reach the
Internet through the same router there is nothing better to move to. When the Wi-Fi is an
**independent uplink** (a phone hotspot, a second provider) there is: this section is for
that case.

#### Probe

- A probe is a TCP connection to each of `ProbeTargets` (IPv4 literals `address:port`), sent
  **through one connection only**: the socket is tied to that interface (`IP_UNICAST_IF`), so
  the result is about that uplink, whatever route Windows prefers at the moment. The targets
  are tried together: the probe **passes** as soon as one handshake completes and **fails**
  when none does within `ProbeTimeoutSeconds`.
- Names are not accepted as targets: resolving a name is not tied to an interface.
- A probe that could not be sent (no usable interface behind the name, the option refused) is
  neither a pass nor a failure: `PROBE ERROR: <connection>: <message>`, and no count changes.
- IPv4 only, as the gateway rule of §6.2. A completed handshake is not proof of what is
  behind it: a network that answers every connection itself (a captive portal) passes.
- The probes of one round run together in one call of the port, which lasts at most
  `ProbeTimeoutSeconds`: that is the longest the engine thread waits, and only while
  something does not answer (a pass returns in milliseconds).

Measured on the development PC: with the option set to the connected cable the handshake to
a public address completed in about 10 ms; set to a connection whose link was down it failed
at once with "network unreachable" instead of leaving through the working one; on an
interface whose device is disabled the option itself is refused.

**One case in which the option does not hold: ICS sharing a demoted cable.** While the cable
is the public side of ICS and its metric is the demoted one (below), what is sent through the
cable leaves by the route Windows prefers, the Wi-Fi, whatever interface the socket asks for.
Measured on the development PC, 100 connections tied to the cable each time, counting the
packets each adapter sent (cable and Wi-Fi in the same subnet):

| ICS | Metric of the cable | Packets sent by the cable | by the Wi-Fi |
|---|---|---|---|
| off | automatic | 409 | 0 |
| off | 9000 | 406 | 3 |
| cable is the public side | automatic | 419 | 0 |
| cable is the public side | 9000 | 0 | 509 |

With ICS off the option holds, in the same subnet too, as the documentation of Windows says.
With ICS on the demoted cable it does not: in the same subnet the Wi-Fi answered for the
cable, which looked good again, and the first version of this section made the metric go up
and down every 100 seconds; with the Wi-Fi in another subnet (a phone hotspot) the
connections tied to the cable got no answer until ICS had moved to the Wi-Fi, and were sent
through the cable again from then on. The rule that follows from it is in *Verdict*: a
demoted cable is not probed while ICS still shares it.

#### Verdict

Each uplink has a verdict: `Unknown`, `Passing` or `Failing`.

- Every `ProbeIntervalSeconds` the engine probes the cable, while its link is Up and it has a
  gateway, **except while the cable is demoted and ICS still shares it** (or the ICS state is
  not known): the answer would not be about the cable (above). It is probed again when ICS
  has left it or is off, which is how a cable comes back. It also probes the Wi-Fi, while it is Up on `HomeSsid` with a gateway **and** the verdict of
  the cable is `Failing`: only then does the answer matter (see *Uplink* below).
- `ProbeFailCount` failures in a row → `Failing`. `ProbeRecoverCount` passes in a row →
  `Passing`. One failed probe changes nothing. "In a row" is about the probes that were
  sent: a round in which a connection could not be probed does not break the count.
- An engine that has just started, one that is paused, and one that has just become active
  again after a pause or the passive state, knows nothing: both verdicts are `Unknown`.
- The verdict of the cable **survives a drop of the link**: a cable that was `Failing` is
  still `Failing` when the link comes back, and leaves that state only by passing
  `ProbeRecoverCount` probes. The link drops in bursts (§6.7): a verdict forgotten at every
  drop would take everything back to a cable that does not work.
- The verdict of the Wi-Fi goes back to `Unknown` whenever the Wi-Fi is not Up on
  `HomeSsid`, and whenever the verdict of the cable is not `Failing`: after a reconnection,
  and for every new failure of the cable, it has to prove itself again.

Log, when a verdict changes:
`PROBE: Ethernet_Uplink failing: 3 probes in a row without an answer.` and
`PROBE: Ethernet_Uplink passing: 3 probes in a row answered.`

#### What changes in the rules

**The cable is good** when its link is Up and its verdict is not `Failing`. With the probe
on, §5 and §6 read "the cable is good" where they say "`UsbAdapter` Up" or "the link of the
cable is Up":

- **Wi-Fi (§5).** W2 applies while the cable is good, W3 otherwise. A cable that is Up but
  `Failing` therefore gets the Wi-Fi switched on and connected as a reserve, which is also
  what allows probing it, and `WifiOffDelaySeconds` counts the time the cable has been good
  without a break. State line of W3.4 in that case:
  `STANDBY: Ethernet Up but failing the Internet probe; Wi-Fi kept as reserve; SSID=<ssid>.`
- **Time without the cable (§6.2, §6.7).** "For how long the link of the cable has been
  missing" becomes "since when the cable was last good". `UplinkSwitchDelaySeconds` so also
  separates the last good moment of the cable from the move of ICS to the Wi-Fi.
- **Uplink (§6.2):**
  - cable good → the cable;
  - cable Up but `Failing` → the Wi-Fi, **only if** it is Up on `HomeSsid`, its verdict is
    `Passing` and the cable is demoted (below); otherwise still the cable. The Wi-Fi never
    takes the place of a cable that is Up without evidence that it works better: when neither
    works, nothing moves;
  - cable not Up → as today: the Wi-Fi if it is Up on `HomeSsid`, whatever its verdict (there
    is no alternative), otherwise none.
- **`ics-on` (§9.1)** takes as its source the uplink of this list, verdicts included.

Everything else (stability, the delays, verified changes, spacing and limits, W2-P2, the
suspensions, the boot repair) is unchanged and applies to the uplink chosen this way.

From the moment the Internet access of the cable is lost, with the built-in values: after
about 30 seconds the cable is `Failing` and the Wi-Fi is switched on; once the Wi-Fi is
connected and has passed three probes (about a minute more) the PC itself goes to the
reserve; ICS follows 180 seconds after the last good moment of the cable, about three and a
half minutes in all. When the cable answers again: 30 seconds to `Passing`, ICS back after
`EnableDelaySeconds`, the Wi-Fi off after `WifiOffDelaySeconds`.

#### Route preference

ICS serves the second router only through the connection Windows routes to (§6.7, §15), and
Windows prefers the cable while its link is Up: metric 20–25 against 30 or more for the
Wi-Fi. A cable that is Up and does not work would keep the default route, for the PC and for
what ICS forwards: moving ICS alone would change nothing.

**Not in the same network.** When the cable and the Wi-Fi have IPv4 addresses in the same
subnet the cable is never demoted: the Wi-Fi is not an independent uplink there, and behind
one router there is nothing better to move to. The Wi-Fi stays on as a reserve, and the line
is
`ROUTE: Ethernet_Uplink and Wi-Fi 9 are on the same IPv4 network: the Wi-Fi is not an independent uplink, nothing moves.`
A subnet that cannot be read counts as the same.

Otherwise, when the link of the cable is Up, its verdict is `Failing` and the Wi-Fi is Up on
`HomeSsid` with the verdict `Passing`, the engine **demotes the cable**: it sets the IPv4
interface metric of `UsbAdapter` to `DemotedMetric`, in the active store only (the setting
does not survive a restart of Windows), and reads it back. Only a demotion that was read
back makes the Wi-Fi the uplink: if the change fails, nothing else moves, and it is tried
again after `FailureSpacingSeconds`. A metric that already is `DemotedMetric` while the marker
(below) is written is a change of the service that could not be read back: it is taken over
as it is. The on-link routes of the cable stay, so the local
network behind it is still reached through it. The probe of the cable is tied to its
interface and does not depend on the metric.

Only an automatic metric is demoted. A metric set by hand is somebody's choice: the engine
leaves it alone, logs
`ROUTE: Ethernet_Uplink has a metric set by hand; the route cannot follow the probe.` and
moves nothing. The volatile marker `CableDemoted` (§9.5), written before the change, says
that the demotion is the service's own: the number alone proves nothing, and a cable somebody
set to `DemotedMetric` by hand is a metric set by hand. `DemotedMetric` must be well above
what Windows gives by itself (1000–9999): a lower one would leave the cable preferred.

The demotion is **kept across a drop of the link**: the link drops in bursts (§6.7), and a
cable that comes back still `Failing` must not have the route for the seconds a new demotion
would take. The cable goes back to the automatic metric:

- when the cable is good again. ICS follows after `EnableDelaySeconds`, as it does when the
  link of the cable comes back (§6.7);
- when the Wi-Fi is no longer Up on `HomeSsid`, or its verdict is `Failing`: the reserve is
  not better any more;
- when the engine stops watching: `pause`, the passive state, an ordinary stop of the
  service. It is the one thing an engine does when it stops acting. The stop is final: after
  it no tick acts, so a tick that was already due cannot demote the cable again. At the
  shutdown of Windows nothing is done, the active store ends with it;
- when an engine starts and finds `CableDemoted`: a demotion left by a process that died is
  undone first, and decided again on new evidence. A marker that cannot be read is not "not
  set": it is read again at every tick until it can be.

The marker is read only with the probe on. A service that died with the cable demoted and is
started again with `ProbeEnabled=false` does not touch the metric (I12): the demotion stays
until the probe is turned on again or Windows restarts.

Log: `ROUTE ACTION: demoted Ethernet_Uplink to metric 9000.`,
`ROUTE ACTION: restored the automatic metric of Ethernet_Uplink.`, `ROUTE ERROR: ...`.

#### Keys, status, ports

The keys are in §4, the ports in §11. `status` gains `probe` (`off`, `on`), `cableProbe` and
`wifiProbe` (`unknown`, `passing`, `failing`) and `cableDemoted`. The fields are added to the
answer: a client that does not know them is not affected. The fake world of the tests has
the Internet access of each uplink, apart from link and gateway, and the metric of the cable.

## 7. Control channel

Named pipe `\\.\pipe\UplinkAutoSwitch`, JSON messages in UTF-8, one line each, without a BOM.

- **Who may connect:** LocalSystem (full control), Administrators and the users listed in
  `AllowedUserSids` (read and write). Nobody else. Local clients only: a connection that
  comes from the network (`\\computer\pipe\UplinkAutoSwitch`, also through `\\localhost`) is
  refused before it becomes a session.
- **Identity:** the server reads the SID and the elevation state of the client after it has
  received the first line, and keeps them for the connection. If it cannot identify the
  client it answers `unauthorized` and closes. Clients connect with the impersonation level
  *Identification*: the server can identify the client but cannot act in its name.
- **Authorisation** (in the engine):

  | Command | Who |
  |---|---|
  | `status`, `shutdown-prepare`, `shutdown-confirm`, `shutdown-cancel` | anyone admitted on the pipe |
  | `ics-on`, `ics-off`, `ics-auto`, `pause`, `resume` | elevated administrator or LocalSystem |

- **Session:** one connection is one session. A read that is always pending lets the server
  notice within milliseconds that the client closed or died; the end of the session is
  reported to the engine. The notice arrives once per session and only after the last request
  of that connection has been completed: after the notice the engine receives no more
  requests with that number, and the number is not used again while the service is running.
- **Messages:** request `{"v":1,"id":<n>,"cmd":"..."}`. `v`, when present, must be 1. The
  `id` is optional: it is a 32-bit integer and is repeated in the answer, so that a client
  that gave up a wait does not take a late answer for the next one; an `id` that cannot be
  repeated as it is makes the request a `bad-request`.
  Answer
  `{"v":1,"id":<n>,"ok":bool,"code":"...","message":"...","ics":{"public":[..],"private":[..],"listed":[..]},"changed":[..],"warnings":[..],"status":{...}}`.
  `ics` carries the roles the service read for that request, also in an error answer when
  there was a read; `listed` appears only when it lists connections beyond the ones with a
  role. `warnings` appears only when it is not empty: the request did what it had to, but
  something on the side did not (a setting not saved in its marker, §9.5; the restart of
  `PrivateAdapter` failed, §6.4).
  Codes: `ok`, `unauthorized`, `bad-request`, `ics-unknown`, `ics-failed`, `hold-active`,
  `no-uplink`, `not-prepared`, `internal`.
- **`status`** changes nothing, but reads again: the ICS state at most once every
  `IcsReadIntervalSeconds` (also when the read fails) and, while the engine is inactive
  (passive, paused, starting), the state of the adapters. It always answers `ok`: a failed
  ICS read shows as `icsKnown=false` and `icsError`. `status.mode` is `auto`, `manual-off`,
  `paused`, `passive` or `starting` (§9.5).
- **Limits:** lines of at most 65,536 characters, at most 16 requests waiting per connection,
  a maximum number of simultaneous connections, the first request within a time limit. A line
  that is not valid gets `bad-request` and the connection stays usable.
- **Name already taken.** The server creates the first instance of the pipe exclusively: if
  another process has already created a pipe with that name, the service logs it as an error
  and serves no requests. With the *Identification* level a fake server cannot act with the
  rights of whoever connects anyway. The CLI also checks that the process at the other end is
  the one of the registered service.

## 8. Shutdown (shutdown script)

### 8.1 Protocol

1. `shutdown-prepare` — the engine, on its thread:
   adds the session to the **suspension** (no activation from here on), reads the state, if
   ICS is on carries out the verified switch-off, answers `ok` only with ICS verified off.
   Error (`ics-unknown`, `ics-failed`) → the client cancels.
2. The suspension lasts **while the connection stays open**: no expiry. If the shutdown
   script ends, is cancelled or its window is closed, the connection drops and the suspension
   ends at once.
3. `shutdown-confirm` (at Enter) — a new fresh read; if ICS is on, a new verified switch-off;
   then the engine records the confirmation in a volatile marker with the time (seconds of
   uptime). It answers `ok` only if ICS is verified off **and** the marker is written. Only
   then does the shutdown script exit with `73`.
4. After the confirmation the suspension no longer depends on the connection: it holds until
   Windows restarts, or for `ConfirmedHoldSeconds` if the shutdown does not happen, or until
   a `shutdown-cancel` that withdraws it (point 5). Closing the connection alone never
   withdraws it: the script closes right after the answer.
5. `shutdown-cancel` — removes the session. It also withdraws the confirmation in two cases:
   with `"confirmed":true` (the CLI uses it to release a confirmation that stayed active);
   or, without it, when it is sent by **the connection that confirmed**, no other connection
   has confirmed and the confirmation was not inherited from a restart of the service. The
   second case is for when the shutdown script has stopped waiting for the answer to the
   confirmation (§8.3): the confirmation recorded late is withdrawn by the cancel of the same
   script. A cancel that changes nothing still answers `ok`, and the message says what still
   keeps ICS off.

### 8.2 Why P1 holds

- The engine is the only one that writes ICS, and during a shutdown hold rule 2 of §6.3
  forbids every automatic activation; a manual `ics-on` is refused too, with `hold-active`.
- `shutdown-prepare` and `shutdown-confirm` run on the engine thread: when they answer, no
  change is in progress and none can start.
- If someone else enables ICS again (from `ncpa.cpl`, for example), the engine switches it
  off again (`Enforce`), and `shutdown-confirm` reads again before answering anyway.
- The confirmation survives a restart of the service: the marker is in the registry, and the
  new process starts already suspended. If the marker cannot be read at the start, the engine
  does not act and refuses `ics-on` until it manages to read it, for at most
  `MarkerRetrySeconds` (§9.5).
- Two shutdown scripts at once: two sessions. The cancel of one does not touch the other, and
  one confirmation is enough by itself.
- A wait of more than 30 minutes at the final pause: the suspension does not expire while the
  connection is open; at Enter `shutdown-confirm` verifies again anyway.
- Restart of the service during the pause: the connection drops. At Enter the shutdown script
  connects again, repeats `shutdown-prepare` and then `shutdown-confirm`.
- A COM call that timed out may still complete later. While that thread is alive the port
  refuses every other ICS operation, so `shutdown-prepare` and `shutdown-confirm` answer with
  an error and the shutdown script cancels.

### 8.3 The shutdown script

Whoever shuts the PC down with a script has the service switch ICS off before anything else,
and shuts Windows down only after the confirmation. The script of the development PC
(`Pre-Shutdown.ps1`: it does other things too, and is not part of this repository) existed
before the service and keeps the steps, messages, colours and exit codes it had then. Its ICS
part is the reference behaviour for any such script:

- it contains no COM code for ICS and does not ask for the UAC prompt for ICS;
- ICS step: `status` to tell the user the current state, then `shutdown-prepare`; a green
  line `[ICS] OK ...` only after the answer `ok` (off state observed by the service);
- ICS not off or state unknown → red message and exit `2`, **before** any other step of the
  shutdown;
- at Enter: `shutdown-confirm`; only with `ok` it exits with `73`, otherwise red message and
  `2`;
- exit without confirmation (Esc, Ctrl+C, the error of another step): the connection is
  closed and the service resumes managing ICS; the message of the error says so;
- `-DryRun`: `status` only, no suspension, no change;
- service not installed → it reads the state through WMI, read-only: ICS off → it goes on
  (nobody can enable it again); ICS on → it cancels and says how to switch it off by hand;
- service installed but not reachable, or not answering within 90 seconds (a verified change
  may cost up to four calls of `OperationTimeoutSeconds` each) → it cancels with a clear
  message; the cancel the script sends while it closes also withdraws a confirmation the
  service might record late (§8.1, point 5).

## 9. Manual commands and other events

### 9.1 `ics-on` (`SetICS.ps1`)

Refused during a shutdown hold. Source: the cable if Up, otherwise the Wi-Fi only if Up on
`HomeSsid`, otherwise the error `no-uplink`. Verified activation; it clears `ics off`; it
restarts the count of the private side being down, so that with the second router unplugged
`DisableDelaySeconds` remain before the automatic switch-off. The answer carries the roles
read.

### 9.2 `ics-off` (`UnsetICS.ps1`)

Verified switch-off, then a **manual suspension** (manual off): ICS stays off until
`ics-auto` or `ics-on` arrives, or until Windows restarts. If the marker cannot be written
the answer stays `ok`, because ICS is verified off and the suspension is in force, but it
carries a warning in `warnings` (§9.5).

### 9.3 `pause` / `resume`

While paused the engine does nothing, neither Wi-Fi nor ICS; it keeps serving the requests,
the shutdown ones included. It lasts until `resume` or until Windows restarts. For the marker
the rule of §9.2 applies.

### 9.4 Windows shutting down without the shutdown script

Measured on the development PC: the shutdown notice reaches the service 7–8 seconds after
`shutdown.exe` and Windows closes 3–7 seconds later. A COM call interrupted in that window
could leave ICS half configured. That is why, by default, when Windows shuts down the service
**does not touch ICS**: it logs the state and ends. If ICS stays on, the boot repair sees to
it at the next boot (§6.6).
With `DisableIcsOnSystemShutdown=true` the service tries a switch-off instead, with no
guarantee.
In both cases, from the shutdown notice on the engine starts nothing more: the ticks do not
act; the requests are still served.
An ordinary stop of the service alone always leaves ICS as it is.

### 9.5 Volatile markers

Volatile registry key `HKLM\SOFTWARE\UplinkAutoSwitch\Volatile`: it disappears when Windows
restarts, and only SYSTEM and administrators write it. Values: `BootHandled`, `BootPending`,
`ShutdownConfirmedAt`, `ManualOff`, `Paused`, `CableDemoted` (§6.8). The key must be created
by the service only: a
non-volatile key created earlier with the same name would survive the restart.

When a marker **cannot be written or removed**:

- the state in memory holds anyway; the answer to the client stays `ok` with a warning in
  `warnings`; the service tries again at every tick until it succeeds, always with the last
  wanted value (an `ics auto` after an `ics off` that was not saved cancels the write that
  was due). Until then a restart of the service would lose the setting;
- `shutdown-confirm` is the exception: without the marker written the confirmation **does not
  count** and the answer is `internal` (§8.1). It is not tried again.

When a marker **cannot be read** when the service starts:

- `ManualOff`, `Paused`, `ShutdownConfirmedAt`: "cannot be read" is not "not set". The engine
  reads them again at every tick and at every request; meanwhile it is in the `starting`
  state: no Wi-Fi or ICS action starts from the tick, and `ics-on` is refused with
  `hold-active` until it is known whether a shutdown had been confirmed. A request that
  decides the value (`ics-off`, `ics-auto`, a successful `ics-on`, `pause`, `resume`, a
  confirmation, a cancel that withdraws it) settles it. After `MarkerRetrySeconds` from the
  start a marker that still cannot be read counts as not set, with an `ERROR` line: a
  registry that stays unreadable refuses writes too, so no confirmation can exist;
- `BootHandled`, `BootPending`: they count as not set at once (§6.6).

## 10. Living with the v2 controller

Two controllers that switch the same device on and off fight each other. If the log of the v2
controller (`LegacyLogPath`) has been written in the last `LegacyHeartbeatSeconds`, the
service stays **passive**: it does not act on Wi-Fi and ICS, logs
`PASSIVE: the PowerShell controller (v2) is still active; no Wi-Fi or ICS action.` and keeps
serving the requests, the shutdown ones included (which switch ICS off: the v2 controller
does not touch it).

The check happens every `LegacyCheckIntervalSeconds`: the passage from one state to the other
may be late by as much. When it becomes active again the engine logs
`RESUMED: automation is active again.` and restarts all its timers, the one of §6.2 about the
link of the cable included.

## 11. Windows ports

Observations through native APIs (a full round costs less than 1 ms, against about 1.8 s for
the cmdlets); actions through the same WMI calls as the cmdlets v2 used.

| Port | API | Notes |
|---|---|---|
| `Uptime` | `Environment.TickCount64` | |
| `AdapterState` | `ConvertInterfaceAliasToLuid` + `GetIfEntry2` (iphlpapi) | no alias or state "Not Present" → `Absent`; operational 1 → `Up`; operational 2 with administrative 2 → `AdminDisabled`; otherwise `Disconnected`. The same fields as `Get-NetAdapter` |
| `HasIPv4Gateway` | `NetworkInterface` | adapter Up with an IPv4 gateway other than 0.0.0.0 |
| `WifiDeviceState` | `CM_Locate_DevNodeW` + `CM_Get_DevNode_Status` (CfgMgr32) | not found → `NotPresent`; problem 22 → `Disabled`; no problem → `Enabled` |
| `EnableWifiDevice` / `DisableWifiDevice` | WMI `Win32_PnPEntity.Enable` / `.Disable` | the same methods as `Enable-PnpDevice` / `Disable-PnpDevice`; a return code other than zero = error |
| `EnableAdapter` / `RestartAdapter` | WMI `MSFT_NetAdapter.Enable` / `.Restart` | as `Enable-NetAdapter` / `Restart-NetAdapter` |
| `WlanServiceRunning` / `StartWlanService` | `ServiceController("WlanSvc")` | |
| `WlanSsid` / `WlanConnect` | `netsh.exe wlan ...` from System32 | with a time limit |
| `ReadIcs` / `EnableIcsRaw` / `DisableIcsRaw` | COM `HNetCfg.HNetShare`, late bound | see below |
| `Probe` | TCP sockets with `IP_UNICAST_IF` | §6.8: one round, every connection through its own interface, bounded by `ProbeTimeoutSeconds` |
| `ShareIPv4Subnet` | `NetworkInterface` | §6.8: the two connections have IPv4 addresses in the same subnet; link-local addresses do not count; not readable counts as the same |
| `ReadInterfaceMetric` | WMI `MSFT_NetIPInterface` | automatic, or the number set; the class behind `Get-NetIPInterface` |
| `SetInterfaceMetric` | `netsh.exe interface ipv4 set interface ... store=active` | with a time limit; the active store ends with the next restart of Windows |
| `LegacyControllerActive` | last write time of `LegacyLogPath` | |
| markers | registry, volatile key | reading, writing and removing report their outcome: "cannot be read" is distinct from "not set" |
| `Log` | file with rotation | never throws |

ICS through COM:

- every operation runs on a dedicated thread in an STA apartment (as the PowerShell scripts
  did so far), creates a new `HNetCfg.HNetShare`, and releases every COM object before
  returning;
- the read reports in `Listed` the connections of the topology that it found in the list and
  whose sharing configuration it read (§6.1);
- time limit `OperationTimeoutSeconds`: when it expires the port returns an error and the
  thread is abandoned. **While an abandoned thread is alive, every other ICS operation is
  refused with an error**: two writes never start together and a state that cannot be
  verified is never read as good;
- the errors carry type, HRESULT and message (`E_ACCESSDENIED` arrives as
  `UnauthorizedAccessException`, not as `COMException`).

## 12. Host, configuration, log, CLI

- **Host:** the generic host, as in DnsAutoSwitch (`AddWindowsService`), with an
  `IHostLifetime` derived from `WindowsServiceLifetime` that tells the stop of the service
  from the shutdown of Windows. A fatal error ends the process with a code other than zero,
  so that the Service Control Manager restarts it.
- **Service:** `UplinkAutoSwitch`, LocalSystem, **automatic start, not delayed** (the v2
  controller starts at boot; the delayed start of DnsAutoSwitch comes about 132 seconds after
  boot), recovery `restart` after 20 seconds. The registered command line is
  `"<path>\UplinkAutoSwitch.exe" service --allow-user <SID>`: the users admitted on the pipe
  are there, where only an administrator can change them, and not in a file.
- **Configuration:** `appsettings.json` next to the executable, section `UplinkAutoSwitch`.
  The five keys that describe the PC (§4) are mandatory. Without the file, or with one of
  those keys missing or empty, the service does not start and writes the reason in the log,
  `install` refuses before it touches anything and `check` reports an error; `status` and the
  other commands that talk to the service work anyway. Every other key is optional. Only
  `appsettings.sample.json` is shipped, with every key: an update never overwrites the
  configuration.
- **Log:** `C:\ProgramData\UplinkAutoSwitch\logs\UplinkAutoSwitch.log`, lines
  `yyyy-MM-dd HH:mm:ss <message>`, rotated at 1 MB with a single archive. The folder is
  writable by SYSTEM and administrators only.
- **CLI** (`UplinkAutoSwitch.exe`):

  | Command | Elevation | Effect |
  |---|---|---|
  | (none) | — | started by the Service Control Manager: the service; started by hand: prints the usage and exits with 2 (the controller never starts by mistake) |
  | `service [--allow-user <SID>]...` | — | what the Service Control Manager starts; by hand only with `--console`, from an elevated prompt and with the service stopped, for diagnosis |
  | `install [--allow-user <SID>]...` | yes | locks the folder down, creates the log folder and the service, starts it; refuses a folder that non-administrators can write |
  | `uninstall` | yes | stops and removes the service |
  | `check` | no | permissions of the folders, registered service, configuration |
  | `status [--json]` | no | state from the service |
  | `ics on` / `ics off` / `ics auto` | yes | manual commands (§9) |
  | `pause` / `resume` | yes | §9.3 |
  | `shutdown cancel` | no | cancels a shutdown confirmation that stayed active |

  The commands that talk to the service accept `--json` (one line: the answer of the service,
  or an object of the same shape with `ok=false` and `code` equal to `not-running`,
  `timeout`, `disconnected` or `access-denied`), `--pipe <name>` (tests) and
  `--timeout <seconds>` (default 60). Without `--json` they print the message, the ICS roles
  and, one per line with the prefix `WARNING`, the entries of `warnings`.

  Exit codes: 0 success; 1 the service answered with an error; 2 wrong usage or missing
  elevation; 3 service not reachable; 5 access denied.

## 13. Installation

`UplinkAutoSwitch.exe install [--allow-user <SID>]...`, from an elevated prompt and from the
folder where the service is to stay. In order:

1. checks **before anything is touched**: elevation; the executable started directly, from a
   folder of its own whose name starts with `UplinkAutoSwitch`; valid SIDs; a configuration
   that is valid and complete (§4); the service not registered with another executable; the
   folder, its content and the folders above it not changeable by ordinary users;
2. permissions: the folder of the executable to SYSTEM and Administrators, read-only for
   Users; the log folder to SYSTEM and Administrators; then a new check;
3. registration of the service, or update of the existing one, with its description and
   recovery actions;
4. start and verification: the service running and `status` answering on the pipe within 30
   seconds.

`uninstall` stops and removes the service; files, log and configuration stay.

On the development PC the installation goes through one more PowerShell script, which is not
part of this repository: it saves and restores the scripts the service replaces, stops the v2
controller and, at any error, puts everything back as it was.

## 14. Invariants checked by the tests

- **I1 (P2)** — for every `DisableWifiDevice`, the last ICS operation before it in the same
  tick is a successful read that **lists** the Wi-Fi and shows that it is not a public side,
  and between that read and the disabling there is no other action. The check is also made on
  the true state of the fake world, not only on what the read reports: at every
  `DisableWifiDevice` the true public side is not the Wi-Fi.
- **I2 (P1)** — after a successful `shutdown-confirm` no ICS activation is issued until there
  is a `shutdown-cancel` that withdraws the confirmation (§8.1, point 5), the expiry of
  `ConfirmedHoldSeconds` or a new boot; it also holds across a restart of the engine, and
  closing the connection alone does not withdraw it.
- **I3** — during a shutdown hold no ICS activation is issued, not even on request (`ics-on`
  is refused). During a manual `ics off` no activation starts from the tick: only an explicit
  request ends it (`ics-on`, `ics-auto`).
- **I4** — an `ok` answer to `shutdown-prepare` or `shutdown-confirm` always follows a
  successful read with ICS off, with no ICS change in between.
- **I5** — no source exceeds `MaxAttempts` activations decided by the engine in
  `AttemptWindowSeconds`, counting from the last time the counts were cleared for lasting
  success (§6.5). Switch-offs have no limit on their number, but `PrivateAdapter` is not
  restarted more than `MaxAttempts` times in `AttemptWindowSeconds` for the same switch-off
  goal.
- **I6** — a failed ICS read is never followed by a change decided on that read.
- **I7** — no activation with the Wi-Fi as its source while the observed SSID is not the home
  one.
- **I8** — in the passive state (§10), while paused, while starting with markers that cannot
  be read (§9.5) and after the shutdown notice of Windows no action starts from the tick.
- **I9** — no activation decided by the engine has the Wi-Fi as its source if the link of the
  cable was seen Up in the last `UplinkSwitchDelaySeconds`, or if the engine has been active
  for less than that time (§6.7). With the probe on, "seen Up" reads "seen good" (§6.8).
- **I10** — while the observed SSID is foreign and ICS can be read and switched off, the
  Wi-Fi does not stay a public side for longer than the spacing of §6.5.
- **I11** — no `DisableWifiDevice` until the link of the cable has been Up for
  `WifiOffDelaySeconds` in a row, counted at the earliest from the start of the engine or
  from the last return to activity (§5). With the probe on, "Up" reads "good" (§6.8).
- **I12** — with `ProbeEnabled=false` no probe is sent and no metric is read or changed, and
  the scenarios of the existing tests run unchanged.
- **I13** — every demotion happens in a tick in which the link of the cable is Up, its
  verdict is `Failing` and the Wi-Fi is Up on `HomeSsid` with the verdict `Passing`.
- **I14** — no activation decided by the engine has the Wi-Fi as its source while the link
  of the cable is Up, unless the cable is demoted.
- **I15** — fewer than `ProbeFailCount` failures in a row change neither the uplink, nor the
  metric, nor the Wi-Fi device.
- **I16** — an engine that starts, and one that becomes inactive, does not leave the cable
  demoted.

## 15. What the tests cannot prove

Without privileges nothing that changes the state can be run. What remains to be tried on a
real PC, as SYSTEM:

- enumerating and changing ICS through COM from the service in session 0;
- `Win32_PnPEntity.Disable/Enable` and `MSFT_NetAdapter.Restart/Enable` from the service;
- the pipe served by SYSTEM with an interactive client that is not elevated and with an
  elevated one;
- the volatile registry key under `HKLM`;
- how ICS behaves when the Wi-Fi is a public side and is disabled, or changes network;
- whether HNetCfg lists the Wi-Fi connection when the device is disabled or has another
  problem code, and whether `DisableSharing` works on a disabled connection;
- whether, with cable and Wi-Fi both active, a sharing that has the Wi-Fi as its public side
  keeps serving the second router in the seconds before the move to the cable;
- whether `DisableSharing` works while `PrivateAdapter` is restarting;
- the metric Windows gives the Wi-Fi when it is connected next to the cable, and what happens
  to the second router if the cable comes back at 100 Mbps and Windows prefers the Wi-Fi
  (§6.7): expected at most a few minutes without Internet access on the second router, until
  the Wi-Fi is switched off;
- the start of the service at boot (timing, early COM errors), the boot repair;
- for the Internet probe (§6.8):
  - tried on the development PC on 29–30 November 2026, with the fault simulated by a
    firewall rule that blocks the probe targets on the cable only: the probe from the service
    in session 0; the demotion in the active store, which moved the default route at once;
    with the Wi-Fi on a phone hotspot, the whole sequence there (cable `Failing`, Wi-Fi
    `Passing`, demotion, ICS to the Wi-Fi 180 seconds after the last good moment of the
    cable) and back; and from which adapter the connections tied to the cable leave, with ICS
    off and on, at both metrics (the table of §6.8);
  - not tried: a cable whose Internet access is really lost; a demoted cable in the same
    subnet as a Wi-Fi that is the public side of ICS (the rule of the same network keeps the
    service out of that state); that the demotion is gone after a restart of
    Windows; other versions of Windows and other drivers;
- the delivery of the shutdown notice of Windows and the restart after a fatal error.
