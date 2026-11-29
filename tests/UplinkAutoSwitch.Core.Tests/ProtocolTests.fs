/// The line-delimited JSON of the control channel (DESIGN.md, section 7): the exact text of the
/// requests, round trips, what a broken line gives, and the rules for "id" and "v".
module UplinkAutoSwitch.Core.Tests.ProtocolTests

open System
open System.Text.Json
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Core.Tests.Support

let private everyRequest: Request list =
    [ Status
      ShutdownPrepare
      ShutdownConfirm
      ShutdownCancel false
      ShutdownCancel true
      IcsOn
      IcsOff
      IcsAuto
      Pause
      Resume ]

let private sampleStatus: StatusSnapshot =
    { Version = "1.0.0"
      Uptime = 5234.5
      Mode = "manual-off"
      HoldActive = true
      HoldSessions = 2
      ConfirmedSecondsAgo = Some 12.25
      IcsKnown = true
      Ics = IcsState.createListed [ wifi ] [ power ] [ usb; wifi; power ]
      IcsAgeSeconds = Some 3.5
      IcsError = ""
      Uplink = wifi
      UplinkStableSeconds = 77.0
      PrivateUp = true
      PrivateSeconds = 1200.0
      UsbState = "Disconnected"
      WifiDevice = "enabled"
      WifiAdapter = "Up"
      Ssid = home
      BootRepair = "none"
      LastError = "Enable:Wi-Fi 9: simulated"
      Probe = "off"
      CableProbe = "unknown"
      WifiProbe = "unknown"
      CableDemoted = false }

