namespace UplinkAutoSwitch.Windows

open System

/// The only clock of the engine (DESIGN.md, section 3).
module Uptime =
    /// Seconds since Windows started (GetTickCount64). The same value for every process, so it is
    /// monotonic and comparable across restarts of the service within one boot; it does not
    /// follow changes of the system clock and starts again from zero at every boot.
    let seconds () : float = float Environment.TickCount64 / 1000.0
