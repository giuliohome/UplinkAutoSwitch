namespace UplinkAutoSwitch

open System

/// State of the Wi-Fi device as Plug and Play sees it.
type DeviceState =
    /// The device is not physically present.
    | NotPresent
    /// Disabled hardware: Plug and Play problem 22 (CM_PROB_DISABLED).
    | Disabled
    | Enabled
    /// Present with a problem code other than 22.
    | OtherProblem of code: int

module DeviceState =
    let text (state: DeviceState) =
        match state with
        | NotPresent -> "not present"
        | Disabled -> "disabled (PnP 22)"
        | Enabled -> "enabled"
        | OtherProblem code -> sprintf "problem %d" code

/// State of a network connection, with the granularity the PowerShell controller used.
type AdapterState =
    /// Not listed: the driver is starting, or the device is disabled or missing.
    | Absent
    /// Listed but administratively disabled.
    | AdminDisabled
    | Disconnected
    | Up

module AdapterState =
    /// The words Get-NetAdapter shows in its Status column: they appear in the log lines.
    let text (state: AdapterState) =
        match state with
        | Absent -> "Not Present"
        | AdminDisabled -> "Disabled"
        | Disconnected -> "Disconnected"
        | Up -> "Up"

/// Connections that currently have ICS sharing enabled, limited to the three connections of
/// the topology. All lists are sorted and without duplicates.
type IcsState =
    { Public: string list
      Private: string list
      /// Connections of the topology that the read found among the enumerated connections and
      /// whose sharing configuration it read. A name missing here was not examined: its absence
      /// from Public and Private says nothing about it. Always includes Public and Private.
      Listed: string list }

module IcsState =
    let private normalise (names: string seq) : string list =
        names |> Seq.distinct |> Seq.sort |> List.ofSeq

    let off = { Public = []; Private = []; Listed = [] }

    /// A state of which only the sharing connections are known (answers on the wire, tests).
    let create (publicNames: string seq) (privateNames: string seq) =
        let publicSide = normalise publicNames
        let privateSide = normalise privateNames

        { Public = publicSide
          Private = privateSide
          Listed = normalise (Seq.append publicSide privateSide) }

    /// A state read from Windows: listedNames are the connections it found and examined.
    let createListed (publicNames: string seq) (privateNames: string seq) (listedNames: string seq) =
        let state = create publicNames privateNames

        { state with
            Listed = normalise (Seq.append state.Listed listedNames) }

    /// True only when this read examined the connection and found that it is not a public side.
    /// A connection that the read did not list proves nothing.
    let provesNotPublic (name: string) (state: IcsState) =
        List.contains name state.Listed && not (List.contains name state.Public)

    let isOn (state: IcsState) =
        not (List.isEmpty state.Public && List.isEmpty state.Private)

    /// True when exactly one connection is public, exactly one is private, and they are these.
    let isExactly (publicName: string) (privateName: string) (state: IcsState) =
        state.Public = [ publicName ] && state.Private = [ privateName ]

    let describe (state: IcsState) =
        sprintf "public=[%s] private=[%s]" (String.Join(",", state.Public)) (String.Join(",", state.Private))

/// The IPv4 interface metric of a connection (DESIGN.md, section 6.8).
type InterfaceMetric =
    /// Windows picks it from the speed of the link.
    | AutomaticMetric
    | ManualMetric of value: int

module InterfaceMetric =
    let text (metric: InterfaceMetric) =
        match metric with
        | AutomaticMetric -> "automatic"
        | ManualMetric value -> string value

/// How one Internet probe through one connection ended (DESIGN.md, section 6.8).
type ProbeOutcome =
    | ProbePassed
    | ProbeFailed
    /// The probe could not be sent: neither a pass nor a failure.
    | ProbeNotSent of reason: string

/// Where a probe connects: an IPv4 address and a TCP port, written "address:port".
module ProbeTarget =
    /// Only IPv4 literals: resolving a name is not tied to an interface.
    let parse (text: string) : Result<Net.IPAddress * int, string> =
        let value = if isNull text then "" else text.Trim()
        let colon = value.LastIndexOf ':'

        if colon <= 0 || colon = value.Length - 1 then
            Error(sprintf "'%s' is not an IPv4 address with a port (a.b.c.d:port)" value)
        else
            let host = value.Substring(0, colon)
            let portText = value.Substring(colon + 1)

            match Net.IPAddress.TryParse host, Int32.TryParse portText with
            | (true, address), (true, port) when
                address.AddressFamily = Net.Sockets.AddressFamily.InterNetwork
                // "1.1" also parses as an address: only the dotted form with four parts is one.
                && address.ToString() = host
                && port >= 1
                && port <= 65535
                ->
                Ok(address, port)
            | _ -> Error(sprintf "'%s' is not an IPv4 address with a port (a.b.c.d:port)" value)