let private isError (result: Result<'T, string>) : bool =
    match result with
    | Ok _ -> false
    | Error _ -> true

/// The names of the properties of a JSON object, in the order they were written.
let private keysOf (json: string) : string list =
    use document = JsonDocument.Parse json
    [ for property in document.RootElement.EnumerateObject() -> property.Name ]

// ---- requests --------------------------------------------------------------------------------------

[<Fact>]
let ``the commands have the names of section 7`` () =
    let names = everyRequest |> List.map Protocol.commandName |> List.distinct

    Assert.Equal<string list>(
        [ "status"
          "shutdown-prepare"
          "shutdown-confirm"
          "shutdown-cancel"
          "ics-on"
          "ics-off"
          "ics-auto"
          "pause"
          "resume" ],
        names
    )

[<Fact>]
let ``the exact text of every request: fields v, cmd and, for a cancel, confirmed`` () =
    let expected: (Request * string) list =
        [ Status, """{"v":1,"cmd":"status"}"""
          ShutdownPrepare, """{"v":1,"cmd":"shutdown-prepare"}"""
          ShutdownConfirm, """{"v":1,"cmd":"shutdown-confirm"}"""
          ShutdownCancel false, """{"v":1,"cmd":"shutdown-cancel","confirmed":false}"""
          ShutdownCancel true, """{"v":1,"cmd":"shutdown-cancel","confirmed":true}"""
          IcsOn, """{"v":1,"cmd":"ics-on"}"""
          IcsOff, """{"v":1,"cmd":"ics-off"}"""
          IcsAuto, """{"v":1,"cmd":"ics-auto"}"""
          Pause, """{"v":1,"cmd":"pause"}"""
          Resume, """{"v":1,"cmd":"resume"}""" ]

    Assert.Equal(everyRequest.Length, expected.Length)

    for request, text in expected do
        Assert.Equal(text, Protocol.encodeRequest request)

[<Fact>]
let ``a numbered request carries id between v and cmd`` () =
    Assert.Equal("""{"v":1,"id":7,"cmd":"status"}""", Protocol.encodeRequestWithId 7 Status)
    Assert.Equal("""{"v":1,"id":0,"cmd":"pause"}""", Protocol.encodeRequestWithId 0 Pause)

    Assert.Equal(
        """{"v":1,"id":2000000000,"cmd":"shutdown-cancel","confirmed":true}""",
        Protocol.encodeRequestWithId 2000000000 (ShutdownCancel true)
    )

    Assert.Equal("""{"v":1,"id":-3,"cmd":"ics-off"}""", Protocol.encodeRequestWithId (-3) IcsOff)

[<Fact>]
let ``a request is one line`` () =
    for request in everyRequest do
        let line = Protocol.encodeRequestWithId 12 request
        Assert.DoesNotContain("\n", line)
        Assert.DoesNotContain("\r", line)

[<Fact>]
let ``every request survives the round trip, numbered or not`` () =
    for request in everyRequest do
        Assert.Equal(Ok request, Protocol.decodeRequest (Protocol.encodeRequest request))
        Assert.Equal(None, Protocol.messageId (Protocol.encodeRequest request))

        for id in [ 0; 1; 41; -7; Int32.MaxValue; Int32.MinValue ] do
            let line = Protocol.encodeRequestWithId id request
            Assert.Equal(Ok request, Protocol.decodeRequest line)
            Assert.Equal(Some id, Protocol.messageId line)

[<Fact>]
let ``a cancel without the confirmed field does not clear a confirmed hold`` () =
    Assert.Equal(Ok(ShutdownCancel false), Protocol.decodeRequest """{"v":1,"cmd":"shutdown-cancel"}""")
    Assert.Equal(Ok(ShutdownCancel false), Protocol.decodeRequest """{"cmd":"shutdown-cancel","confirmed":false}""")
    Assert.Equal(Ok(ShutdownCancel true), Protocol.decodeRequest """{"confirmed":true,"cmd":"shutdown-cancel"}""")

[<Fact>]
let ``the fields of a request can come in any order and v can be missing`` () =
    Assert.Equal(Ok Status, Protocol.decodeRequest """{"cmd":"status"}""")
    Assert.Equal(Ok ShutdownPrepare, Protocol.decodeRequest """{"cmd":"shutdown-prepare","id":4,"v":1}""")
    Assert.Equal(Some 4, Protocol.messageId """{"cmd":"shutdown-prepare","id":4,"v":1}""")
    Assert.Equal(Ok IcsOn, Protocol.decodeRequest """ { "id" : 9 , "cmd" : "ics-on" } """)

[<Fact>]
let ``only elevated administrators and LocalSystem may send the manual commands`` () =
    for request in [ IcsOn; IcsOff; IcsAuto; Pause; Resume ] do
        Assert.True(Protocol.requiresAdmin request, Protocol.commandName request)

    for request in [ Status; ShutdownPrepare; ShutdownConfirm; ShutdownCancel false; ShutdownCancel true ] do
        Assert.False(Protocol.requiresAdmin request, Protocol.commandName request)

// ---- "id" and "v" ----------------------------------------------------------------------------------

[<Fact>]
let ``id is a whole 32-bit number however it is written`` () =
    let cases: (string * int) list =
        [ "7", 7
          "7.0", 7
          "7e0", 7
          "0.7e1", 7
          "1e3", 1000
          "0", 0
          "-5", -5
          "2147483647", Int32.MaxValue
          "-2147483648", Int32.MinValue
          "2147483647.0", Int32.MaxValue ]

    for text, expected in cases do
        let line = sprintf """{"v":1,"id":%s,"cmd":"status"}""" text
        Assert.Equal(Some expected, Protocol.messageId line)
        Assert.Equal(Ok Status, Protocol.decodeRequest line)

[<Fact>]
let ``an id that cannot be repeated as it is makes the request invalid and has no number to echo`` () =
    let bad: string list =
        [ "1.9"
          "99999999999"
          "2147483648"
          "-2147483649"
          "2147483647.5"
          "1764360000000"
          "1e999"
          "\"x\""
          "\"7\""
          "true"
          "[7]"
          "{}" ]

    for text in bad do
        let line = sprintf """{"v":1,"id":%s,"cmd":"status"}""" text
        Assert.True(isError (Protocol.decodeRequest line), sprintf "id %s was accepted" text)
        Assert.Equal(None, Protocol.messageId line)

[<Fact>]
let ``v must be 1 when it is there`` () =
    for text in [ "1"; "1.0"; "1e0" ] do
        Assert.Equal(Ok Status, Protocol.decodeRequest (sprintf """{"v":%s,"cmd":"status"}""" text))

    for text in [ "2"; "0"; "1.5"; "-1"; "\"1\""; "true"; "[1]" ] do
        Assert.True(
            isError (Protocol.decodeRequest (sprintf """{"v":%s,"cmd":"status"}""" text)),
            sprintf "version %s was accepted" text
        )

    Assert.Equal(1, Protocol.Version)

// ---- broken lines ----------------------------------------------------------------------------------

[<Fact>]
let ``a line that is not a request gives an error, never an exception`` () =
    let lines: string list =
        [ ""
          "   "
          "status"
          "{"
          "{\"cmd\":\"status\""
          "[1,2]"
          "42"
          "\"status\""
          "null"
          "{}"
          """{"v":1}"""
          """{"cmd":5}"""
          """{"cmd":null}"""
          """{"cmd":["status"]}"""
          """{"cmd":"bogus"}"""
          """{"cmd":""}"""
          """{"command":"status"}""" ]

    for line in lines do
        Assert.True(isError (Protocol.decodeRequest line), sprintf "accepted: %s" line)
        Assert.True(isError (Protocol.decodeResponse line), sprintf "accepted as a response: %s" line)
        // messageId never throws either.
        Protocol.messageId line |> ignore

[<Fact>]
let ``an unknown command is not echoed whole into the error`` () =
    let name = String('x', 60000)

    match Protocol.decodeRequest (sprintf """{"v":1,"cmd":"%s"}""" name) with
    | Ok request -> Assert.Fail(sprintf "accepted as %A" request)
    | Error message -> Assert.True(message.Length < 200, sprintf "the error is %d characters long" message.Length)

[<Fact>]
let ``a null line gives an error or no number, never an exception`` () =
    let nothing: string = null
    Assert.True(isError (Protocol.decodeRequest nothing))
    Assert.True(isError (Protocol.decodeResponse nothing))
    Assert.Equal(None, Protocol.messageId nothing)

[<Fact>]
let ``an unpaired surrogate escape never makes the decoders throw`` () =
    let requests: string list =
        [ """{"cmd":"\ud800"}"""
          """{"\udc00":1}"""
          """{"v":1,"id":8,"cmd":"status","\udc00":1}"""
          """{"\ud800":1,"v":1,"id":8,"cmd":"status"}"""
          """{"v":1,"id":8,"cmd":"shutdown-cancel","confirmed":true,"x":"\udfff"}"""
          """{"cmd":"status\ud83d"}""" ]

    for line in requests do
        // Whatever the answer, it must be a value.
        Protocol.decodeRequest line |> ignore
        Protocol.messageId line |> ignore
        Protocol.decodeResponse line |> ignore

    Assert.True(isError (Protocol.decodeRequest """{"cmd":"\ud800"}"""))
    Assert.True(isError (Protocol.decodeRequest """{"\udc00":1}"""))

    let responses: string list =
        [ """{"ok":true,"code":"ok","changed":["\ud800"]}"""
          """{"ok":true,"code":"ok","message":"\udc00"}"""
          """{"ok":true,"code":"\ud800"}"""
          """{"ok":true,"code":"ok","warnings":["fine","\ud800"]}"""
          """{"ok":true,"code":"ok","ics":{"public":["\ud800"],"private":[]}}"""
          """{"ok":true,"code":"ok","status":{"mode":"\ud800"}}"""
          """{"ok":true,"code":"ok","status":{"\udc00":1,"mode":"auto"}}"""
          """{"\udc00":1,"ok":true,"code":"ok"}""" ]

    for line in responses do
        Protocol.decodeResponse line |> ignore
        Protocol.messageId line |> ignore

// ---- responses -------------------------------------------------------------------------------------

[<Fact>]
let ``the response codes are those of section 7`` () =
    Assert.Equal("ok", ResponseCode.Ok)
    Assert.Equal("unauthorized", ResponseCode.Unauthorized)
    Assert.Equal("bad-request", ResponseCode.BadRequest)
    Assert.Equal("ics-unknown", ResponseCode.IcsUnknown)
    Assert.Equal("ics-failed", ResponseCode.IcsFailed)
    Assert.Equal("hold-active", ResponseCode.HoldActive)
    Assert.Equal("no-uplink", ResponseCode.NoUplink)
    Assert.Equal("not-prepared", ResponseCode.NotPrepared)
    Assert.Equal("internal", ResponseCode.Internal)

[<Fact>]
let ``the exact text of a response without optional parts`` () =
    Assert.Equal(
        """{"v":1,"ok":true,"code":"ok","message":"done","ics":null,"changed":[],"status":null}""",
        Protocol.encodeResponse (Response.ok "done")
    )

    Assert.Equal(
        """{"v":1,"id":5,"ok":false,"code":"hold-active","message":"no","ics":null,"changed":[],"status":null}""",
        Protocol.encodeResponseWithId (Some 5) (Response.error ResponseCode.HoldActive "no")
    )

    Assert.Equal(
        Protocol.encodeResponse (Response.ok "done"),
        Protocol.encodeResponseWithId None (Response.ok "done")
    )

[<Fact>]
let ``the exact text of a response with roles, changed connections and warnings`` () =
    let response =
        { Response.error ResponseCode.IcsFailed "still on" with
            Ics = Some(IcsState.create [ wifi ] [ power ])
            Changed = [ power; wifi ]
            Warnings = [ "first"; "second" ] }

    Assert.Equal(
        """{"v":1,"id":-1,"ok":false,"code":"ics-failed","message":"still on","ics":{"public":["Wi-Fi 9"],"private":["Ethernet_Private"]},"changed":["Ethernet_Private","Wi-Fi 9"],"warnings":["first","second"],"status":null}""",
        Protocol.encodeResponseWithId (Some(-1)) response
    )

[<Fact>]
let ``listed is written only when it names connections that have no role`` () =
    let rolesOnly = { Response.ok "x" with Ics = Some(IcsState.create [ usb ] [ power ]) }
    Assert.DoesNotContain("listed", Protocol.encodeResponse rolesOnly)

    let offButListed = { Response.ok "x" with Ics = Some(IcsState.createListed [] [] [ usb; power ]) }

    Assert.Contains(
        """"ics":{"public":[],"private":[],"listed":["Ethernet_Private","Ethernet_Uplink"]}""",
        Protocol.encodeResponse offButListed
    )

    let oneMore = { Response.ok "x" with Ics = Some(IcsState.createListed [ usb ] [ power ] [ wifi ]) }

    Assert.Contains(
        """"listed":["Ethernet_Private","Ethernet_Uplink","Wi-Fi 9"]""",
        Protocol.encodeResponse oneMore
    )

    for response in [ rolesOnly; offButListed; oneMore ] do
        Assert.Equal(Ok response, Protocol.decodeResponse (Protocol.encodeResponse response))

[<Fact>]
let ``warnings is written only when there is one`` () =
    let quiet = Response.ok "x"
    Assert.DoesNotContain("warnings", Protocol.encodeResponse quiet)
    Assert.Equal<string list>([ "v"; "ok"; "code"; "message"; "ics"; "changed"; "status" ], keysOf (Protocol.encodeResponse quiet))

    let noisy = { quiet with Warnings = [ "the marker ManualOff could not be written" ] }

    Assert.Equal<string list>(
        [ "v"; "id"; "ok"; "code"; "message"; "ics"; "changed"; "warnings"; "status" ],
        keysOf (Protocol.encodeResponseWithId (Some 3) noisy)
    )

    Assert.Equal(Ok noisy, Protocol.decodeResponse (Protocol.encodeResponse noisy))
    Assert.Equal(Ok quiet, Protocol.decodeResponse (Protocol.encodeResponse quiet))

[<Fact>]
let ``responses survive the round trip with and without roles, status and number`` () =
    let responses: Response list =
        [ Response.ok "plain"
          Response.error ResponseCode.Unauthorized "'ics-on' needs an elevated prompt (administrator)."
          Response.error ResponseCode.BadRequest "the request is not valid JSON"
          { Response.ok "with roles" with Ics = Some(IcsState.create [ usb ] [ power ]) }
          { Response.ok "off" with Ics = Some IcsState.off }
          { Response.ok "listed" with Ics = Some(IcsState.createListed [] [] [ usb; wifi; power ]) }
          { Response.ok "changed" with Changed = [ power; usb ] }
          { Response.ok "warned" with Warnings = [ "one"; "two" ] }
          { Response.ok "status" with Status = Some sampleStatus }
          { Response.ok "status without optional numbers" with
              Status =
                  Some
                      { sampleStatus with
                          ConfirmedSecondsAgo = None
                          IcsAgeSeconds = None
                          IcsKnown = false
                          Ics = IcsState.off
                          IcsError = "simulated COM failure 0x80070005"
                          Mode = "starting"
                          UplinkStableSeconds = -1.0
                          Uplink = "" } }
          { Response.error ResponseCode.IcsFailed "everything at once: \"quotes\", a backslash \\ and accents \u00e0\u00e8\u00ec\u00f2\u00f9" with
              Ics = Some(IcsState.createListed [ wifi ] [ power ] [ usb ])
              Changed = [ wifi ]
              Warnings = [ "w" ]
              Status = Some sampleStatus } ]

    for response in responses do
        let plain = Protocol.encodeResponse response
        Assert.Equal(Ok response, Protocol.decodeResponse plain)
        Assert.Equal(None, Protocol.messageId plain)
        Assert.DoesNotContain("\n", plain)

        let numbered = Protocol.encodeResponseWithId (Some 77) response
        Assert.Equal(Ok response, Protocol.decodeResponse numbered)
        Assert.Equal(Some 77, Protocol.messageId numbered)

[<Fact>]
let ``the status carries the fields the scripts read`` () =
    let json = Protocol.encodeResponse { Response.ok "status" with Status = Some sampleStatus }
    use document = JsonDocument.Parse json
    let status = document.RootElement.GetProperty "status"
    Assert.Equal("manual-off", status.GetProperty("mode").GetString())
    Assert.True(status.GetProperty("icsKnown").GetBoolean())
    Assert.Equal("", status.GetProperty("icsError").GetString())
    Assert.True(status.GetProperty("holdActive").GetBoolean())
    Assert.Equal(2, status.GetProperty("holdSessions").GetInt32())
    Assert.Equal(12.25, status.GetProperty("confirmedSecondsAgo").GetDouble())
    Assert.Equal("Wi-Fi 9", status.GetProperty("ics").GetProperty("public").[0].GetString())
    Assert.Equal("Ethernet_Private", status.GetProperty("ics").GetProperty("private").[0].GetString())
    Assert.Equal(3, status.GetProperty("ics").GetProperty("listed").GetArrayLength())
    Assert.Equal(5234.5, status.GetProperty("uptime").GetDouble())
    Assert.Equal("1.0.0", status.GetProperty("version").GetString())

[<Fact>]
let ``a response needs ok and code, and tolerates everything else missing`` () =
    Assert.True(isError (Protocol.decodeResponse """{"code":"ok"}"""))
    Assert.True(isError (Protocol.decodeResponse """{"ok":true}"""))
    Assert.True(isError (Protocol.decodeResponse """{"ok":"true","code":"ok"}"""))
    Assert.True(isError (Protocol.decodeResponse """{"ok":true,"code":7}"""))

    Assert.Equal(Ok(Response.ok ""), Protocol.decodeResponse """{"ok":true,"code":"ok"}""")

    Assert.Equal(
        Ok(Response.error ResponseCode.Internal "boom"),
        Protocol.decodeResponse """{"ok":false,"code":"internal","message":"boom","unknown":{"deep":[1,2,3]}}"""
    )

[<Fact>]
let ``a response written by Windows PowerShell ConvertTo-Json -Compress decodes the same`` () =
    // Keys in the order a hashtable happens to give them, apostrophes and angle brackets
    // escaped the way the serializer of PowerShell 5.1 escapes them.
    let line =
        """{"status":null,"changed":["Ethernet_Private","Wi-Fi 9"],"message":"ICS switched off; it's <verified> & held","ics":{"private":[],"public":[]},"code":"ok","id":3,"ok":true,"v":1}"""

    let expected =
        { Response.ok "ICS switched off; it's <verified> & held" with
            Ics = Some IcsState.off
            Changed = [ power; wifi ] }

    Assert.Equal(Ok expected, Protocol.decodeResponse line)
    Assert.Equal(Some 3, Protocol.messageId line)

    let withStatus =
        """{"warnings":["the restart of Ethernet_Private failed"],"ok":false,"status":{"ssid":"HomeNet-0042","lastError":"","wifiAdapter":"Up","holdSessions":1,"ics":{"listed":["Ethernet_Uplink","Wi-Fi 9","Ethernet_Private"],"public":["Wi-Fi 9"],"private":["Ethernet_Private"]},"mode":"auto","uptime":5000.0,"icsKnown":true,"holdActive":true,"confirmedSecondsAgo":null,"icsAgeSeconds":2,"icsError":"","uplink":"Wi-Fi 9","uplinkStableSeconds":1E+2,"privateUp":true,"privateSeconds":60,"usbState":"Disconnected","wifiDevice":"enabled","bootRepair":"none","version":"1.0.0"},"code":"ics-failed","message":"","ics":null,"changed":[],"v":1}"""

    match Protocol.decodeResponse withStatus with
    | Error message -> Assert.Fail message
    | Ok response ->
        Assert.False(response.Ok)
        Assert.Equal("ics-failed", response.Code)
        Assert.Equal(None, response.Ics)
        Assert.Equal<string list>([ "the restart of Ethernet_Private failed" ], response.Warnings)
        let status = statusOf response
        Assert.Equal("auto", status.Mode)
        Assert.Equal(5000.0, status.Uptime)
        Assert.Equal(1, status.HoldSessions)
        Assert.True(status.HoldActive)
        Assert.Equal(None, status.ConfirmedSecondsAgo)
        Assert.Equal(Some 2.0, status.IcsAgeSeconds)
        Assert.Equal(100.0, status.UplinkStableSeconds)
        Assert.Equal(IcsState.createListed [ wifi ] [ power ] [ usb ], status.Ics)
        Assert.Equal(home, status.Ssid)
        Assert.Equal(None, Protocol.messageId withStatus)
