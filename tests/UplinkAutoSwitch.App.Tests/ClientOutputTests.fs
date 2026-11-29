/// What a client command prints and returns for every kind of outcome: the exit code, the one
/// line of --json, and the readable lines.
module UplinkAutoSwitch.App.Tests.ClientOutputTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private usb = "Ethernet_Uplink"
let private wifi = "Wi-Fi 9"
let private inside = "Ethernet_Private"

let private enabled: Response =
    { Response.ok "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private." with
        Ics = Some(IcsState.create [ usb ] [ inside ]) }

let private refusedByHold: Response =
    Response.error ResponseCode.HoldActive "a shutdown is in progress: ICS stays off."

let private unauthorized: Response =
    Response.error ResponseCode.Unauthorized "'ics-on' needs an elevated prompt (administrator)."

// ---- exit codes ----------------------------------------------------------------------------

[<Fact>]
let ``exit code 0 when the service answered ok`` () =
    Assert.Equal(0, Client.exitCode (Answered enabled))

[<Fact>]
let ``exit code 1 when the service answered with an error`` () =
    for code in
        [ ResponseCode.HoldActive
          ResponseCode.IcsFailed
          ResponseCode.IcsUnknown
          ResponseCode.NoUplink
          ResponseCode.NotPrepared
          ResponseCode.BadRequest
          ResponseCode.Internal ] do
        Assert.Equal(1, Client.exitCode (Answered(Response.error code "no")))

[<Fact>]
let ``exit code 2 when the service answered unauthorized: an elevated prompt is needed`` () =
    Assert.Equal(2, Client.exitCode (Answered unauthorized))

[<Fact>]
let ``exit code 3 when the service cannot be reached`` () =
    for code in [ ClientCode.NotRunning; ClientCode.Timeout; ClientCode.Disconnected ] do
        Assert.Equal(3, Client.exitCode (NoAnswer(code, "no")))

[<Fact>]
let ``exit code 5 when access to the pipe was denied`` () =
    Assert.Equal(5, Client.exitCode (NoAnswer(ClientCode.AccessDenied, "no")))

[<Fact>]
let ``an answer that says ok false is never a success, whatever its code says`` () =
    Assert.Equal(
        1,
        Client.exitCode (
            Answered
                { Response.ok "confused" with
                    Ok = false }
        )
    )

// ---- the JSON line -------------------------------------------------------------------------

[<Fact>]
let ``the JSON line of an ok answer`` () =
    Assert.Equal(
        "{\"v\":1,\"ok\":true,\"code\":\"ok\",\"message\":\"ICS enabled and verified: Ethernet_Uplink -\\u003E Ethernet_Private.\",\"ics\":{\"public\":[\"Ethernet_Uplink\"],\"private\":[\"Ethernet_Private\"]},\"changed\":[],\"status\":null}",
        Client.jsonLine (Answered enabled)
    )

[<Fact>]
let ``the JSON line of an error answer`` () =
    Assert.Equal(
        "{\"v\":1,\"ok\":false,\"code\":\"hold-active\",\"message\":\"a shutdown is in progress: ICS stays off.\",\"ics\":null,\"changed\":[],\"status\":null}",
        Client.jsonLine (Answered refusedByHold)
    )

[<Fact>]
let ``the JSON line of an unauthorized answer`` () =
    Assert.Equal(
        "{\"v\":1,\"ok\":false,\"code\":\"unauthorized\",\"message\":\"\\u0027ics-on\\u0027 needs an elevated prompt (administrator).\",\"ics\":null,\"changed\":[],\"status\":null}",
        Client.jsonLine (Answered unauthorized)
    )

[<Fact>]
let ``the JSON line without an answer has the same shape, ok false, the code and a message`` () =
    for code in
        [ ClientCode.NotRunning
          ClientCode.Timeout
          ClientCode.Disconnected
          ClientCode.AccessDenied ] do
        Assert.Equal(
            sprintf
                "{\"v\":1,\"ok\":false,\"code\":\"%s\",\"message\":\"why\",\"ics\":null,\"changed\":[],\"status\":null}"
                code,
            Client.jsonLine (NoAnswer(code, "why"))
        )

