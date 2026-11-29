namespace UplinkAutoSwitch.Windows

open System
open System.Diagnostics
open System.Threading.Tasks

/// What became of a command run by Proc.run.
type ProcessResult =
    { /// None when the command could not be run to its end: not started, or killed.
      ExitCode: int option
      /// Standard output followed by standard error.
      Output: string
      /// The command did not end within the time limit and was killed.
      TimedOut: bool
      /// Why the command could not be run; "" otherwise.
      Error: string
      /// 0 when the command could not be started.
      ProcessId: int }

/// Runs a console command without a window, with its output captured and a time limit.
module Proc =
    /// Time left to a killed command to disappear and to its last output to arrive.
    let private grace = TimeSpan.FromSeconds 2.0

    let private textOf (reading: Task<string>) : string =
        if reading.IsCompletedSuccessfully then reading.Result else ""

    let private clamp (timeout: TimeSpan) : TimeSpan =
        if timeout < TimeSpan.FromMilliseconds 1.0 then TimeSpan.FromMilliseconds 1.0
        elif timeout > TimeSpan.FromHours 24.0 then TimeSpan.FromHours 24.0
        else timeout

    /// Kills the command with its child processes and waits for it to be gone.
    let private kill (child: Process) : unit =
        (try
            child.Kill true
         with _ ->
             ())

        try
            child.WaitForExit grace |> ignore
        with _ ->
            ()

    let private notRun (reason: string) : ProcessResult =
        { ExitCode = None
          Output = ""
          TimedOut = false
          Error = reason
          ProcessId = 0 }

    /// Never throws. The command gets no input: its standard input is closed at once, so it
    /// cannot wait for a key. At the time limit the command is killed with its child processes;
    /// it is killed as well if anything fails after it was started, so that it is never left
    /// running.
    let run (fileName: string) (arguments: string list) (timeout: TimeSpan) : ProcessResult =
        try
            let limit = clamp timeout
            let info = ProcessStartInfo fileName
            info.UseShellExecute <- false
            info.CreateNoWindow <- true
            info.RedirectStandardInput <- true
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true

            for argument in arguments do
                info.ArgumentList.Add argument

            use child = new Process()
            child.StartInfo <- info

            if not (child.Start()) then
                notRun "the process was not started"
            else
                let processId = child.Id

                try
                    (try
                        child.StandardInput.Close()
                     with _ ->
                         ())

                    // Both streams are read while the command runs: a full pipe would block it.
                    let output = child.StandardOutput.ReadToEndAsync()
                    let errors = child.StandardError.ReadToEndAsync()
                    let exited = child.WaitForExit limit

                    if not exited then
                        kill child

                    (try
                        Task.WaitAll([| output :> Task; errors :> Task |], grace) |> ignore
                     with _ ->
                         ())

                    { ExitCode = (if exited then Some child.ExitCode else None)
                      Output = textOf output + textOf errors
                      TimedOut = not exited
                      Error = ""
                      ProcessId = processId }
                with error ->
                    kill child

                    { notRun (Errors.describe error) with
                        ProcessId = processId }
        with error ->
            notRun (Errors.describe error)