/// Names and thresholds. Times are in seconds. See DESIGN.md, section 4.
type Settings =
    { UsbAdapter: string
      WifiAdapter: string
      PrivateAdapter: string
      HomeSsid: string
      WifiDeviceInstanceId: string
      TickSeconds: float
      ConnectIntervalSeconds: float
      EnableDelaySeconds: float
      /// How long the cable must have been without link before ICS is shared from the Wi-Fi.
      UplinkSwitchDelaySeconds: float
      /// How long the link of the cable must have been Up without a break before the Wi-Fi
      /// device is switched off: until then the Wi-Fi stays connected as a reserve.
      WifiOffDelaySeconds: float
      DisableDelaySeconds: float
      DisableUplinkDelaySeconds: float
      IcsReadIntervalSeconds: float
      ActionSpacingSeconds: float
      FailureSpacingSeconds: float
      MaxAttempts: int
      AttemptWindowSeconds: float
      SettleClearSeconds: float
      BootRepairUptimeSeconds: float
      BootRepairDelaySeconds: float
      ConfirmedHoldSeconds: float
      /// How long a marker that cannot be read when the service starts is read again before it
      /// is taken as not set.
      MarkerRetrySeconds: float
      OperationTimeoutSeconds: float
      DisableIcsOnSystemShutdown: bool
      LegacyLogPath: string
      LegacyHeartbeatSeconds: float
      LegacyCheckIntervalSeconds: float
      StateLogIntervalSeconds: float
      IcsStateLogIntervalSeconds: float
      PipeName: string
      AllowedUserSids: string list
      /// The Internet probe of DESIGN.md, section 6.8. Off: nothing of that section happens.
      ProbeEnabled: bool
      /// IPv4 literals with a port, "a.b.c.d:port".
      ProbeTargets: string list
      ProbeIntervalSeconds: float
      ProbeTimeoutSeconds: float
      /// Failures in a row that make a verdict Failing.
      ProbeFailCount: int
      /// Passes in a row that make a verdict Passing.
      ProbeRecoverCount: int
      /// Interface metric of the cable while it is demoted.
      DemotedMetric: int }

