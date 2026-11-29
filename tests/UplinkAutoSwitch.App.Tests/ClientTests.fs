/// The client commands against a real pipe: a fake service on a random pipe name answers, or
/// nobody does. Run in process, through the same function the executable calls.
module UplinkAutoSwitch.App.Tests.ClientTests

open System
open System.Diagnostics
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.App
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.App.Tests.Support

let private usb = "Ethernet_Uplink"
let private inside = "Ethernet_Private"

let private statusAnswer: Response =
    { Response.ok "status" with
        Ics = Some sampleStatus.Ics
        Status = Some sampleStatus }

let private json (pipeName: string) : ClientOptions =
    { Json = true
      Pipe = Some pipeName
      TimeoutSeconds = 10.0 }

let private plain (pipeName: string) : ClientOptions =
    { Json = false
      Pipe = Some pipeName
      TimeoutSeconds = 10.0 }

/// Runs a client command with a captured console. The configuration must not be needed.
let private run (request: Request) (options: ClientOptions) : int * TestConsole =
    let console = TestConsole()

    let env =
        { testEnvironment (FakeSystem()) console with
            LoadConfig = (fun () -> failwith "the configuration must not be read with --pipe") }

    Client.run env request options, console

/// The only line on standard output, decoded.
let private onlyJson (console: TestConsole) : Response =
    Assert.Empty console.Err
    let line = Assert.Single console.Out

    match Protocol.decodeResponse line with
    | Ok response -> response
    | Error problem -> failwithf "the line is not an answer (%s): %s" problem line

// ---- an answer -----------------------------------------------------------------------------

