namespace UplinkAutoSwitch.App

/// What "run the service" needs once the command line and the configuration are settled.
type ServiceRun =
    { Config: AppConfig
      /// The SIDs of the service command line (--allow-user).
      AllowUsers: string list
      /// True under the Service Control Manager, false in a console (service --console).
      AsService: bool }

/// Everything a command reaches the outside world through, so that every command can be run
/// with stand-ins: the system, the two output streams, the configuration, and the two things
/// that start or question the real service.
type AppEnvironment =
    { System: ISystem
      /// One line on standard output.
      Out: string -> unit
      /// One line on standard error.
      Err: string -> unit
      Version: string
      /// The folder of the executable: appsettings.json is read from there.
      BaseDirectory: string
      LoadConfig: unit -> Result<AppConfig, string>
      /// Runs the service until it is stopped and returns the exit code of the process. The real
      /// one STARTS THE CONTROLLER on this computer.
      RunService: ServiceRun -> int
      /// Asks the running service for its status through the pipe: Ok when it answers. install
      /// uses it to prove that what it started really serves requests.
      ProbeService: AppConfig -> Result<unit, string>
      /// Records why the service could not start, where a service without a console can leave it.
      ReportStartFailure: string -> unit }
