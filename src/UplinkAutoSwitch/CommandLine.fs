namespace UplinkAutoSwitch.App

open System
open System.Globalization
open System.Text
open UplinkAutoSwitch

/// Options of the commands that talk to the service.
type ClientOptions =
    { /// One line on standard output: the answer as JSON.
      Json: bool
      /// Another pipe name than the configured one. Given explicitly, the check that the pipe
      /// is served by the registered service is skipped.
      Pipe: string option
      /// Seconds to wait for the connection and the answer together.
      TimeoutSeconds: float }

module ClientOptions =
    [<Literal>]
    let DefaultTimeoutSeconds = 60.0

    let defaults: ClientOptions =
        { Json = false
          Pipe = None
          TimeoutSeconds = DefaultTimeoutSeconds }

/// What the command line asks for. DESIGN.md, section 12.
[<RequireQualifiedAccess>]
type Command =
    | Help
    | Version
    /// No arguments at all: the service when the Service Control Manager started the process.
    | NoCommand
    /// "service": what the Service Control Manager starts. allowUsers are the SIDs admitted on
    /// the pipe without elevation; console asks to run the controller in a console.
    | Service of allowUsers: string list * console: bool
    | Install of allowUsers: string list
    | Uninstall
    | Check
    /// status, ics on | off | auto, pause, resume, shutdown cancel.
    | Client of request: Request * options: ClientOptions

/// A registered service command line, taken apart.
type RegisteredCommandLine =
    { Executable: string
      AllowUsers: string list }

