namespace UplinkAutoSwitch.Windows

open System
open System.Threading
open UplinkAutoSwitch

/// ICS as the engine uses it: one session at a time, each on a dedicated STA thread (the
/// apartment the PowerShell scripts ran in) and under a time limit.
///
/// A session that is still running at the time limit is abandoned and may still complete later.
/// While its thread is alive every other operation, reads included, returns Error at once: two
/// changes never run together, and a state that cannot be verified is never read as good
/// (DESIGN.md, sections 8.2 and 11).
///
/// report receives the lines of the OperationGate: the late end of an abandoned session, and a
/// session that used more than half of the time limit.
type IcsPort(sessions: IcsSessions, timeout: TimeSpan, report: string -> unit) =
    let gate = OperationGate("ICS", ApartmentState.STA, report)

    /// The real COM sessions for these connections.
    new(names: IcsNames, timeout: TimeSpan, report: string -> unit) =
        IcsPort(IcsCom.sessions names, timeout, report)

    /// True while a session is running, in particular one abandoned at its time limit.
    member _.Busy: bool = gate.Busy

    /// The session that is running now and for how long; None when there is none.
    member _.Running: (string * TimeSpan) option = gate.Running

    member _.Read() : Result<IcsState, string> = gate.Run("read", timeout, sessions.Read)

    member _.Enable(publicName: string, privateName: string) : Result<unit, string> =
        gate.Run("enable", timeout, (fun () -> sessions.Enable(publicName, privateName)))

    member _.Disable() : Result<string list, string> =
        gate.Run("disable", timeout, sessions.Disable)
