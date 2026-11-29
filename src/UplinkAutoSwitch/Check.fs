namespace UplinkAutoSwitch.App

open System
open System.IO
open UplinkAutoSwitch

/// How serious a line of 'check' is.
type CheckLevel =
    | CheckOk
    | CheckWarning
    | CheckError

/// One line of 'check'.
type CheckLine =
    { Level: CheckLevel
      /// What was looked at: "configuration", "service state", ...
      Topic: string
      Detail: string }

/// 'check': what an administrator wants to know before trusting the installation, without
/// changing anything and without elevation. DESIGN.md, section 12.
module Check =
    let private line (level: CheckLevel) (topic: string) (detail: string) : CheckLine =
        { Level = level
          Topic = topic
          Detail = detail }

    /// "OK      topic: detail", "WARNING topic: detail" or "ERROR   topic: detail".
    let text (checkLine: CheckLine) : string =
        let level =
            match checkLine.Level with
            | CheckOk -> "OK"
            | CheckWarning -> "WARNING"
            | CheckError -> "ERROR"

        sprintf "%-7s %s: %s" level checkLine.Topic checkLine.Detail

    /// At most three findings on one line.
    let private joined (found: string list) : string =
        let shown = List.truncate 3 found

        if found.Length > shown.Length then
            sprintf "%s; ... and %d more" (String.Join("; ", shown)) (found.Length - shown.Length)
        else
            String.Join("; ", shown)

    let private samePath (first: string) (second: string) : bool =
        try
            String.Equals(Path.GetFullPath first, Path.GetFullPath second, StringComparison.OrdinalIgnoreCase)
        with _ ->
            false

    let private configuration (env: AppEnvironment) : CheckLine * AppConfig =
        let path = Path.Combine(env.BaseDirectory, AppConfig.FileName)

        match env.LoadConfig() with
        | Ok config ->
            match AppConfig.incomplete env.BaseDirectory config with
            // The service does not start without the connections of this PC; the other checks
            // go on with what the configuration does say.
            | Some problem -> line CheckError "configuration" problem, config
            | None when config.File.IsSome -> line CheckOk "configuration" (sprintf "%s is valid" path), config
            | None -> line CheckOk "configuration" (sprintf "%s is not there: built-in values" path), config
        // The checks that depend on it go on with the built-in values.
        | Error problem -> line CheckError "configuration" problem, AppConfig.defaults ()

    let private folders (env: AppEnvironment) (config: AppConfig) : CheckLine list =
        let system = env.System

        [ match system.AuditInstallFolder env.BaseDirectory with
          | [] ->
              yield
                  line
                      CheckOk
                      "executable folder"
                      (sprintf "%s can be changed by SYSTEM and administrators only" env.BaseDirectory)
          | found ->
              yield
                  line
                      CheckError
                      "executable folder"
                      (sprintf "ordinary users can change what the service runs as SYSTEM: %s" (joined found))

          match system.AuditLogFolder(AppConfig.logFile config) with
          | [] ->
              yield
                  line CheckOk "log folder" (sprintf "%s can be changed by SYSTEM and administrators only" config.LogDirectory)
          | found -> yield line CheckError "log folder" (joined found) ]

    let private startType (info: ServiceInfo) : CheckLine =
        match info.StartType with
        | ServiceStartType.Automatic -> line CheckOk "start type" "automatic, not delayed"
        | ServiceStartType.AutomaticDelayed ->
            line
                CheckWarning
                "start type"
                "automatic (delayed): the service starts about two minutes after Windows; run install again"
        | other ->
            line
                CheckError
                "start type"
                (sprintf "%s: the service does not start with Windows; run install again" (ServiceStartType.text other))

    let private account (info: ServiceInfo) : CheckLine =
        if String.Equals(info.Account, "LocalSystem", StringComparison.OrdinalIgnoreCase) then
            line CheckOk "account" "LocalSystem"
        else
            line CheckError "account" (sprintf "%s: the service needs LocalSystem; run install again" info.Account)

    /// The line about the registered command line, and the users it admits when it can be read.
    let private commandLine (env: AppEnvironment) (info: ServiceInfo) : CheckLine * string list option =
        match CommandLine.parseRegistered info.CommandLine with
        | Error problem -> line CheckError "binPath" (sprintf "%s: %s" info.CommandLine problem), None
        | Ok registered ->
            let running = env.System.ExecutablePath()

            let found =
                if samePath registered.Executable running then
                    line CheckOk "binPath" info.CommandLine
                else
                    line
                        CheckWarning
                        "binPath"
                        (sprintf "%s (this is another copy of the executable: %s)" info.CommandLine running)

            found, Some registered.AllowUsers

    let private allowedUsers (env: AppEnvironment) (config: AppConfig) (registered: string list option) : CheckLine list =
        match registered with
        | None -> []
        | Some fromCommandLine ->
            match List.distinct (fromCommandLine @ config.Settings.AllowedUserSids) with
            | [] ->
                [ line
                      CheckWarning
                      "allowed users"
                      "none: only elevated administrators reach the service, and a shutdown script runs without elevation; run install --allow-user <SID>" ]
            | users ->
                [ line
                      CheckOk
                      "allowed users"
                      (users
                       |> List.map (fun sid -> sprintf "%s (%s)" sid (env.System.AccountName sid))
                       |> String.concat ", ") ]

    let private failureActions (info: ServiceInfo) : CheckLine =
        match info.FailureActions with
        | first :: _ when first.Kind = "restart" ->
            line
                CheckOk
                "failure actions"
                (sprintf "restart after %d ms (failure count reset after %d s)" first.DelayMilliseconds info.FailureResetSeconds)
        | [] ->
            line CheckWarning "failure actions" "none: the service is not restarted after a failure; run install again"
        | first :: _ ->
            line
                CheckWarning
                "failure actions"
                (sprintf "the first action is '%s', not 'restart'; run install again" first.Kind)

    let private state (info: ServiceInfo) : CheckLine =
        match info.State with
        | ServiceState.Running -> line CheckOk "service state" (sprintf "running (process %d)" info.ProcessId)
        | ServiceState.Stopped -> line CheckError "service state" "stopped"
        | other -> line CheckWarning "service state" (ServiceState.text other)

    let private service (env: AppEnvironment) (config: AppConfig) : CheckLine list =
        match env.System.QueryService ServiceIdentity.Name with
        | Error problem ->
            [ line CheckError "service" (sprintf "%s cannot be queried: %s" ServiceIdentity.Name problem) ]
        | Ok None ->
            [ line
                  CheckError
                  "service"
                  (sprintf
                      "%s is not registered (%s install, from an elevated prompt)"
                      ServiceIdentity.Name
                      ServiceIdentity.ExecutableName) ]
        | Ok(Some info) ->
            let binPath, registered = commandLine env info

            [ yield line CheckOk "service" (sprintf "%s is registered (%s)" ServiceIdentity.Name info.DisplayName)
              yield startType info
              yield account info
              yield binPath
              yield! allowedUsers env config registered
              yield failureActions info
              yield state info ]

    let private legacy (env: AppEnvironment) (settings: Settings) : CheckLine =
        // The same test the engine makes before it acts (DESIGN.md, section 10).
        if env.System.LegacyControllerActive(settings.LegacyLogPath, settings.LegacyHeartbeatSeconds) then
            line
                CheckWarning
                "legacy controller"
                (sprintf
                    "the PowerShell controller (v2) still looks active (%s was written in the last %g s): the service stays passive"
                    settings.LegacyLogPath
                    settings.LegacyHeartbeatSeconds)
        else
            line
                CheckOk
                "legacy controller"
                (sprintf "not active (%s was not written in the last %g s)" settings.LegacyLogPath settings.LegacyHeartbeatSeconds)

    /// Every line of 'check', in the order they are printed. Reads only.
    let lines (env: AppEnvironment) : CheckLine list =
        let configurationLine, config = configuration env

        [ yield configurationLine
          yield! folders env config
          yield! service env config
          yield legacy env config.Settings ]

    /// Prints the lines and returns 0 when none of them is an ERROR, 1 otherwise.
    let run (env: AppEnvironment) : int =
        let found = lines env

        for checkLine in found do
            env.Out(text checkLine)

        if found |> List.exists (fun checkLine -> checkLine.Level = CheckError) then 1 else 0
