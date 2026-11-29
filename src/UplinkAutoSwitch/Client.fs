namespace UplinkAutoSwitch.App

open System
open System.Diagnostics
open System.Globalization
open UplinkAutoSwitch
open UplinkAutoSwitch.Ipc

/// What became of a request sent to the service.
type ClientOutcome =
    /// The service answered: with ok, or with an error of its own.
    | Answered of Response
    /// No answer. code is not-running, timeout, disconnected or access-denied.
    | NoAnswer of code: string * message: string

/// The "code" of an outcome without an answer, in the JSON line and in the messages.
module ClientCode =
    [<Literal>]
    let NotRunning = "not-running"

    [<Literal>]
    let Timeout = "timeout"

    [<Literal>]
    let Disconnected = "disconnected"

    [<Literal>]
    let AccessDenied = "access-denied"

/// The commands that talk to the service: status, ics on | off | auto, pause, resume and
/// shutdown cancel. DESIGN.md, section 12.
module Client =
    /// 0 the service answered ok; 1 it answered with an error; 2 it answered "unauthorized" (an
    /// elevated prompt is needed); 3 it cannot be reached; 5 access to the pipe was denied.
    let exitCode (outcome: ClientOutcome) : int =
        match outcome with
        | Answered response when response.Ok -> 0
        | Answered response when response.Code = ResponseCode.Unauthorized -> 2
        | Answered _ -> 1
        | NoAnswer(code, _) when code = ClientCode.AccessDenied -> 5
        | NoAnswer _ -> 3

    /// The one line of --json: the answer of the service, or an object of the same shape with
    /// "ok":false, the code and a message when there is no answer.
    let jsonLine (outcome: ClientOutcome) : string =
        match outcome with
        | Answered response -> Protocol.encodeResponse response
        | NoAnswer(code, message) -> Protocol.encodeResponse (Response.error code message)

    let private number (value: float) : string =
        value.ToString("0.###", CultureInfo.InvariantCulture)

    let private optional (value: float option) : string =
        match value with
        | Some seconds -> number seconds
        | None -> "-"

    /// "public=[...] private=[...]", plus the connections the read examined when it examined
    /// more than the ones that share.
    let icsText (ics: IcsState) : string =
        let more =
            ics.Listed
            |> List.exists (fun name -> not (List.contains name ics.Public || List.contains name ics.Private))

        if more then
            sprintf "%s listed=[%s]" (IcsState.describe ics) (String.Join(",", ics.Listed))
        else
            IcsState.describe ics

    /// The fields of the snapshot, one per line, with the names they have in the JSON answer.
    let statusLines (status: StatusSnapshot) : string list =
        [ sprintf "version: %s" status.Version
          sprintf "uptime: %s" (number status.Uptime)
          sprintf "mode: %s" status.Mode
          sprintf "holdActive: %b" status.HoldActive
          sprintf "holdSessions: %d" status.HoldSessions
          sprintf "confirmedSecondsAgo: %s" (optional status.ConfirmedSecondsAgo)
          sprintf "icsKnown: %b" status.IcsKnown
          sprintf "ics: %s" (icsText status.Ics)
          sprintf "icsAgeSeconds: %s" (optional status.IcsAgeSeconds)
          sprintf "icsError: %s" status.IcsError
          sprintf "uplink: %s" status.Uplink
          sprintf "uplinkStableSeconds: %s" (number status.UplinkStableSeconds)
          sprintf "privateUp: %b" status.PrivateUp
          sprintf "privateSeconds: %s" (number status.PrivateSeconds)
          sprintf "usbState: %s" status.UsbState
          sprintf "wifiDevice: %s" status.WifiDevice
          sprintf "wifiAdapter: %s" status.WifiAdapter
          sprintf "ssid: %s" status.Ssid
          sprintf "bootRepair: %s" status.BootRepair
          sprintf "lastError: %s" status.LastError
          sprintf "probe: %s" status.Probe
          sprintf "cableProbe: %s" status.CableProbe
          sprintf "wifiProbe: %s" status.WifiProbe
          sprintf "cableDemoted: %b" status.CableDemoted ]
        |> List.map (fun line -> line.TrimEnd())

    /// What is printed without --json: the message, the ICS roles the service read, the
    /// connections it switched off, every warning on a line of its own, and for status the
    /// fields of the snapshot. An error starts with "ERROR (<code>): ".
    let readable (request: Request) (outcome: ClientOutcome) : string list =
        match outcome with
        | NoAnswer(code, message) -> [ sprintf "ERROR (%s): %s" code message ]
        | Answered response ->
            [ if response.Ok then
                  yield response.Message
              else
                  yield sprintf "ERROR (%s): %s" response.Code response.Message

              if
                  not response.Ok
                  && response.Code = ResponseCode.Unauthorized
                  && Protocol.requiresAdmin request
              then
                  yield "Run this command from an elevated prompt (Run as administrator)."

              match response.Ics with
              | Some ics -> yield sprintf "ICS: %s" (icsText ics)
              | None -> ()

              if not (List.isEmpty response.Changed) then
                  yield sprintf "Switched off on: %s" (String.Join(", ", response.Changed))

              for warning in response.Warnings do
                  yield sprintf "WARNING: %s" warning

              match request, response.Status with
              | Status, Some status when response.Ok -> yield! statusLines status
              | _ -> () ]

    let private pipePath (pipeName: string) : string = sprintf @"\\.\pipe\%s" pipeName

    let private ofError (pipeName: string) (timeout: TimeSpan) (error: PipeClientError) : ClientOutcome =
        match error with
        | PipeClientError.NotRunning ->
            NoAnswer(
                ClientCode.NotRunning,
                sprintf "the service is not running: there is no pipe %s" (pipePath pipeName)
            )
        | PipeClientError.Timeout ->
            NoAnswer(ClientCode.Timeout, sprintf "the service did not answer within %s s" (number timeout.TotalSeconds))
        | PipeClientError.AccessDenied ->
            NoAnswer(
                ClientCode.AccessDenied,
                sprintf
                    "access to the pipe %s was denied: this account is not admitted on it (use an elevated prompt, or admit the account with install --allow-user <SID>)"
                    (pipePath pipeName)
            )
        | PipeClientError.Disconnected ->
            NoAnswer(ClientCode.Disconnected, "the service closed the connection before answering")
        | PipeClientError.Protocol detail ->
            NoAnswer(ClientCode.Disconnected, sprintf "no usable answer from the service: %s" detail)

    /// Sends one request on a connection of its own and waits for the answer; the time limit
    /// covers the connection and the answer together. verify, when given, receives the process
    /// that serves the pipe once the connection is open: on Error nothing is sent.
    let send
        (pipeName: string)
        (timeout: TimeSpan)
        (verify: (int -> Result<unit, string>) option)
        (request: Request)
        : ClientOutcome =
        let clock = Stopwatch.StartNew()

        match PipeClient.openSession pipeName timeout with
        | Error error -> ofError pipeName timeout error
        | Ok session ->
            use opened = session

            let verified =
                match verify with
                | None -> Ok()
                | Some check ->
                    match opened.ServerProcessId() with
                    | Ok processId -> check processId
                    | Error problem ->
                        Error(sprintf "the process that serves the pipe %s cannot be told (%s)" (pipePath pipeName) problem)

            match verified with
            | Error problem -> NoAnswer(ClientCode.NotRunning, sprintf "%s: nothing was sent" problem)
            | Ok() ->
                match opened.Send(request, timeout - clock.Elapsed) with
                | Ok response -> Answered response
                | Error error -> ofError pipeName timeout error

    /// The check made before a command goes out on the configured pipe name (DESIGN.md,
    /// section 7): the process at the other end must be the one the Service Control Manager
    /// runs for the registered service. Anybody could have created a pipe with that name while
    /// the service was not running.
    let verifyRegisteredService
        (system: ISystem)
        (serviceName: string)
        (pipeName: string)
        (serverProcessId: int)
        : Result<unit, string> =
        let pipe = pipePath pipeName

        match system.QueryService serviceName with
        | Error problem ->
            Error(
                sprintf
                    "the pipe %s is served by process %d, but the service %s cannot be queried (%s)"
                    pipe
                    serverProcessId
                    serviceName
                    problem
            )
        | Ok None ->
            Error(
                sprintf
                    "the pipe %s is served by process %d, but the service %s is not registered"
                    pipe
                    serverProcessId
                    serviceName
            )
        | Ok(Some info) when info.ProcessId = 0 ->
            Error(
                sprintf
                    "the pipe %s is served by process %d, but the service %s is %s"
                    pipe
                    serverProcessId
                    serviceName
                    (ServiceState.text info.State)
            )
        | Ok(Some info) when info.ProcessId <> serverProcessId ->
            Error(
                sprintf
                    "the pipe %s is served by process %d, which is not the service %s (process %d)"
                    pipe
                    serverProcessId
                    serviceName
                    info.ProcessId
            )
        | Ok(Some _) -> Ok()

    /// Ok when the service of this configuration answers a status request within the time
    /// given. Used by install after it started the service.
    let probe (system: ISystem) (timeout: TimeSpan) (config: AppConfig) : Result<unit, string> =
        let pipeName = config.Settings.PipeName
        let verify = verifyRegisteredService system ServiceIdentity.Name pipeName

        match send pipeName timeout (Some verify) Status with
        | Answered response when response.Ok -> Ok()
        | Answered response -> Error(sprintf "the service answered %s: %s" response.Code response.Message)
        | NoAnswer(_, message) -> Error message

    /// Runs a client command: sends the request, prints the outcome and returns the exit code.
    /// With --pipe the configuration is not read and the pipe is used as it is; without, the
    /// pipe name comes from the configuration and the server process is checked first.
    let run (env: AppEnvironment) (request: Request) (options: ClientOptions) : int =
        let target =
            match options.Pipe with
            | Some pipeName -> Ok(pipeName, None)
            | None ->
                match env.LoadConfig() with
                | Error problem -> Error problem
                | Ok config ->
                    let pipeName = config.Settings.PipeName
                    Ok(pipeName, Some(verifyRegisteredService env.System ServiceIdentity.Name pipeName))

        match target with
        | Error problem ->
            // Not an answer and not an unreachable service: nothing was tried.
            env.Err problem
            env.Err "Nothing was sent to the service."
            2
        | Ok(pipeName, verify) ->
            let outcome = send pipeName (TimeSpan.FromSeconds options.TimeoutSeconds) verify request
            let code = exitCode outcome

            if options.Json then
                env.Out(jsonLine outcome)
            else
                let write = if code = 0 then env.Out else env.Err

                for line in readable request outcome do
                    write line

            code
