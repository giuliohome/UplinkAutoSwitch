namespace UplinkAutoSwitch.App

open System
open UplinkAutoSwitch.Windows

/// Entry point: the Windows service, or one of the commands of DESIGN.md, section 12.
module Program =
    let private printUsage (write: string -> unit) (env: AppEnvironment) : unit =
        // The paths of the usage text must not depend on a configuration that may be broken.
        let logFile =
            match env.LoadConfig() with
            | Ok config -> AppConfig.logFile config
            | Error _ -> AppConfig.logFile (AppConfig.defaults ())

        for line in CommandLine.usage (IO.Path.Combine(env.BaseDirectory, AppConfig.FileName)) logFile do
            write line

    /// "service", or no arguments under the Service Control Manager. By hand the controller
    /// starts only with --console, from an elevated prompt and while the service is not running:
    /// two controllers on the same devices would fight.
    let private service (env: AppEnvironment) (allowUsers: string list) (console: bool) : int =
        let system = env.System
        let byManager = system.StartedByServiceManager()

        let refusal =
            if byManager then
                None
            elif not console then
                Some
                    [ "'service' is what the Service Control Manager starts: the controller does not run from a prompt."
                      "For diagnosis, with the service stopped and from an elevated prompt: UplinkAutoSwitch.exe service --console" ]
            elif not (system.IsElevated()) then
                Some [ "'service --console' needs an elevated (administrator) prompt." ]
            else
                match system.QueryService ServiceIdentity.Name with
                | Ok None -> None
                | Ok(Some info) when info.State = ServiceState.Stopped -> None
                | Ok(Some info) ->
                    Some
                        [ sprintf
                              "The service %s is %s: stop it first. Two controllers would fight over the same devices."
                              ServiceIdentity.Name
                              (ServiceState.text info.State) ]
                | Error problem ->
                    Some
                        [ sprintf
                              "The service %s cannot be queried (%s): the controller is not started without knowing that the service is stopped."
                              ServiceIdentity.Name
                              problem ]

        match refusal with
        | Some lines ->
            for line in lines do
                env.Err line

            2
        | None ->
            match env.LoadConfig() with
            | Error problem ->
                // The service must not start with a configuration it does not understand.
                let message = sprintf "%s The service does not start." problem
                env.Err message

                if byManager then
                    env.ReportStartFailure message

                2
            | Ok config ->
                match AppConfig.incomplete env.BaseDirectory config with
                | Some problem ->
                    // Nothing in the code names the connections of this PC: without them the
                    // controller has nothing to work on, and must not guess.
                    let message = sprintf "%s The service does not start." problem
                    env.Err message

                    if byManager then
                        env.ReportStartFailure message

                    2
                | None ->
                    env.RunService
                        { Config = config
                          AllowUsers = allowUsers
                          AsService = byManager }

    /// Runs the program with these arguments and returns the exit code of the process.
    let run (env: AppEnvironment) (arguments: string list) : int =
        match CommandLine.parse arguments with
        | Error problem ->
            // Short on purpose: the scripts show whatever is printed here as one message.
            env.Err(sprintf "%s: %s" ServiceIdentity.ExecutableName problem)
            env.Err(sprintf "Usage: %s --help" ServiceIdentity.ExecutableName)

            // A registered command line that is wrong: nobody reads the standard error of a service.
            if env.System.StartedByServiceManager() then
                env.ReportStartFailure(
                    sprintf "The command line of the service is not valid (%s). The service does not start." problem
                )

            2
        | Ok Command.Help ->
            printUsage env.Out env
            0
        | Ok Command.Version ->
            env.Out(sprintf "%s %s" ServiceIdentity.Name env.Version)
            0
        | Ok Command.NoCommand ->
            // Without arguments the controller starts only for the Service Control Manager,
            // never by accident from a prompt or a double click.
            if env.System.StartedByServiceManager() then
                service env [] false
            else
                printUsage env.Err env
                2
        | Ok(Command.Service(allowUsers, console)) -> service env allowUsers console
        | Ok(Command.Install allowUsers) -> Install.install env allowUsers
        | Ok Command.Uninstall -> Install.uninstall env
        | Ok Command.Check -> Check.run env
        | Ok(Command.Client(request, options)) -> Client.run env request options

    /// Where a service without a console leaves the reason it could not start: the default log
    /// file, when its folder is one only administrators can change.
    let private reportStartFailure (system: ISystem) (message: string) : unit =
        try
            let path = AppConfig.logFile (AppConfig.defaults ())

            if List.isEmpty (system.AuditLogFolder path) then
                FileLog(path).Write(sprintf "ERROR: %s" message)
        with _ ->
            ()

    /// The environment of the real program.
    let environment (system: ISystem) : AppEnvironment =
        let baseDirectory = IO.Path.TrimEndingDirectorySeparator AppContext.BaseDirectory

        { System = system
          Out = (fun line -> Console.Out.WriteLine line)
          Err = (fun line -> Console.Error.WriteLine line)
          Version = AppVersion.text
          BaseDirectory = baseDirectory
          LoadConfig = (fun () -> Config.load baseDirectory)
          RunService = (fun run -> ServiceHost.run (ServiceHost.production system run) run.AsService)
          // Five seconds: the first answer of a service that has just started waits for its
          // first read of ICS.
          ProbeService = Client.probe system (TimeSpan.FromSeconds 5.0)
          ReportStartFailure = reportStartFailure system }

    [<EntryPoint>]
    let main (arguments: string[]) : int =
        try
            run (environment (WindowsSystem())) (List.ofArray arguments)
        with error ->
            eprintfn "%s: unexpected error: %s: %s" ServiceIdentity.ExecutableName (error.GetType().Name) error.Message
            1