module Settings =
    /// The keys that describe one PC: its three connections, its home network and its Wi-Fi
    /// device. They have no built-in value: the configuration must set them (see unset).
    let machineKeys: string list =
        [ "UsbAdapter"; "WifiAdapter"; "PrivateAdapter"; "HomeSsid"; "WifiDeviceInstanceId" ]

    /// The built-in values. The machine keys are empty: nothing in the code names the
    /// connections, the network or the device of a PC.
    let defaults =
        { UsbAdapter = ""
          WifiAdapter = ""
          PrivateAdapter = ""
          HomeSsid = ""
          WifiDeviceInstanceId = ""
          TickSeconds = 2.0
          ConnectIntervalSeconds = 15.0
          EnableDelaySeconds = 10.0
          UplinkSwitchDelaySeconds = 180.0
          WifiOffDelaySeconds = 180.0
          DisableDelaySeconds = 600.0
          DisableUplinkDelaySeconds = 120.0
          IcsReadIntervalSeconds = 10.0
          ActionSpacingSeconds = 15.0
          FailureSpacingSeconds = 60.0
          MaxAttempts = 3
          AttemptWindowSeconds = 600.0
          SettleClearSeconds = 60.0
          BootRepairUptimeSeconds = 600.0
          BootRepairDelaySeconds = 60.0
          ConfirmedHoldSeconds = 1800.0
          MarkerRetrySeconds = 60.0
          OperationTimeoutSeconds = 20.0
          DisableIcsOnSystemShutdown = false
          LegacyLogPath = @"C:\ProgramData\AutoWiFi.log"
          LegacyHeartbeatSeconds = 150.0
          LegacyCheckIntervalSeconds = 30.0
          StateLogIntervalSeconds = 60.0
          IcsStateLogIntervalSeconds = 600.0
          PipeName = "UplinkAutoSwitch"
          AllowedUserSids = []
          ProbeEnabled = false
          ProbeTargets = [ "1.1.1.1:443"; "8.8.8.8:443" ]
          ProbeIntervalSeconds = 10.0
          ProbeTimeoutSeconds = 3.0
          ProbeFailCount = 3
          ProbeRecoverCount = 3
          DemotedMetric = 9000 }

    /// The machine keys that have no value yet, in the order of machineKeys; empty when every
    /// one is set. The engine cannot work until then: the service does not start, install
    /// refuses and check reports an error. The commands that only talk to a running service do
    /// not need them.
    let unset (settings: Settings) : string list =
        [ "UsbAdapter", settings.UsbAdapter
          "WifiAdapter", settings.WifiAdapter
          "PrivateAdapter", settings.PrivateAdapter
          "HomeSsid", settings.HomeSsid
          "WifiDeviceInstanceId", settings.WifiDeviceInstanceId ]
        |> List.filter (fun (_, value) -> String.IsNullOrWhiteSpace value)
        |> List.map fst

    /// Problems of the values that are there; empty when they are fine. A machine key without a
    /// value is not one of them: unset lists those.
    let validate (settings: Settings) : string list =
        [ if String.IsNullOrWhiteSpace settings.PipeName then
              yield "PipeName is empty"

          // Only the connections that are named: a missing name is reported by unset.
          let adapters =
              [ settings.UsbAdapter; settings.WifiAdapter; settings.PrivateAdapter ]
              |> List.filter (fun name -> not (String.IsNullOrWhiteSpace name))

          // Windows compares connection names ignoring case, and so do the ports.
          if (adapters |> List.distinctBy (fun name -> name.ToUpperInvariant()) |> List.length) <> adapters.Length then
              yield "UsbAdapter, WifiAdapter and PrivateAdapter must be three different connections"

          let positive =
              [ "TickSeconds", settings.TickSeconds
                "ConnectIntervalSeconds", settings.ConnectIntervalSeconds
                "EnableDelaySeconds", settings.EnableDelaySeconds
                "UplinkSwitchDelaySeconds", settings.UplinkSwitchDelaySeconds
                "WifiOffDelaySeconds", settings.WifiOffDelaySeconds
                "DisableDelaySeconds", settings.DisableDelaySeconds
                "DisableUplinkDelaySeconds", settings.DisableUplinkDelaySeconds
                "IcsReadIntervalSeconds", settings.IcsReadIntervalSeconds
                "ActionSpacingSeconds", settings.ActionSpacingSeconds
                "FailureSpacingSeconds", settings.FailureSpacingSeconds
                "AttemptWindowSeconds", settings.AttemptWindowSeconds
                "SettleClearSeconds", settings.SettleClearSeconds
                "BootRepairUptimeSeconds", settings.BootRepairUptimeSeconds
                "BootRepairDelaySeconds", settings.BootRepairDelaySeconds
                "ConfirmedHoldSeconds", settings.ConfirmedHoldSeconds
                "MarkerRetrySeconds", settings.MarkerRetrySeconds
                "OperationTimeoutSeconds", settings.OperationTimeoutSeconds
                "LegacyHeartbeatSeconds", settings.LegacyHeartbeatSeconds
                "LegacyCheckIntervalSeconds", settings.LegacyCheckIntervalSeconds
                "StateLogIntervalSeconds", settings.StateLogIntervalSeconds
                "IcsStateLogIntervalSeconds", settings.IcsStateLogIntervalSeconds
                "ProbeIntervalSeconds", settings.ProbeIntervalSeconds
                "ProbeTimeoutSeconds", settings.ProbeTimeoutSeconds ]

          for (key, value) in positive do
              if Double.IsNaN value || value <= 0.0 then
                  yield sprintf "%s must be greater than zero" key

          if settings.MaxAttempts < 1 then
              yield "MaxAttempts must be at least 1"

          // The probe (section 6.8). Checked also while it is off: a key that is wrong must not
          // wait for the day the probe is turned on.
          for target in settings.ProbeTargets do
              match ProbeTarget.parse target with
              | Ok _ -> ()
              | Error problem -> yield sprintf "ProbeTargets: %s" problem

          if settings.ProbeEnabled && List.isEmpty settings.ProbeTargets then
              yield "ProbeTargets must name at least one target while ProbeEnabled is true"

          if settings.ProbeTimeoutSeconds >= settings.ProbeIntervalSeconds then
              yield "ProbeTimeoutSeconds must be less than ProbeIntervalSeconds"

          if settings.ProbeFailCount < 1 then
              yield "ProbeFailCount must be at least 1"

          if settings.ProbeRecoverCount < 1 then
              yield "ProbeRecoverCount must be at least 1"

          // Above every metric Windows gives by itself (at most a few tens), or the demoted
          // cable would still be preferred.
          if settings.DemotedMetric < 1000 || settings.DemotedMetric > 9999 then
              yield "DemotedMetric must be between 1000 and 9999" ]
