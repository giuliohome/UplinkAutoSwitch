namespace UplinkAutoSwitch

/// Everything the engine can see or do on Windows. The engine calls these from one thread only.
/// The real implementation lives in UplinkAutoSwitch.Windows; tests use a simulated world.
/// A member that can fail returns Error instead of throwing; the engine still guards every call.
type IPorts =
    /// Seconds since Windows started: monotonic, and the same for every process during this boot.
    abstract Uptime: unit -> float

    /// State of the connection with this name.
    abstract AdapterState: name: string -> AdapterState

    /// True when the connection is up and has an IPv4 default gateway.
    abstract HasIPv4Gateway: name: string -> bool

    abstract WifiDeviceState: unit -> Result<DeviceState, string>
    abstract EnableWifiDevice: unit -> Result<unit, string>
    abstract DisableWifiDevice: unit -> Result<unit, string>

    /// Enables an administratively disabled connection.
    abstract EnableAdapter: name: string -> Result<unit, string>

    /// Disables and re-enables a connection, like Restart-NetAdapter.
    abstract RestartAdapter: name: string -> Result<unit, string>

    abstract WlanServiceRunning: unit -> bool
    abstract StartWlanService: unit -> Result<unit, string>

    /// SSID the WLAN interface is associated with; "" when not associated or not readable.
    abstract WlanSsid: interfaceName: string -> string

    /// Asks Windows to connect a WLAN profile. The request is asynchronous: the text only
    /// describes the outcome of the command ("exit=0; ...") and goes to the log.
    abstract WlanConnect: profile: string * interfaceName: string -> string

    /// ICS roles of the three connections. Must return Error when the private connection is not
    /// among the enumerated connections: an empty enumeration must never read as "ICS off".
    /// Listed must name every connection of the topology that the enumeration contained and whose
    /// sharing configuration was read (IcsState.createListed): a public candidate that is not
    /// listed was not examined, and the engine must not conclude that it shares nothing.
    abstract ReadIcs: unit -> Result<IcsState, string>

    /// Switches sharing off wherever it is on among the three connections, then makes
    /// publicName the public side and privateName the private side. No verification, no restart.
    abstract EnableIcsRaw: publicName: string * privateName: string -> Result<unit, string>

    /// Switches sharing off wherever it is on among the three connections and returns the names
    /// it changed. No verification, no restart.
    abstract DisableIcsRaw: unit -> Result<string list, string>

    /// One round of Internet probes (DESIGN.md, section 6.8): each named connection is probed
    /// through its own interface only, all together, within ProbeTimeoutSeconds. One outcome
    /// per name, in the order given.
    abstract Probe: names: string list -> (string * ProbeOutcome) list

    /// True when the two connections have IPv4 addresses in the same subnet. Windows then
    /// sends through whichever of the two it prefers, whatever interface a socket asks for:
    /// a probe cannot tell them apart.
    abstract ShareIPv4Subnet: first: string * second: string -> bool

    /// The IPv4 interface metric of the connection, as it is now.
    abstract ReadInterfaceMetric: name: string -> Result<InterfaceMetric, string>

    /// Sets the IPv4 interface metric of the connection until Windows restarts (active store).
    /// No verification.
    abstract SetInterfaceMetric: name: string * metric: InterfaceMetric -> Result<unit, string>

    /// True while the PowerShell controller (v2) still looks alive.
    abstract LegacyControllerActive: unit -> bool

    /// Markers that survive a restart of the service and vanish when Windows restarts.
    /// Ok None: the marker is not set. Error: it could not be read, which is not "not set".
    abstract GetMarker: name: string -> Result<string option, string>
    abstract SetMarker: name: string * value: string -> Result<unit, string>

    /// Ok also when the marker was not there.
    abstract RemoveMarker: name: string -> Result<unit, string>

    /// Appends one line to the log; the implementation adds the date.
    abstract Log: line: string -> unit