[<Fact>]
let ``status with --json prints exactly one line, the answer of the service, and returns 0`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> statusAnswer)
        let code, console = run Status (json pipeName)
        Assert.Equal(0, code)
        Assert.Empty console.Err
        Assert.Equal<string list>([ Protocol.encodeResponse statusAnswer ], console.Out)
        Assert.Equal<Request list>([ Status ], handler.Requests))

[<Fact>]
let ``every command sends its own request`` () =
    within 60.0 (fun scope ->
        let pipeName, handler =
            startFakeService scope (fun request -> Response.ok (Protocol.commandName request))

        let commands =
            [ Status
              IcsOn
              IcsOff
              IcsAuto
              Pause
              Resume
              ShutdownCancel true ]

        for request in commands do
            let code, console = run request (json pipeName)
            Assert.Equal(0, code)
            Assert.Equal(Protocol.commandName request, (onlyJson console).Message)

        // shutdown cancel went out with "confirmed": true, the recovery form.
        Assert.Equal<Request list>(commands, handler.Requests))

[<Fact>]
let ``an error answer is printed as it came and returns 1`` () =
    within 30.0 (fun scope ->
        let refusal =
            { Response.error ResponseCode.IcsFailed "ICS could not be enabled: verification failed" with
                Ics = Some(IcsState.create [ "Wi-Fi 9" ] [ inside ]) }

        let pipeName, _ = startFakeService scope (fun _ -> refusal)
        let code, console = run IcsOn (json pipeName)
        Assert.Equal(1, code)
        Assert.Equal(refusal, onlyJson console)
        Assert.Equal<string list>([ Protocol.encodeResponse refusal ], console.Out))

[<Fact>]
let ``an unauthorized answer returns 2 and its JSON line is the answer itself`` () =
    within 30.0 (fun scope ->
        let refusal =
            Response.error ResponseCode.Unauthorized "'ics-off' needs an elevated prompt (administrator)."

        let pipeName, _ = startFakeService scope (fun _ -> refusal)
        let code, console = run IcsOff (json pipeName)
        Assert.Equal(2, code)
        Assert.Equal(refusal, onlyJson console))

[<Fact>]
let ``without --json an ok answer goes to standard output: message, roles, warnings`` () =
    within 30.0 (fun scope ->
        let answer =
            { Response.ok "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private." with
                Ics = Some(IcsState.create [ usb ] [ inside ])
                Warnings = [ "ICS is as requested, but the restart of Ethernet_Private failed: simulated" ]
                Status = Some sampleStatus }

        let pipeName, _ = startFakeService scope (fun _ -> answer)
        let code, console = run IcsOn (plain pipeName)
        Assert.Equal(0, code)
        Assert.Empty console.Err

        Assert.Equal<string list>(
            [ "ICS enabled and verified: Ethernet_Uplink -> Ethernet_Private."
              "ICS: public=[Ethernet_Uplink] private=[Ethernet_Private]"
              "WARNING: ICS is as requested, but the restart of Ethernet_Private failed: simulated" ],
            console.Out
        ))

[<Fact>]
let ``without --json status prints the snapshot`` () =
    within 30.0 (fun scope ->
        let pipeName, _ = startFakeService scope (fun _ -> statusAnswer)
        let code, console = run Status (plain pipeName)
        Assert.Equal(0, code)
        Assert.Equal<string list>(Client.readable Status (Answered statusAnswer), console.Out)
        Assert.Contains("mode: auto", console.Out)
        Assert.Contains("ssid: HomeNet-0042", console.Out))

[<Fact>]
let ``without --json an error goes to standard error and nothing to standard output`` () =
    within 30.0 (fun scope ->
        let pipeName, _ =
            startFakeService scope (fun _ ->
                Response.error ResponseCode.Unauthorized "'pause' needs an elevated prompt (administrator).")

        let code, console = run Pause (plain pipeName)
        Assert.Equal(2, code)
        Assert.Empty console.Out

        Assert.Equal<string list>(
            [ "ERROR (unauthorized): 'pause' needs an elevated prompt (administrator)."
              "Run this command from an elevated prompt (Run as administrator)." ],
            console.Err
        ))

// ---- no answer -----------------------------------------------------------------------------

[<Fact>]
let ``no pipe with that name: not-running, exit code 3, at once`` () =
    within 30.0 (fun _ ->
        let pipeName = newPipeName ()
        let clock = Stopwatch.StartNew()
        let code, console = run IcsOn (json pipeName)
        Assert.Equal(3, code)
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds 5.0, "a service that is not running is not waited for")

        Assert.Equal<string list>(
            [ sprintf
                  "{\"v\":1,\"ok\":false,\"code\":\"not-running\",\"message\":\"the service is not running: there is no pipe \\\\\\\\.\\\\pipe\\\\%s\",\"ics\":null,\"changed\":[],\"status\":null}"
                  pipeName ],
            console.Out
        )

        Assert.Empty console.Err)

[<Fact>]
let ``no pipe with that name, without --json: one ERROR line on standard error`` () =
    within 30.0 (fun _ ->
        let pipeName = newPipeName ()
        let code, console = run Status (plain pipeName)
        Assert.Equal(3, code)
        Assert.Empty console.Out

        Assert.Equal<string list>(
            [ sprintf @"ERROR (not-running): the service is not running: there is no pipe \\.\pipe\%s" pipeName ],
            console.Err
        ))

[<Fact>]
let ``a service that does not answer in time: timeout, exit code 3, after the time given`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "too late")
        handler.DelayMilliseconds <- 8000
        let clock = Stopwatch.StartNew()

        let code, console =
            run
                IcsOff
                { json pipeName with
                    TimeoutSeconds = 1.0 }

        let elapsed = clock.Elapsed
        Assert.Equal(3, code)
        Assert.InRange(elapsed.TotalSeconds, 0.9, 6.0)

        Assert.Equal<string list>(
            [ "{\"v\":1,\"ok\":false,\"code\":\"timeout\",\"message\":\"the service did not answer within 1 s\",\"ics\":null,\"changed\":[],\"status\":null}" ],
            console.Out
        )

        let answer = onlyJson console
        Assert.False answer.Ok
        Assert.Equal("timeout", answer.Code)
        Assert.Equal("the service did not answer within 1 s", answer.Message)
        // The request did reach the service: the client only stopped waiting.
        Assert.Equal<Request list>([ IcsOff ], handler.Requests))

