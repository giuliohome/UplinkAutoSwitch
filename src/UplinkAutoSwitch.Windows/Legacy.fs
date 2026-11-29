namespace UplinkAutoSwitch.Windows

open System
open System.IO

/// Is the PowerShell controller (v2) still running? It writes its log at least once a minute,
/// so a log written recently means it is alive (DESIGN.md, section 10).
module Legacy =
    /// True when the file was written less than heartbeatSeconds before now. A time of writing in
    /// the future, which a correction of the system clock can produce, counts as recent only
    /// within the same distance: a stale log must not keep the service passive until the clock
    /// catches up with it.
    let isRecent (heartbeatSeconds: float) (nowUtc: DateTime) (lastWriteUtc: DateTime) : bool =
        let age = (nowUtc - lastWriteUtc).TotalSeconds
        age < heartbeatSeconds && age > -heartbeatSeconds

    /// True while the log of the controller keeps being written; false when the file does not
    /// exist or cannot be examined. Never throws.
    let controllerActive (logPath: string) (heartbeatSeconds: float) (nowUtc: DateTime) : bool =
        try
            if String.IsNullOrWhiteSpace logPath then
                false
            else
                let info = FileInfo logPath
                info.Exists && isRecent heartbeatSeconds nowUtc info.LastWriteTimeUtc
        with _ ->
            false
