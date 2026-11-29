namespace UplinkAutoSwitch.E2E

open System
open System.Collections.Generic
open UplinkAutoSwitch

/// The invented PC of the tests (TestSettings), under the names this run uses.
module Names =
    [<Literal>]
    let Usb = TestSettings.UsbAdapter

    [<Literal>]
    let Wifi = TestSettings.WifiAdapter

    [<Literal>]
    let Power = TestSettings.PrivateAdapter

    [<Literal>]
    let Home = TestSettings.HomeSsid

/// The simulated PC of the end-to-end run: adapters, the Wi-Fi device, WLAN, ICS and the markers,
/// with a virtual clock. The true ICS roles are what the calls changed, whatever a read lists.
/// Not thread-safe: it is only touched on the engine thread (Host.On, Host.Steps).
type World(startUptime: float) =
    member val Now = startUptime with get, set
    member val Usb = Up with get, set
    member val UsbGateway = true with get, set
    member val Power = Up with get, set
    member val PowerRestartUntil = -1.0 with get, set
    member val Device = Disabled with get, set
    member val WifiAssocAt = -1.0 with get, set
    member val Ssid = "" with get, set
    member val Public: string list = [] with get, set
    member val Private: string list = [] with get, set
    /// MSFT_NetAdapter.Restart fails: a verified change must still succeed, with a warning.
    member val RestartFails = false with get, set
    member val Markers = Dictionary<string, string>() with get
    member val Lines = ResizeArray<float * string>() with get
    /// Every call that changes the simulated PC, with its virtual time.
    member val Ops = ResizeArray<float * string>() with get

    member w.WifiAdapter: AdapterState =
        match w.Device with
        | Enabled -> if w.Ssid <> "" then Up else Disconnected
        | _ -> Absent

    member w.Op(text: string) = w.Ops.Add((w.Now, text))

    /// Lets time-dependent things happen: the Wi-Fi associates four seconds after a request.
    member w.Settle() =
        if w.Device = Enabled && w.Ssid = "" && w.WifiAssocAt >= 0.0 && w.Now >= w.WifiAssocAt then
            w.Ssid <- Names.Home
            w.WifiAssocAt <- -1.0

    interface IPorts with
        member w.Uptime() = w.Now

        member w.AdapterState name =
            if name = Names.Usb then w.Usb
            elif name = Names.Wifi then w.WifiAdapter
            elif name = Names.Power then (if w.Now < w.PowerRestartUntil then Disconnected else w.Power)
            else Absent

        member w.HasIPv4Gateway name =
            if name = Names.Usb then w.Usb = Up && w.UsbGateway
            elif name = Names.Wifi then w.WifiAdapter = Up
            else false

        member w.WifiDeviceState() = Ok w.Device

        member w.EnableWifiDevice() =
            w.Op "EnableWifiDevice"
            w.Device <- Enabled
            Ok()

        member w.DisableWifiDevice() =
            w.Op(sprintf "DisableWifiDevice public=[%s]" (String.Join(",", w.Public)))
            w.Device <- Disabled
            w.Ssid <- ""
            w.WifiAssocAt <- -1.0
            Ok()

        member w.EnableAdapter _ = Ok()

        member w.RestartAdapter name =
            if w.RestartFails then
                w.Op(sprintf "RestartAdapter %s FAILED" name)
                Error "MSFT_NetAdapter.Restart returned 2147749891 (simulated)"
            else
                w.Op(sprintf "RestartAdapter %s" name)
                w.PowerRestartUntil <- w.Now + 4.0
                Ok()

        member w.WlanServiceRunning() = true
        member w.StartWlanService() = Ok()
        member w.WlanSsid _ = w.Ssid

        member w.WlanConnect(_, _) =
            if w.Ssid = "" && w.WifiAssocAt < 0.0 then
                w.WifiAssocAt <- w.Now + 4.0

            "exit=0; simulated"

        member w.ReadIcs() =
            let listed =
                [ yield Names.Usb
                  yield Names.Power
                  if w.Device <> Disabled then
                      yield Names.Wifi ]

            let shown (names: string list) =
                names |> List.filter (fun name -> List.contains name listed)

            Ok(IcsState.createListed (shown w.Public) (shown w.Private) listed)

        member w.EnableIcsRaw(publicName, privateName) =
            w.Op(sprintf "EnableIcsRaw %s -> %s" publicName privateName)
            w.Public <- [ publicName ]
            w.Private <- [ privateName ]
            Ok()

        // The probe is off in this run: these are never called.
        member w.Probe names =
            names |> List.map (fun name -> name, ProbeNotSent "not simulated")

        member w.ShareIPv4Subnet(_, _) = true
        member w.ReadInterfaceMetric _ = Ok AutomaticMetric
        member w.SetInterfaceMetric(_, _) = Ok()

        member w.DisableIcsRaw() =
            let changed = List.distinct (w.Public @ w.Private)
            w.Op(sprintf "DisableIcsRaw [%s]" (String.Join(",", changed)))
            w.Public <- []
            w.Private <- []
            Ok changed

        member w.LegacyControllerActive() = false

        member w.GetMarker name =
            match w.Markers.TryGetValue name with
            | true, value -> Ok(Some value)
            | _ -> Ok None

        member w.SetMarker(name, value) =
            w.Markers.[name] <- value
            Ok()

        member w.RemoveMarker name =
            w.Markers.Remove name |> ignore
            Ok()

        member w.Log line = w.Lines.Add((w.Now, line))