module CommandLine =
    /// The text of --help. configuration and logFile are the paths in use.
    let usage (configuration: string) (logFile: string) : string list =
        [ "UplinkAutoSwitch <command> [options]"
          ""
          "  (no arguments)        started by the Service Control Manager: runs the service."
          "                        Started by hand: prints this text, exit code 2."
          "  service [--allow-user <SID>]... [--console]"
          "                        What the Service Control Manager starts (see install). By hand only with"
          "                        --console, from an elevated prompt and with the service stopped: runs the"
          "                        controller in this console, for diagnosis."
          "  install [--allow-user <SID>]..."
          "                        Elevated prompt. Makes the folder of the executable and the log folder"
          "                        writable by SYSTEM and administrators only, registers the service"
          "                        UplinkAutoSwitch (LocalSystem, automatic start, restart 20 s after a"
          "                        failure) and starts it. <SID>: a user admitted on the control pipe without"
          "                        elevation. Run it again to change the registration."
          "  uninstall             Elevated prompt. Stops and removes the service. Log, configuration and"
          "                        markers stay."
          "  check                 Permissions of the folders, registration and state of the service,"
          "                        configuration, PowerShell controller. One line each: OK, WARNING or ERROR."
          "                        Exit code 0 without ERROR lines, 1 otherwise. Changes nothing."
          "  status                What the service knows right now."
          "  ics on                Elevated prompt. Shares the home uplink now."
          "  ics off               Elevated prompt. Switches ICS off and keeps it off."
          "  ics auto              Elevated prompt. Back to the automatic ICS rules."
          "  pause | resume        Elevated prompt. Stops | resumes every Wi-Fi and ICS action of the service."
          "  shutdown cancel       Withdraws a confirmed shutdown that still keeps ICS off."
          ""
          "Options of status, ics, pause, resume and shutdown cancel:"
          "  --json                One line on standard output: the answer of the service as JSON. When there"
          "                        is no answer, an object of the same shape with \"ok\":false and \"code\""
          "                        not-running, timeout, disconnected or access-denied."
          "  --pipe <name>         Another pipe name (tests). The check that the pipe is served by the"
          "                        registered service is then skipped."
          (sprintf
              "  --timeout <seconds>   How long to wait for the service (default %g)."
              ClientOptions.DefaultTimeoutSeconds)
          ""
          "  --help                This text."
          "  --version             The version."
          ""
          "Exit codes of status, ics, pause, resume and shutdown cancel:"
          "  0  the service answered ok"
          "  1  the service answered with an error"
          "  2  wrong usage, a configuration that is not valid, or an elevated prompt is needed"
          "  3  the service cannot be reached (not running, no answer in time, connection lost)"
          "  5  access to the pipe was denied"
          ""
          (sprintf "Configuration: %s (optional; see appsettings.sample.json)" configuration)
          (sprintf "Log: %s" logFile) ]

    type private Scan =
        { Words: string list
          Json: bool
          Pipe: string option
          Timeout: float option
          AllowUsers: string list
          Console: bool
          Help: bool
          Version: bool }

    let private isHelp (argument: string) : bool =
        argument = "--help" || argument = "-h" || argument = "-?" || argument = "/?"

    /// The value of an option: the next argument, unless that is an option itself.
    let private isValue (argument: string) : bool =
        not (argument.StartsWith("--", StringComparison.Ordinal))

    let private pipeName (text: string) : Result<string, string> =
        if String.IsNullOrWhiteSpace text then
            Error "--pipe needs a pipe name"
        elif text.IndexOfAny [| '\\'; '/' |] >= 0 then
            Error(sprintf "--pipe needs a plain name, without a path: '%s'" text)
        else
            Ok text

    let private timeout (text: string) : Result<float, string> =
        match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, seconds when Double.IsFinite seconds && seconds > 0.0 && seconds <= 86400.0 -> Ok seconds
        | _ -> Error(sprintf "--timeout needs a number of seconds between 0 and 86400: '%s'" text)

    let rec private scan (state: Scan) (arguments: string list) : Result<Scan, string> =
        match arguments with
        | [] -> Ok state
        | argument :: rest when isHelp argument -> scan { state with Help = true } rest
        | "--version" :: rest -> scan { state with Version = true } rest
        | "--json" :: rest -> scan { state with Json = true } rest
        | "--console" :: rest -> scan { state with Console = true } rest
        | "--pipe" :: value :: rest when isValue value ->
            if state.Pipe.IsSome then
                Error "--pipe is given twice"
            else
                pipeName value |> Result.bind (fun name -> scan { state with Pipe = Some name } rest)
        | "--pipe" :: _ -> Error "--pipe needs a pipe name"
        | "--timeout" :: value :: rest when isValue value ->
            if state.Timeout.IsSome then
                Error "--timeout is given twice"
            else
                timeout value
                |> Result.bind (fun seconds -> scan { state with Timeout = Some seconds } rest)
        | "--timeout" :: _ -> Error "--timeout needs a number of seconds"
        | "--allow-user" :: value :: rest when isValue value ->
            match Sid.normalise value with
            | Ok sid ->
                let users = if List.contains sid state.AllowUsers then state.AllowUsers else state.AllowUsers @ [ sid ]
                scan { state with AllowUsers = users } rest
            | Error problem -> Error(sprintf "--allow-user: %s" problem)
        | "--allow-user" :: _ -> Error "--allow-user needs a SID (S-1-...)"
        | argument :: _ when argument.StartsWith("-", StringComparison.Ordinal) ->
            Error(sprintf "unknown option '%s'" argument)
        | argument :: rest -> scan { state with Words = state.Words @ [ argument ] } rest

    /// The options that were given, by name, for the message about one that does not apply.
    let private given (state: Scan) : string list =
        [ if state.Json then
              yield "--json"
          if state.Pipe.IsSome then
              yield "--pipe"
          if state.Timeout.IsSome then
              yield "--timeout"
          if not (List.isEmpty state.AllowUsers) then
              yield "--allow-user"
          if state.Console then
              yield "--console"
          if state.Version then
              yield "--version" ]

    /// Error when an option was given that the command does not take.
    let private only (allowed: string list) (what: string) (state: Scan) : Result<unit, string> =
        match given state |> List.filter (fun option -> not (List.contains option allowed)) with
        | [] -> Ok()
        | wrong :: _ -> Error(sprintf "%s does not apply to %s" wrong what)

    let private client (request: Request) (what: string) (state: Scan) : Result<Command, string> =
        only [ "--json"; "--pipe"; "--timeout" ] what state
        |> Result.map (fun () ->
            Command.Client(
                request,
                { Json = state.Json
                  Pipe = state.Pipe
                  TimeoutSeconds = (state.Timeout |> Option.defaultValue ClientOptions.DefaultTimeoutSeconds) }
            ))

    let private quoted (words: string list) : string = sprintf "'%s'" (String.Join(" ", words))

    /// What the arguments ask for, or what is wrong with them. Commands and options are spelled
    /// exactly as in the usage text; options may come before or after the command.
    let parse (arguments: string list) : Result<Command, string> =
        let start =
            { Words = []
              Json = false
              Pipe = None
              Timeout = None
              AllowUsers = []
              Console = false
              Help = false
              Version = false }

        match scan start arguments with
        | Error problem -> Error problem
        | Ok state when state.Help -> Ok Command.Help
        | Ok state ->
            match state.Words with
            | [] when state.Version -> only [ "--version" ] "--version" state |> Result.map (fun () -> Command.Version)
            | [] ->
                match given state with
                | [] -> Ok Command.NoCommand
                | option :: _ -> Error(sprintf "%s needs a command" option)
            | words when state.Version -> Error(sprintf "--version does not apply to %s" (quoted words))
            | [ "service" ] ->
                only [ "--allow-user"; "--console" ] "'service'" state
                |> Result.map (fun () -> Command.Service(state.AllowUsers, state.Console))
            | [ "install" ] ->
                only [ "--allow-user" ] "'install'" state
                |> Result.map (fun () -> Command.Install state.AllowUsers)
            | [ "uninstall" ] -> only [] "'uninstall'" state |> Result.map (fun () -> Command.Uninstall)
            | [ "check" ] -> only [] "'check'" state |> Result.map (fun () -> Command.Check)
            | [ "status" ] -> client Status "'status'" state
            | [ "ics"; "on" ] -> client IcsOn "'ics on'" state
            | [ "ics"; "off" ] -> client IcsOff "'ics off'" state
            | [ "ics"; "auto" ] -> client IcsAuto "'ics auto'" state
            | "ics" :: _ -> Error(sprintf "'ics' needs on, off or auto: %s" (quoted state.Words))
            | [ "pause" ] -> client Pause "'pause'" state
            | [ "resume" ] -> client Resume "'resume'" state
            | [ "shutdown"; "cancel" ] -> client (ShutdownCancel true) "'shutdown cancel'" state
            | "shutdown" :: _ -> Error(sprintf "'shutdown' needs cancel: %s" (quoted state.Words))
            | words -> Error(sprintf "unknown command %s" (quoted words))

    /// The command line the service is registered with (binPath): the quoted executable, then
    /// "service" and one --allow-user for every user admitted on the pipe without elevation.
    /// The users live here, where only an administrator can change them, and not in a file.
    let serviceCommandLine (executable: string) (allowUsers: string list) : string =
        let users = allowUsers |> List.map (sprintf " --allow-user %s") |> String.concat ""
        sprintf "\"%s\" service%s" executable users

    /// The words of a command line: blanks separate them, double quotes keep blanks inside one.
    let split (text: string) : string list =
        let words = ResizeArray<string>()
        let current = StringBuilder()
        let mutable inQuotes = false
        let mutable started = false

        for character in (if isNull text then "" else text) do
            if character = '"' then
                inQuotes <- not inQuotes
                started <- true
            elif Char.IsWhiteSpace character && not inQuotes then
                if started then
                    words.Add(current.ToString())
                    current.Clear() |> ignore
                    started <- false
            else
                current.Append character |> ignore
                started <- true

        if started then
            words.Add(current.ToString())

        List.ofSeq words

    /// Executable and admitted users of a registered command line. Error when its arguments
    /// are not the ones the service takes.
    let parseRegistered (commandLine: string) : Result<RegisteredCommandLine, string> =
        match split commandLine with
        | [] -> Error "the command line is empty"
        | executable :: arguments ->
            match parse arguments with
            | Ok(Command.Service(allowUsers, false)) ->
                Ok
                    { Executable = executable
                      AllowUsers = allowUsers }
            // Without arguments the executable runs the service too, admitting nobody.
            | Ok Command.NoCommand ->
                Ok
                    { Executable = executable
                      AllowUsers = [] }
            | Ok _ -> Error "the arguments are not 'service [--allow-user <SID>]...'"
            | Error problem -> Error(sprintf "the arguments are not 'service [--allow-user <SID>]...': %s" problem)