[<Fact>]
let ``a service that closes the connection without answering: disconnected, exit code 3`` () =
    within 30.0 (fun scope ->
        let pipeName = newPipeName ()
        startClosingPipe scope pipeName
        let code, console = run Status (json pipeName)
        Assert.Equal(3, code)

        Assert.Equal<string list>(
            [ "{\"v\":1,\"ok\":false,\"code\":\"disconnected\",\"message\":\"the service closed the connection before answering\",\"ics\":null,\"changed\":[],\"status\":null}" ],
            console.Out
        )

        let answer = onlyJson console
        Assert.False answer.Ok
        Assert.Equal("disconnected", answer.Code)
        Assert.Equal("the service closed the connection before answering", answer.Message))

[<Fact>]
let ``a pipe this account is not admitted on: access-denied, exit code 5`` () =
    // An elevated account is admitted as an administrator: nothing to check then.
    if not Me.isElevated then
        within 30.0 (fun scope ->
            let pipeName = newPipeName ()
            let handler = ScriptedHandler(fun _ -> Response.ok "must not be reached")

            // As the service creates it when no user is admitted: LocalSystem and administrators.
            let options =
                { PipeServerOptions.defaults with
                    PipeName = pipeName
                    AllowedUserSids = [] }

            startPipeServer scope options handler |> ignore
            let code, console = run Status (json pipeName)
            Assert.Equal(5, code)

            Assert.Equal<string list>(
                [ sprintf
                      "{\"v\":1,\"ok\":false,\"code\":\"access-denied\",\"message\":\"access to the pipe \\\\\\\\.\\\\pipe\\\\%s was denied: this account is not admitted on it (use an elevated prompt, or admit the account with install --allow-user \\u003CSID\\u003E)\",\"ics\":null,\"changed\":[],\"status\":null}"
                      pipeName ],
                console.Out
            )

            let answer = onlyJson console
            Assert.False answer.Ok
            Assert.Equal("access-denied", answer.Code)
            Assert.Contains(sprintf @"access to the pipe \\.\pipe\%s was denied" pipeName, answer.Message)
            Assert.Empty handler.Requests

            // And readable: one line on standard error.
            let plainCode, plainConsole = run Status (plain pipeName)
            Assert.Equal(5, plainCode)
            Assert.Empty plainConsole.Out
            Assert.StartsWith("ERROR (access-denied): access to the pipe", Assert.Single plainConsole.Err))

// ---- the configured pipe: is the other end the registered service? -------------------------

/// A command without --pipe: the pipe name comes from the configuration, and the process that
/// serves it must be the one the Service Control Manager runs for the service.
let private runConfigured (system: FakeSystem) (pipeName: string) (request: Request) : int * TestConsole =
    let console = TestConsole()

    let config =
        { testConfig () with
            Settings =
                { TestSettings.settings with
                    PipeName = pipeName } }

    let env =
        { testEnvironment system console with
            LoadConfig = (fun () -> Ok config) }

    let options =
        { Json = true
          Pipe = None
          TimeoutSeconds = 10.0 }

    Client.run env request options, console

let private serviceWithProcess (processId: int) : ServiceInfo =
    { registeredService "\"C:\\Program Files\\UplinkAutoSwitch\\UplinkAutoSwitch.exe\" service" ServiceState.Running with
        ProcessId = processId }

