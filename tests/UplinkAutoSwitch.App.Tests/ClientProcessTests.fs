/// The built UplinkAutoSwitch.exe as a child process: what the scripts start. It is only ever
/// started as a client of a fake service of these tests (--pipe with a random name), or to
/// print its help or version, or for the read-only 'check'. Support.runExecutable refuses
/// anything else, and every child has a time limit after which it is killed.
module UplinkAutoSwitch.App.Tests.ClientProcessTests

open System
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.App.Tests.Support

let private decoded (line: string) : Response =
    match Protocol.decodeResponse line with
    | Ok response -> response
    | Error problem -> failwithf "not an answer (%s): %s" problem line

[<Fact>]
let ``the executable is built next to the tests`` () =
    Assert.True(IO.File.Exists executablePath, executablePath)

[<Fact>]
let ``--version prints the name and the version`` () =
    within 60.0 (fun _ ->
        let outcome = runExecutable [ "--version" ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Equal<string list>([ sprintf "UplinkAutoSwitch %s" AppVersion.text ], outcome.Out)
        Assert.Empty outcome.Err)

[<Fact>]
let ``--help prints the usage text on standard output and returns 0`` () =
    within 60.0 (fun _ ->
        let outcome = runExecutable [ "--help" ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal("UplinkAutoSwitch <command> [options]", List.head outcome.Out)
        Assert.Contains(outcome.Out, fun line -> line.Contains "shutdown cancel")
        Assert.Contains(outcome.Out, fun line -> line.StartsWith "Configuration: " && line.Contains "appsettings.json"))

[<Fact>]
let ``status --json: one line on standard output, the answer of the service, exit code 0`` () =
    within 60.0 (fun scope ->
        let answer: Response =
            { Response.ok "status" with
                Ics = Some sampleStatus.Ics
                Status = Some sampleStatus }

        let pipeName, handler = startFakeService scope (fun _ -> answer)
        let outcome = runExecutable [ "status"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal<string list>([ Protocol.encodeResponse answer ], outcome.Out)
        Assert.Equal<Request list>([ Status ], handler.Requests)
        // The child is another process of the same account, not elevated unless the tests are.
        Assert.Equal(Me.sid, (List.head handler.Identities).Sid)
        Assert.Equal(Me.isElevated, (List.head handler.Identities).IsElevatedAdmin))

[<Fact>]
let ``status without --json: the readable lines on standard output`` () =
    within 60.0 (fun scope ->
        let answer: Response =
            { Response.ok "status" with
                Ics = Some sampleStatus.Ics
                Status = Some sampleStatus }

        let pipeName, _ = startFakeService scope (fun _ -> answer)
        let outcome = runExecutable [ "status"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal<string list>(Client.readable Status (Answered answer), outcome.Out))

[<Fact>]
let ``ics on --json as SetICS.ps1 starts it: the roles the service read back, exit code 0`` () =
    within 60.0 (fun scope ->
        let answer: Response =
            { Response.ok "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private." with
                Ics = Some(IcsState.create [ "Ethernet_Uplink" ] [ "Ethernet_Private" ])
                Warnings = [ "ICS is as requested, but the restart of Ethernet_Private failed: simulated" ] }

        let pipeName, handler = startFakeService scope (fun _ -> answer)
        let outcome = runExecutable [ "ics"; "on"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal(answer, decoded (Assert.Single outcome.Out))
        Assert.Equal<Request list>([ IcsOn ], handler.Requests))

[<Fact>]
let ``ics off --json refused by the service: the answer on one line, exit code 1`` () =
    within 60.0 (fun scope ->
        let refusal =
            Response.error ResponseCode.IcsFailed "ICS could not be switched off: still shared after the change"

        let pipeName, handler = startFakeService scope (fun _ -> refusal)
        let outcome = runExecutable [ "ics"; "off"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(1, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal(refusal, decoded (Assert.Single outcome.Out))
        Assert.Equal<Request list>([ IcsOff ], handler.Requests))

[<Fact>]
let ``ics auto --json answered unauthorized: the answer on one line, exit code 2`` () =
    within 60.0 (fun scope ->
        let refusal =
            Response.error ResponseCode.Unauthorized "'ics-auto' needs an elevated prompt (administrator)."

        let pipeName, _ = startFakeService scope (fun _ -> refusal)
        let outcome = runExecutable [ "ics"; "auto"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(2, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal(refusal, decoded (Assert.Single outcome.Out)))

[<Fact>]
let ``pause without --json answered unauthorized: the lines on standard error, exit code 2`` () =
    within 60.0 (fun scope ->
        let pipeName, _ =
            startFakeService scope (fun _ ->
                Response.error ResponseCode.Unauthorized "'pause' needs an elevated prompt (administrator).")

        let outcome = runExecutable [ "pause"; "--pipe"; pipeName ] 30.0
        Assert.Equal(2, outcome.ExitCode)
        Assert.Empty outcome.Out

        Assert.Equal<string list>(
            [ "ERROR (unauthorized): 'pause' needs an elevated prompt (administrator)."
              "Run this command from an elevated prompt (Run as administrator)." ],
            outcome.Err
        ))

[<Fact>]
let ``shutdown cancel sends the cancel that also withdraws a confirmed shutdown`` () =
    within 60.0 (fun scope ->
        let pipeName, handler =
            startFakeService scope (fun _ -> Response.ok "shutdown hold released; automation resumes.")

        let outcome = runExecutable [ "shutdown"; "cancel"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, outcome.ExitCode)
        Assert.Empty outcome.Err
        Assert.Equal<string list>([ "shutdown hold released; automation resumes." ], outcome.Out)
        Assert.Equal<Request list>([ ShutdownCancel true ], handler.Requests))

[<Fact>]
let ``resume --json with a service that answers too late: timeout on one line, exit code 3`` () =
    within 60.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "too late")
        handler.DelayMilliseconds <- 8000
        let outcome = runExecutable [ "resume"; "--json"; "--timeout"; "1"; "--pipe"; pipeName ] 30.0
        Assert.Equal(3, outcome.ExitCode)
        Assert.Empty outcome.Err
        let answer = decoded (Assert.Single outcome.Out)
        Assert.False answer.Ok
        Assert.Equal("timeout", answer.Code))

[<Fact>]
let ``a wrong option: the reason on standard error, exit code 2, nothing sent`` () =
    within 60.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "must not be asked")
        let outcome = runExecutable [ "status"; "--json"; "--bogus"; "--pipe"; pipeName ] 30.0
        Assert.Equal(2, outcome.ExitCode)
        // Not JSON and not on standard output: the scripts show it as the reason.
        Assert.Empty outcome.Out

        Assert.Equal<string list>(
            [ "UplinkAutoSwitch.exe: unknown option '--bogus'"
              "Usage: UplinkAutoSwitch.exe --help" ],
            outcome.Err
        )

        Assert.Empty handler.Requests)

[<Fact>]
let ``check prints one OK, WARNING or ERROR line for each thing it looks at and changes nothing`` () =
    within 120.0 (fun _ ->
        let outcome = runExecutable [ "check" ] 90.0
        // What it finds depends on this computer; that it reports each topic does not.
        Assert.Contains(outcome.ExitCode, [ 0; 1 ])
        Assert.Empty outcome.Err

        for line in outcome.Out do
            // A topic may be a name with capitals (binPath, once the service is registered).
            Assert.Matches("^(OK     |WARNING|ERROR  ) [A-Za-z ]+: .+", line)

        for topic in [ "configuration"; "executable folder"; "log folder"; "service"; "legacy controller" ] do
            Assert.Contains(outcome.Out, fun line -> line.Substring(8).StartsWith(topic + ": "))

        let errors = outcome.Out |> List.filter (fun line -> line.StartsWith "ERROR")
        Assert.Equal((if List.isEmpty errors then 0 else 1), outcome.ExitCode))

// ---- the built executable, the real pipe, the real engine: only the ports are stand-ins -----

open UplinkAutoSwitch.Ipc

/// Presents every client as an elevated administrator, as a simulated host does: the tests do
/// not run elevated, and the commands under test are reserved to administrators.
type private AdminHandler(inner: IRequestHandler) =
    interface IRequestHandler with
        member _.HandleAsync(identity: ClientIdentity, session: int, request: Request) =
            inner.HandleAsync(
                { identity with
                    IsElevatedAdmin = true },
                session,
                request
            )

        member _.SessionClosed(session: int) : unit = inner.SessionClosed session

/// The composed service on stand-in ports and a new pipe name.
let private startComposed (scope: Scope) (asAdministrator: bool) : string * FakePorts * LineCapture =
    let log = LineCapture()
    let ports = FakePorts(log.Write)
    let pipeName = newPipeName ()

    let settings =
        { TestSettings.settings with
            TickSeconds = 0.05
            AllowedUserSids = [ Me.sid ] }

    let options =
        { ServiceCore.options ports settings pipeName with
            ServerSidForTests = Some Me.sid
            WrapHandler =
                (if asAdministrator then
                     (fun inner -> AdminHandler inner :> IRequestHandler)
                 else
                     id) }

    let core = ServiceCore.createWith ports options log.Write
    scope.Defer(fun () -> (core :> IDisposable).Dispose())

    match core.Start() with
    | Ok() -> pipeName, ports, log
    | Error problem -> failwithf "the composed service did not start: %s" problem

[<Fact>]
let ``manual commands go through the service and report what it really did`` () =
    within 120.0 (fun scope ->
        let pipeName, ports, _ = startComposed scope true

        // ics on: the cable is up, so it becomes the source; the answer carries the roles read back.
        let on = runExecutable [ "ics"; "on"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, on.ExitCode)
        let enabled = decoded (Assert.Single on.Out)
        Assert.True enabled.Ok
        Assert.Equal<string list>([ "Ethernet_Uplink" ], enabled.Ics.Value.Public)
        Assert.Equal<string list>([ "Ethernet_Private" ], enabled.Ics.Value.Private)
        Assert.True(IcsState.isOn ports.Ics, "the stand-in world agrees")

        // ics off: switched off, verified, and kept off.
        let off = runExecutable [ "ics"; "off"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, off.ExitCode)
        let disabled = decoded (Assert.Single off.Out)
        Assert.True disabled.Ok
        Assert.False(IcsState.isOn disabled.Ics.Value)
        Assert.Equal<string list>([ "Ethernet_Private"; "Ethernet_Uplink" ], List.sort disabled.Changed)
        Assert.False(IcsState.isOn ports.Ics)

        // status, readable: the mode says why ICS stays off.
        let status = runExecutable [ "status"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, status.ExitCode)
        Assert.Contains("mode: manual-off", status.Out)
        Assert.Contains("icsKnown: true", status.Out)

        // ics auto, pause, resume: each answered ok by the engine.
        for arguments in [ [ "ics"; "auto" ]; [ "pause" ]; [ "resume" ] ] do
            let outcome = runExecutable (arguments @ [ "--json"; "--pipe"; pipeName ]) 30.0
            Assert.Equal(0, outcome.ExitCode)
            Assert.True (decoded (Assert.Single outcome.Out)).Ok

        let after = runExecutable [ "status"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal("auto", (decoded (Assert.Single after.Out)).Status.Value.Mode))

[<Fact>]
let ``a change that fails is reported as a failure, with the exit code and the state the service read`` () =
    within 120.0 (fun scope ->
        let pipeName, ports, _ = startComposed scope true
        ports.ShareCable()
        ports.IcsFailure <- Some "COMException 0x80070005: simulated"
        let off = runExecutable [ "ics"; "off"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(1, off.ExitCode)
        let answer = decoded (Assert.Single off.Out)
        Assert.False answer.Ok
        Assert.Equal(ResponseCode.IcsUnknown, answer.Code)
        Assert.Contains("COMException 0x80070005: simulated", answer.Message)
        ports.IcsFailure <- None
        Assert.True(IcsState.isOn ports.Ics, "nothing was changed"))

[<Fact>]
let ``without elevation the commands reserved to administrators are refused by the service: exit code 2, nothing changed`` () =
    if not Me.isElevated then
        within 120.0 (fun scope ->
            let pipeName, ports, _ = startComposed scope false
            ports.ShareCable()

            for arguments in [ [ "ics"; "off" ]; [ "ics"; "on" ]; [ "ics"; "auto" ]; [ "pause" ]; [ "resume" ] ] do
                let outcome = runExecutable (arguments @ [ "--json"; "--pipe"; pipeName ]) 30.0
                Assert.Equal(2, outcome.ExitCode)
                let answer = decoded (Assert.Single outcome.Out)
                Assert.False answer.Ok
                Assert.Equal(ResponseCode.Unauthorized, answer.Code)

            Assert.Equal(0, ports.IcsChanges)
            Assert.True(IcsState.isOn ports.Ics)
            // What needs no elevation is served.
            let status = runExecutable [ "status"; "--json"; "--pipe"; pipeName ] 30.0
            Assert.Equal(0, status.ExitCode)
            Assert.Equal("auto", (decoded (Assert.Single status.Out)).Status.Value.Mode))

[<Fact>]
let ``shutdown cancel from the command line withdraws a confirmed shutdown`` () =
    within 120.0 (fun scope ->
        let pipeName, _, _ = startComposed scope false

        match PipeClient.openSession pipeName (seconds 10.0) with
        | Error error -> failwithf "no session: %A" error
        | Ok session ->
            use opened = session

            for request in [ ShutdownPrepare; ShutdownConfirm ] do
                match opened.Send(request, seconds 10.0) with
                | Ok answer -> Assert.True(answer.Ok, answer.Message)
                | Error error -> failwithf "%A" error

        let held = runExecutable [ "status"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.True (decoded (Assert.Single held.Out)).Status.Value.HoldActive

        let cancel = runExecutable [ "shutdown"; "cancel"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.Equal(0, cancel.ExitCode)
        Assert.True (decoded (Assert.Single cancel.Out)).Ok

        let released = runExecutable [ "status"; "--json"; "--pipe"; pipeName ] 30.0
        Assert.False (decoded (Assert.Single released.Out)).Status.Value.HoldActive)