[<Fact>]
let ``the codes without an answer are the four of the contract`` () =
    Assert.Equal("not-running", ClientCode.NotRunning)
    Assert.Equal("timeout", ClientCode.Timeout)
    Assert.Equal("disconnected", ClientCode.Disconnected)
    Assert.Equal("access-denied", ClientCode.AccessDenied)

[<Fact>]
let ``the JSON line carries the roles, what was switched off, the warnings and the status`` () =
    let response: Response =
        { Response.ok "off" with
            Ics = Some(IcsState.createListed [] [] [ usb; wifi; inside ])
            Changed = [ wifi; inside ]
            Warnings = [ "the restart of Ethernet_Private failed: simulated" ]
            Status = Some sampleStatus }

    let line = Client.jsonLine (Answered response)
    // One line, and the service's own codec reads it back as the same answer.
    Assert.DoesNotContain("\n", line)
    Assert.Equal(Ok response, Protocol.decodeResponse line)
    Assert.Contains("\"warnings\":[\"the restart of Ethernet_Private failed: simulated\"]", line)
    Assert.Contains("\"changed\":[\"Wi-Fi 9\",\"Ethernet_Private\"]", line)
    Assert.Contains("\"listed\":[\"Ethernet_Private\",\"Ethernet_Uplink\",\"Wi-Fi 9\"]", line)

[<Fact>]
let ``the JSON line is what the scripts read: an object with ok, code, message, ics, changed and warnings`` () =
    // SetICS.ps1 and UnsetICS.ps1 look for a line that starts with '{' and has an "ok" property.
    for outcome in [ Answered enabled; Answered refusedByHold; NoAnswer(ClientCode.Timeout, "late") ] do
        let line = Client.jsonLine outcome
        use document = System.Text.Json.JsonDocument.Parse line
        let root = document.RootElement
        Assert.StartsWith("{", line)
        Assert.True(root.TryGetProperty("ok") |> fst)
        Assert.True(root.TryGetProperty("code") |> fst)
        Assert.True(root.TryGetProperty("message") |> fst)
        Assert.True(root.TryGetProperty("ics") |> fst)
        Assert.True(root.TryGetProperty("changed") |> fst)

// ---- the readable lines --------------------------------------------------------------------

[<Fact>]
let ``readable: an ok answer is its message and the roles the service read`` () =
    Assert.Equal<string list>(
        [ "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private."
          "ICS: public=[Ethernet_Uplink] private=[Ethernet_Private]" ],
        Client.readable IcsOn (Answered enabled)
    )

[<Fact>]
let ``readable: every warning is on a line of its own, prefixed by WARNING`` () =
    let response: Response =
        { enabled with
            Warnings =
                [ "ICS is as requested, but the restart of Ethernet_Private failed: simulated"
                  "the change is in effect but could not be saved" ] }

    Assert.Equal<string list>(
        [ "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private."
          "ICS: public=[Ethernet_Uplink] private=[Ethernet_Private]"
          "WARNING: ICS is as requested, but the restart of Ethernet_Private failed: simulated"
          "WARNING: the change is in effect but could not be saved" ],
        Client.readable IcsOn (Answered response)
    )

[<Fact>]
let ``readable: what was switched off is listed, and the connections the read examined`` () =
    let response: Response =
        { Response.ok "ICS is off and stays off until 'ics auto', 'ics on' or a restart of Windows." with
            Ics = Some(IcsState.createListed [] [] [ usb; wifi; inside ])
            Changed = [ wifi; inside ] }

    Assert.Equal<string list>(
        [ "ICS is off and stays off until 'ics auto', 'ics on' or a restart of Windows."
          "ICS: public=[] private=[] listed=[Ethernet_Private,Ethernet_Uplink,Wi-Fi 9]"
          "Switched off on: Wi-Fi 9, Ethernet_Private" ],
        Client.readable IcsOff (Answered response)
    )