[<Fact>]
let ``on the configured pipe the request goes out when the pipe is served by the process of the registered service`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "resumed.")
        let system = FakeSystem()
        // The fake service lives in this process.
        system.Service <- Some(serviceWithProcess Environment.ProcessId)
        let code, console = runConfigured system pipeName Resume
        Assert.Equal(0, code)
        Assert.Equal("resumed.", (onlyJson console).Message)
        Assert.Equal<Request list>([ Resume ], handler.Requests))

[<Fact>]
let ``on the configured pipe nothing is sent to a process that is not the registered service`` () =
    within 60.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "must not be asked")

        let other = Environment.ProcessId + 4
        let stopped = registeredService "\"C:\\x\\UplinkAutoSwitch.exe\" service" ServiceState.Stopped

        let cases: (string * (FakeSystem -> unit) * string) list =
            [ ("another process serves the pipe",
               (fun system -> system.Service <- Some(serviceWithProcess other)),
               sprintf "which is not the service UplinkAutoSwitch (process %d)" other)
              ("the service is not registered", (fun system -> system.Service <- None), "is not registered")
              ("the service is stopped",
               (fun system -> system.Service <- Some stopped),
               "but the service UplinkAutoSwitch is stopped")
              ("the service cannot be queried",
               (fun system -> system.QueryError <- Some "access denied (test)"),
               "cannot be queried (access denied (test))") ]

        for name, arrange, expected in cases do
            let system = FakeSystem()
            arrange system
            let code, console = runConfigured system pipeName IcsOn
            Assert.True((code = 3), name)
            let answer = onlyJson console
            Assert.False answer.Ok
            Assert.Equal("not-running", answer.Code)
            Assert.Contains(sprintf @"the pipe \\.\pipe\%s is served by process %d" pipeName Environment.ProcessId, answer.Message)
            Assert.Contains(expected, answer.Message)
            Assert.EndsWith(": nothing was sent", answer.Message)

        Assert.Empty handler.Requests)

[<Fact>]
let ``with --pipe the same name is used as it is, whoever serves it`` () =
    within 30.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> Response.ok "paused.")
        // No service is registered at all: an explicit pipe name is for tests and diagnosis.
        let code, console = run Pause (json pipeName)
        Assert.Equal(0, code)
        Assert.Equal("paused.", (onlyJson console).Message)
        Assert.Equal<Request list>([ Pause ], handler.Requests))

[<Fact>]
let ``on the configured pipe a service that is not running is reported as such`` () =
    within 30.0 (fun _ ->
        let code, console = runConfigured (FakeSystem()) (newPipeName ()) Status
        Assert.Equal(3, code)
        Assert.Equal("not-running", (onlyJson console).Code))

[<Fact>]
let ``without --pipe a configuration that is not valid stops the command: exit code 2, nothing sent, nothing on standard output`` () =
    let console = TestConsole()

    let env =
        { testEnvironment (FakeSystem()) console with
            LoadConfig = (fun () -> Error "The configuration C:\\x\\appsettings.json is not valid: TickSeconds must be greater than zero.") }

    let options =
        { Json = true
          Pipe = None
          TimeoutSeconds = 10.0 }

    Assert.Equal(2, Client.run env IcsOn options)
    Assert.Empty console.Out

    Assert.Equal<string list>(
        [ "The configuration C:\\x\\appsettings.json is not valid: TickSeconds must be greater than zero."
          "Nothing was sent to the service." ],
        console.Err
    )

// ---- the probe install uses ----------------------------------------------------------------

[<Fact>]
let ``the probe is ok only when the registered service answers a status request`` () =
    within 60.0 (fun scope ->
        let pipeName, handler = startFakeService scope (fun _ -> statusAnswer)

        let config =
            { testConfig () with
                Settings =
                    { TestSettings.settings with
                        PipeName = pipeName } }

        let system = FakeSystem()
        system.Service <- Some(serviceWithProcess Environment.ProcessId)
        Assert.Equal(Ok(), Client.probe system (seconds 5.0) config)
        Assert.Equal<Request list>([ Status ], handler.Requests)

        // Somebody else on the pipe name: not the service.
        system.Service <- Some(serviceWithProcess (Environment.ProcessId + 4))

        match Client.probe system (seconds 5.0) config with
        | Ok() -> failwith "a foreign server passed the probe"
        | Error problem -> Assert.Contains("which is not the service", problem)

        // No pipe at all.
        let missing =
            { config with
                Settings =
                    { config.Settings with
                        PipeName = newPipeName () } }

        match Client.probe system (seconds 5.0) missing with
        | Ok() -> failwith "a missing pipe passed the probe"
        | Error problem -> Assert.Contains("the service is not running", problem))
