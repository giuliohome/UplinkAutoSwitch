/// SetICS.ps1 and UnsetICS.ps1 with the real executable: the functions of the two scripts
/// (never their body, which needs an elevated prompt and the real service) run in Windows
/// PowerShell 5.1 and start the built UplinkAutoSwitch.exe against the composed service on
/// stand-in ports and a pipe of the tests. What the scripts print must be what really happened.
module UplinkAutoSwitch.App.Tests.WrapperScriptTests

open System
open System.IO
open System.Threading.Tasks
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.App.Tests.Support

/// Presents every client as an elevated administrator, as a simulated host does: the tests do
/// not run elevated, and what the scripts ask for is reserved to administrators.
type private AdminHandler(inner: IRequestHandler) =
    interface IRequestHandler with
        member _.HandleAsync(identity: ClientIdentity, session: int, request: Request) : Task<Response> =
            inner.HandleAsync(
                { identity with
                    IsElevatedAdmin = true },
                session,
                request
            )

        member _.SessionClosed(session: int) : unit = inner.SessionClosed session

/// The composed service on stand-in ports and a new pipe name.
let private startComposed (scope: Scope) (asAdministrator: bool) : string * FakePorts =
    let ports = FakePorts(ignore)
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

    let core = ServiceCore.createWith ports options ignore
    scope.Defer(fun () -> (core :> IDisposable).Dispose())

    match core.Start() with
    | Ok() -> pipeName, ports
    | Error problem -> failwithf "the composed service did not start: %s" problem

let private staysOff =
    "|Resta spento finche' non esegui SetICS.ps1 o 'UplinkAutoSwitch.exe ics auto', o fino al riavvio di Windows."

[<Fact>]
let ``the scripts and the shell they run in are next to the tests`` () =
    Assert.True(File.Exists windowsPowerShellPath, windowsPowerShellPath)

    for script in [ "SetICS.ps1"; "UnsetICS.ps1" ] do
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "scripts", script)), script)

[<Fact>]
let ``SetICS: the script reports the roles the service read back, and the stand-in world agrees`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true
        let outcome = runWrapperFunction "SetICS.ps1" "Invoke-SetIcs" pipeName 60.0
        Assert.Equal<string list>([], outcome.Err)
        Assert.Equal<string list>([ "|ICS attivo e verificato: Ethernet_Uplink -> Ethernet_Private." ], outcome.Out)
        Assert.Equal(0, outcome.ExitCode)
        Assert.Equal<string list>([ "Ethernet_Uplink" ], ports.Ics.Public)
        Assert.Equal<string list>([ "Ethernet_Private" ], ports.Ics.Private))

[<Fact>]
let ``SetICS: a warning of the service becomes a yellow line of the script`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true
        // ICS ends up as asked, but the restart of the private adapter that follows fails.
        ports.RestartFailure <- Some "simulated"
        let outcome = runWrapperFunction "SetICS.ps1" "Invoke-SetIcs" pipeName 60.0

        Assert.Equal<string list>(
            [ "|ICS attivo e verificato: Ethernet_Uplink -> Ethernet_Private."
              "Yellow|ATTENZIONE: ICS is as requested, but the restart of Ethernet_Private failed: simulated" ],
            outcome.Out
        )

        Assert.Equal(0, outcome.ExitCode)
        Assert.True(IcsState.isOn ports.Ics))

[<Fact>]
let ``SetICS: a change that fails is reported in red with the code of the service, exit code 1`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true
        ports.IcsFailure <- Some "COMException 0x80070005: simulated"
        let outcome = runWrapperFunction "SetICS.ps1" "Invoke-SetIcs" pipeName 60.0
        Assert.Equal(1, outcome.ExitCode)

        Assert.Equal<string list>(
            [ "Red|ICS NON attivato (ics-failed): ICS could not be enabled: COMException 0x80070005: simulated" ],
            outcome.Out
        )

        ports.IcsFailure <- None
        Assert.False(IcsState.isOn ports.Ics))

[<Fact>]
let ``SetICS: refused during a shutdown, the script says so in red, exit code 1`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true

        match PipeClient.openSession pipeName (seconds 10.0) with
        | Error error -> failwithf "no session: %A" error
        | Ok session ->
            // The shutdown script is at its final prompt: its connection holds ICS off.
            use opened = session

            match opened.Send(ShutdownPrepare, seconds 10.0) with
            | Ok answer -> Assert.True(answer.Ok, answer.Message)
            | Error error -> failwithf "%A" error

            let outcome = runWrapperFunction "SetICS.ps1" "Invoke-SetIcs" pipeName 60.0
            Assert.Equal(1, outcome.ExitCode)

            Assert.Equal<string list>(
                [ "Red|ICS NON attivato (hold-active): a shutdown is in progress: ICS stays off." ],
                outcome.Out
            )

            Assert.False(IcsState.isOn ports.Ics)
            Assert.Equal(0, ports.IcsChanges))

[<Fact>]
let ``UnsetICS: the script names the connections that were sharing, and the stand-in world agrees`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true
        ports.ShareCable()
        let outcome = runWrapperFunction "UnsetICS.ps1" "Invoke-UnsetIcs" pipeName 60.0
        Assert.Equal<string list>([], outcome.Err)

        Assert.Equal<string list>(
            [ "|ICS spento e verificato. Era attivo su [Ethernet_Uplink, Ethernet_Private]."
              staysOff ],
            outcome.Out
        )

        Assert.Equal(0, outcome.ExitCode)
        Assert.False(IcsState.isOn ports.Ics))

[<Fact>]
let ``UnsetICS: with ICS already off the script says so and the service keeps it off`` () =
    within 120.0 (fun scope ->
        let pipeName, ports = startComposed scope true
        let outcome = runWrapperFunction "UnsetICS.ps1" "Invoke-UnsetIcs" pipeName 60.0
        Assert.Equal<string list>([ "|ICS spento e verificato."; staysOff ], outcome.Out)
        Assert.Equal(0, outcome.ExitCode)
        Assert.Equal(0, ports.IcsChanges)

        match PipeClient.request pipeName (seconds 10.0) Status with
        | Ok answer -> Assert.Equal("manual-off", answer.Status.Value.Mode)
        | Error error -> failwithf "%A" error)

[<Fact>]
let ``both scripts, not elevated: the service refuses, the script says so in red, exit code 2, nothing changed`` () =
    if not Me.isElevated then
        within 120.0 (fun scope ->
            let pipeName, ports = startComposed scope false
            ports.ShareCable()
            let set = runWrapperFunction "SetICS.ps1" "Invoke-SetIcs" pipeName 60.0
            Assert.Equal(2, set.ExitCode)

            Assert.Equal<string list>(
                [ "Red|ICS NON attivato (unauthorized): 'ics-on' needs an elevated prompt (administrator)." ],
                set.Out
            )

            let unset = runWrapperFunction "UnsetICS.ps1" "Invoke-UnsetIcs" pipeName 60.0
            Assert.Equal(2, unset.ExitCode)

            Assert.Equal<string list>(
                [ "Red|ICS NON spento (unauthorized): 'ics-off' needs an elevated prompt (administrator)." ],
                unset.Out
            )

            Assert.Equal(0, ports.IcsChanges)
            Assert.True(IcsState.isOn ports.Ics))