[<Fact>]
let ``readable: an answer without roles has no ICS line`` () =
    Assert.Equal<string list>([ "resumed." ], Client.readable Resume (Answered(Response.ok "resumed.")))

[<Fact>]
let ``readable: an error answer starts with ERROR and its code, and keeps the roles`` () =
    Assert.Equal<string list>(
        [ "ERROR (hold-active): a shutdown is in progress: ICS stays off." ],
        Client.readable IcsOn (Answered refusedByHold)
    )

    let failed: Response =
        { Response.error ResponseCode.IcsFailed "ICS could not be enabled: verification failed" with
            Ics = Some(IcsState.create [ wifi ] [ inside ]) }

    Assert.Equal<string list>(
        [ "ERROR (ics-failed): ICS could not be enabled: verification failed"
          "ICS: public=[Wi-Fi 9] private=[Ethernet_Private]" ],
        Client.readable IcsOn (Answered failed)
    )

[<Fact>]
let ``readable: unauthorized asks for an elevated prompt for the commands that need one`` () =
    for request in [ IcsOn; IcsOff; IcsAuto; Pause; Resume ] do
        Assert.Equal<string list>(
            [ "ERROR (unauthorized): 'ics-on' needs an elevated prompt (administrator)."
              "Run this command from an elevated prompt (Run as administrator)." ],
            Client.readable request (Answered unauthorized)
        )

    // For the others elevation would not help: the service could not tell who is asking.
    let unidentified = Response.error ResponseCode.Unauthorized "cannot identify the client"

    for request in [ Status; ShutdownCancel true ] do
        Assert.Equal<string list>(
            [ "ERROR (unauthorized): cannot identify the client" ],
            Client.readable request (Answered unidentified)
        )

[<Fact>]
let ``readable: no answer is one ERROR line with the code`` () =
    Assert.Equal<string list>(
        [ "ERROR (not-running): the service is not running" ],
        Client.readable Status (NoAnswer(ClientCode.NotRunning, "the service is not running"))
    )

[<Fact>]
let ``readable: status prints every field of the snapshot`` () =
    let response: Response =
        { Response.ok "status" with
            Ics = Some sampleStatus.Ics
            Status = Some sampleStatus }

    Assert.Equal<string list>(
        [ "status"
          "ICS: public=[Ethernet_Uplink] private=[Ethernet_Private]"
          "version: 1.2.3"
          "uptime: 12345.678"
          "mode: auto"
          "holdActive: true"
          "holdSessions: 2"
          "confirmedSecondsAgo: 1.5"
          "icsKnown: true"
          "ics: public=[Ethernet_Uplink] private=[Ethernet_Private]"
          "icsAgeSeconds: -"
          "icsError:"
          "uplink: Ethernet_Uplink"
          "uplinkStableSeconds: 99.5"
          "privateUp: true"
          "privateSeconds: 10"
          "usbState: Up"
          "wifiDevice: disabled (PnP 22)"
          "wifiAdapter: Not Present"
          "ssid: HomeNet-0042"
          "bootRepair: none"
          "lastError:"
          "probe: off"
          "cableProbe: unknown"
          "wifiProbe: unknown"
          "cableDemoted: false" ],
        Client.readable Status (Answered response)
    )

[<Fact>]
let ``readable: the snapshot has one line for every field of the status`` () =
    let fields =
        Microsoft.FSharp.Reflection.FSharpType.GetRecordFields typeof<StatusSnapshot>

    Assert.Equal(fields.Length, (Client.statusLines sampleStatus).Length)

[<Fact>]
let ``readable: the snapshot is printed for status only`` () =
    let response: Response =
        { Response.ok "paused: no Wi-Fi or ICS action until 'resume' or a restart of Windows." with
            Status = Some sampleStatus }

    Assert.Equal<string list>(
        [ "paused: no Wi-Fi or ICS action until 'resume' or a restart of Windows." ],
        Client.readable Pause (Answered response)
    )
