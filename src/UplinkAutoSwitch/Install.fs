namespace UplinkAutoSwitch.App

open System
open System.IO

/// What install has settled before it changes anything.
type InstallPlan =
    { Executable: string
      /// The folder of the executable: its permissions are replaced.
      Folder: string
      Config: AppConfig
      /// Users admitted on the pipe without elevation, as canonical SIDs without repetitions.
      AllowUsers: string list
      /// The command line the service is registered with.
      CommandLine: string
      /// The registration found, when the service exists already.
      Existing: ServiceInfo option }

/// install and uninstall (DESIGN.md, sections 12 and 13), with the conventions of DnsAutoSwitch.
/// Everything they do to the system goes through ISystem.
module Install =
    /// How often the state of the service is read while waiting for it: twice a second.
    [<Literal>]
    let private PollMilliseconds = 500

    /// Longest wait for the service to stop, and to start and answer on its pipe: 30 s each.
    [<Literal>]
    let private WaitMilliseconds = 30000L

    /// Longest wait for a removed service to disappear from the Service Control Manager.
    [<Literal>]
    let private GoneMilliseconds = 5000L

    let private samePath (first: string) (second: string) : bool =
        try
            String.Equals(Path.GetFullPath first, Path.GetFullPath second, StringComparison.OrdinalIgnoreCase)
        with _ ->
            false

    /// A title, then at most twelve findings, indented.
    let private listed (title: string) (found: string list) : string list =
        [ yield title

          for line in List.truncate 12 found do
              yield "  " + line

          if found.Length > 12 then
              yield sprintf "  ... and %d more" (found.Length - 12) ]

    let private elevated (env: AppEnvironment) (command: string) : bool =
        if env.System.IsElevated() then
            true
        else
            env.Err(sprintf "'%s' needs an elevated (administrator) prompt. Nothing was changed." command)
            false

    /// Runs sc.exe, shows the command and what it printed, and returns its exit code.
    let private sc (env: AppEnvironment) (arguments: string list) : int =
        env.Out(sprintf "> sc %s" (String.Join(" ", arguments)))
        let result = env.System.Sc arguments
        let output = if isNull result.Output then "" else result.Output.Trim()

        if output <> "" then
            env.Out output

        result.ExitCode

    let private stateOf (env: AppEnvironment) : Result<ServiceState option, string> =
        env.System.QueryService ServiceIdentity.Name
        |> Result.map (Option.map (fun info -> info.State))

    /// Reads the state of the service until it is one of the wanted ones, for at most 30 s.
    /// Returns the last state read; None when the service is not registered or cannot be read.
    let private waitForState (env: AppEnvironment) (wanted: ServiceState list) : ServiceState option =
        let system = env.System
        let deadline = system.TickCount() + WaitMilliseconds

        let rec poll () : ServiceState option =
            match stateOf env with
            | Ok(Some state) when List.contains state wanted -> Some state
            | Ok(Some state) when system.TickCount() >= deadline -> Some state
            | Ok(Some _) ->
                system.Sleep PollMilliseconds
                poll ()
            | Ok None
            | Error _ -> None

        poll ()

    // ---- install: what is checked before anything is touched ---------------------------------

    /// Everything install checks first. Error means that nothing was changed.
    let plan (env: AppEnvironment) (allowUsers: string list) : Result<InstallPlan, string list> =
        let system = env.System
        let executable = system.ExecutablePath()

        let folder =
            match Path.GetDirectoryName executable with
            | null -> ""
            | directory -> directory

        let named () : Result<unit, string list> =
            // install replaces the permissions of everything in its folder: it must be the
            // service's own folder, never a shared one, nor the folder of dotnet.exe.
            if not (String.Equals(Path.GetFileName executable, ServiceIdentity.ExecutableName, StringComparison.OrdinalIgnoreCase)) then
                Error
                    [ sprintf
                          "Run %s install directly, not through %s."
                          ServiceIdentity.ExecutableName
                          (Path.GetFileName executable) ]
            elif not ((Path.GetFileName folder).StartsWith(ServiceIdentity.Name, StringComparison.OrdinalIgnoreCase)) then
                Error
                    [ sprintf "install replaces the permissions of everything in %s," folder
                      sprintf
                          "so the files need a folder of their own named %s, for example C:\\Program Files\\%s."
                          ServiceIdentity.Name
                          ServiceIdentity.Name ]
            else
                Ok()

        let users () : Result<string list, string list> =
            let results = allowUsers |> List.map Sid.normalise

            let wrong =
                results
                |> List.choose (fun result ->
                    match result with
                    | Error problem -> Some(sprintf "--allow-user: %s" problem)
                    | Ok _ -> None)

            if List.isEmpty wrong then
                results
                |> List.choose (fun result ->
                    match result with
                    | Ok sid -> Some sid
                    | Error _ -> None)
                |> List.distinct
                |> Ok
            else
                Error wrong

        let registration () : Result<ServiceInfo option, string list> =
            match system.QueryService ServiceIdentity.Name with
            | Error problem -> Error [ sprintf "The service %s cannot be queried: %s" ServiceIdentity.Name problem ]
            | Ok None -> Ok None
            | Ok(Some info) ->
                match CommandLine.split info.CommandLine with
                | registered :: _ when not (samePath registered executable) ->
                    Error
                        [ sprintf "The service is registered with another executable: %s" registered
                          "Run 'uninstall' first (either copy works), then 'install' again from here." ]
                | _ -> Ok(Some info)

        let folderIsSafe () : Result<unit, string list> =
            match system.AuditInstallFolder folder with
            | [] -> Ok()
            | found ->
                Error(
                    listed (sprintf "Ordinary users can change %s, what is in it, or a folder above it:" folder) found
                    @ [ sprintf
                            "A service that runs as SYSTEM is not installed from there. Copy the files to a folder that only administrators can change, for example C:\\Program Files\\%s."
                            ServiceIdentity.Name ]
                )

        let logFolderIsSafe (config: AppConfig) : Result<unit, string list> =
            // A log folder named in the configuration is the owner's: install leaves the
            // permissions of an existing one alone, so they must be right already.
            if config.LogDirectoryConfigured && system.DirectoryExists config.LogDirectory then
                match system.AuditLogFolder(AppConfig.logFile config) with
                | [] -> Ok()
                | found ->
                    Error(
                        listed
                            (sprintf
                                "Ordinary users can change the log folder %s of the configuration:"
                                config.LogDirectory)
                            found
                    )
            else
                Ok()

        named ()
        |> Result.bind users
        |> Result.bind (fun sids ->
            match env.LoadConfig() with
            | Error problem -> Error [ problem ]
            | Ok config ->
                // A service that would not start is not registered: the configuration must name
                // the connections, the home network and the Wi-Fi device of this PC first.
                match AppConfig.incomplete env.BaseDirectory config with
                | Some problem -> Error [ problem ]
                | None ->
                    registration ()
                    |> Result.bind (fun existing ->
                        folderIsSafe ()
                        |> Result.bind (fun () -> logFolderIsSafe config)
                        |> Result.map (fun () ->
                            { Executable = executable
                              Folder = folder
                              Config = config
                              AllowUsers = sids
                              CommandLine = CommandLine.serviceCommandLine executable sids
                              Existing = existing })))

    // ---- install: folders ---------------------------------------------------------------------

    /// Locks the folder of the executable and makes sure the log folder exists, writable by
    /// SYSTEM and administrators only. Stops at the first step that fails.
    let private harden (env: AppEnvironment) (plan: InstallPlan) : Result<unit, string list> =
        let system = env.System
        let logDirectory = plan.Config.LogDirectory

        let lockExecutableFolder () : Result<unit, string list> =
            system.LockTree plan.Folder
            |> Result.map (fun () ->
                env.Out(sprintf "%s: SYSTEM and Administrators full control, Users read." plan.Folder))
            |> Result.mapError (fun problem ->
                [ sprintf "Could not set the permissions of %s: %s" plan.Folder problem ])

        let logFolder () : Result<unit, string list> =
            let prepared =
                if not plan.Config.LogDirectoryConfigured then
                    system.PrepareFolder(AppConfig.stateDirectory ())
                    |> Result.bind (fun () -> system.PrepareFolder logDirectory)
                    |> Result.bind (fun () -> system.LockTree logDirectory)
                elif system.DirectoryExists logDirectory then
                    Ok()
                else
                    system.PrepareFolder logDirectory

            prepared
            |> Result.map (fun () -> env.Out(sprintf "%s: log, administrators only." logDirectory))
            |> Result.mapError (fun problem -> [ sprintf "Could not prepare the log folder %s: %s" logDirectory problem ])

        let stillSafe () : Result<unit, string list> =
            // Last: whatever install could not fix.
            match
                system.AuditInstallFolder plan.Folder @ system.AuditLogFolder(AppConfig.logFile plan.Config)
                |> List.distinct
            with
            | [] -> Ok()
            | found -> Error(listed "Still unsafe: ordinary users can change what the service runs as SYSTEM:" found)

        lockExecutableFolder () |> Result.bind logFolder |> Result.bind stillSafe

    // ---- install: registration and start ------------------------------------------------------

    let private registrationArguments (verb: string) (plan: InstallPlan) : string list =
        [ verb
          ServiceIdentity.Name
          "binPath="
          plan.CommandLine
          // Not delayed: a delayed start comes about two minutes after Windows.
          "start="
          "auto"
          "obj="
          "LocalSystem"
          "DisplayName="
          ServiceIdentity.DisplayName ]

    /// Starts the service and proves the start: the manager must report it running and the
    /// service must answer a status request on its pipe, within 30 s.
    let private startAndVerify (env: AppEnvironment) (plan: InstallPlan) : Result<int, string list> =
        let logFile = AppConfig.logFile plan.Config

        let hint =
            sprintf "See %s and the Windows Event Log; then run install again, or uninstall." logFile

        let exit = sc env [ "start"; ServiceIdentity.Name ]

        if exit <> 0 then
            Error
                [ sprintf "The service is registered, but 'sc start' failed with exit code %d: it is not running." exit
                  hint ]
        else
            let deadline = env.System.TickCount() + WaitMilliseconds

            let rec poll () : Result<int, string list> =
                let observed =
                    match env.System.QueryService ServiceIdentity.Name with
                    | Ok(Some info) when info.State = ServiceState.Running ->
                        match env.ProbeService plan.Config with
                        | Ok() -> Ok info.ProcessId
                        | Error problem -> Error(false, sprintf "it does not answer on its pipe (%s)" problem)
                    | Ok(Some info) when info.State = ServiceState.StartPending -> Error(false, "it is still starting")
                    // Started and gone again: it failed while starting. No point in waiting.
                    | Ok(Some info) ->
                        Error(true, sprintf "it is %s again right after the start" (ServiceState.text info.State))
                    | Ok None -> Error(true, "it is not registered any more")
                    | Error problem -> Error(false, sprintf "its state cannot be read (%s)" problem)

                match observed with
                | Ok processId -> Ok processId
                | Error(final, problem) when final || env.System.TickCount() >= deadline ->
                    Error
                        [ sprintf "The service is registered and was started, but %s." problem
                          hint ]
                | Error _ ->
                    env.System.Sleep PollMilliseconds
                    poll ()

            poll ()

    /// Registers the service, or updates its registration, then starts it (again, when it was
    /// running with another command line). Stops at the first step that fails and says what is left.
    let private register (env: AppEnvironment) (plan: InstallPlan) : Result<int, string list> =
        let existed = plan.Existing.IsSome

        let step (arguments: string list) (failure: int -> string list) : Result<unit, string list> =
            match sc env arguments with
            | 0 -> Ok()
            | exit -> Error(failure exit)

        let left (what: string) (exit: int) : string list =
            [ sprintf "'sc %s' failed with exit code %d." what exit
              (if existed then
                   "The registration of the service was only partly updated, and the service was not started or restarted. Run install again."
               else
                   "The service is registered but not complete, and was not started. Run install again, or uninstall.") ]

        let registered =
            if existed then
                step (registrationArguments "config" plan) (fun exit ->
                    [ sprintf "'sc config' failed with exit code %d: the registration of the service was not changed." exit ])
            else
                step (registrationArguments "create" plan) (fun exit ->
                    [ sprintf "'sc create' failed with exit code %d: the service is not registered." exit ])

        registered
        |> Result.bind (fun () ->
            step [ "description"; ServiceIdentity.Name; ServiceIdentity.Description ] (left "description"))
        |> Result.bind (fun () ->
            step
                [ "failure"
                  ServiceIdentity.Name
                  "reset="
                  "86400"
                  "actions="
                  "restart/20000" ]
                (left "failure"))
        |> Result.bind (fun () ->
            let changed =
                match plan.Existing with
                | Some info -> info.CommandLine <> plan.CommandLine
                | None -> true

            match waitForState env [ ServiceState.Running; ServiceState.Stopped ] with
            | Some ServiceState.Stopped -> startAndVerify env plan
            | Some ServiceState.Running when not changed ->
                env.Out "The service is already running with this registration."

                match env.System.QueryService ServiceIdentity.Name with
                | Ok(Some info) -> Ok info.ProcessId
                | _ -> Ok 0
            | Some ServiceState.Running ->
                // A running service keeps the command line it was started with.
                env.Out "The registration changed: the service is restarted to take it."
                let exit = sc env [ "stop"; ServiceIdentity.Name ]

                match waitForState env [ ServiceState.Stopped ] with
                | Some ServiceState.Stopped -> startAndVerify env plan
                | other ->
                    Error
                        [ sprintf
                              "The registration was updated, but the service did not stop ('sc stop' exit code %d, state: %s): it still runs with the previous command line."
                              exit
                              (match other with
                               | Some state -> ServiceState.text state
                               | None -> "unknown")
                          "Stop it, then run install again." ]
            | other ->
                Error
                    [ sprintf
                          "The service is registered, but its state is %s: it was not started."
                          (match other with
                           | Some state -> ServiceState.text state
                           | None -> "unknown")
                      "Run install again." ])

    /// install: elevated. Returns 0 when the service is registered, running and answering;
    /// 1 when something failed (the lines on standard error say what, and what is left);
    /// 2 without elevation.
    let install (env: AppEnvironment) (allowUsers: string list) : int =
        if not (elevated env "install") then
            2
        else
            match plan env allowUsers with
            | Error lines ->
                for line in lines do
                    env.Err line

                env.Err "Service not installed: nothing was changed."
                1
            | Ok plan ->
                match harden env plan with
                | Error lines ->
                    for line in lines do
                        env.Err line

                    env.Err(
                        if plan.Existing.IsSome then
                            "The registration of the service was not changed; only folder permissions may have been tightened."
                        else
                            "Service not installed; only folder permissions may have been tightened."
                    )

                    1
                | Ok() ->
                    match register env plan with
                    | Error lines ->
                        for line in lines do
                            env.Err line

                        1
                    | Ok processId ->
                        env.Out(
                            sprintf
                                "Service %s installed and running%s."
                                ServiceIdentity.Name
                                (if processId > 0 then sprintf " (process %d)" processId else "")
                        )

                        env.Out(sprintf "Registered command line: %s" plan.CommandLine)

                        env.Out(
                            match plan.AllowUsers with
                            | [] ->
                                "Users admitted on the control pipe without elevation: none (only elevated administrators)."
                            | users ->
                                sprintf
                                    "Users admitted on the control pipe without elevation: %s."
                                    (users
                                     |> List.map (fun sid -> sprintf "%s (%s)" sid (env.System.AccountName sid))
                                     |> String.concat ", ")
                        )

                        env.Out(sprintf "Log: %s" (AppConfig.logFile plan.Config))
                        0

    /// uninstall: elevated. Stops and removes the service; log, configuration and markers stay.
    /// Returns 0 when the service is gone (or was never registered), 1 on a failure, 2 without
    /// elevation.
    let uninstall (env: AppEnvironment) : int =
        if not (elevated env "uninstall") then
            2
        else
            match env.System.QueryService ServiceIdentity.Name with
            | Error problem ->
                env.Err(sprintf "The service %s cannot be queried: %s" ServiceIdentity.Name problem)
                1
            | Ok None ->
                env.Out(sprintf "The service %s is not registered: nothing to remove." ServiceIdentity.Name)
                0
            | Ok(Some info) ->
                let stopped =
                    if info.State = ServiceState.Stopped then
                        true
                    else
                        // A service that is already stopping refuses the command: what counts is
                        // that it ends up stopped.
                        sc env [ "stop"; ServiceIdentity.Name ] |> ignore
                        waitForState env [ ServiceState.Stopped ] = Some ServiceState.Stopped

                if not stopped then
                    env.Err(
                        sprintf
                            "The service %s did not stop within 30 s: it was not removed. Try again."
                            ServiceIdentity.Name
                    )

                    1
                else
                    match sc env [ "delete"; ServiceIdentity.Name ] with
                    | 0 ->
                        // Windows removes a service only when nothing keeps it open any more.
                        let system = env.System
                        let deadline = system.TickCount() + GoneMilliseconds

                        let rec gone () : bool =
                            match system.QueryService ServiceIdentity.Name with
                            | Ok None -> true
                            | _ when system.TickCount() >= deadline -> false
                            | _ ->
                                system.Sleep PollMilliseconds
                                gone ()

                        if gone () then
                            env.Out(
                                sprintf
                                    "Service %s removed. The log, the configuration and the markers were left where they are."
                                    ServiceIdentity.Name
                            )
                        else
                            env.Out(
                                sprintf
                                    "Service %s is marked for removal: it disappears when the programs that keep it open (the Services console, for one) are closed. The log, the configuration and the markers were left where they are."
                                    ServiceIdentity.Name
                            )

                        0
                    | exit ->
                        env.Err(
                            sprintf
                                "'sc delete' failed with exit code %d: the service %s is stopped but still registered."
                                exit
                                ServiceIdentity.Name
                        )

                        1
