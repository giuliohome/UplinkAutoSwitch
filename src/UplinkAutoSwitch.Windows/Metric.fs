namespace UplinkAutoSwitch.Windows

open System
open System.Management
open UplinkAutoSwitch

/// The IPv4 interface metric of a connection (DESIGN.md, section 6.8): read through the class
/// behind Get-NetIPInterface, set with netsh in the active store, so that the change ends with
/// the next restart of Windows.
module Metric =
    /// MSFT_NetIPInterface, AddressFamily 2 = IPv4.
    let query (name: string) : string =
        sprintf
            "SELECT AutomaticMetric, InterfaceMetric FROM MSFT_NetIPInterface WHERE InterfaceAlias = '%s' AND AddressFamily = 2"
            (Wmi.wqlEscape name)

    /// The metric from the two properties of the class: AutomaticMetric is 1 when Windows picks
    /// the metric, and InterfaceMetric is the number in use either way.
    let ofProperties (automatic: obj) (metric: obj) : Result<InterfaceMetric, string> =
        try
            if isNull automatic then Error "AutomaticMetric has no value"
            elif Convert.ToInt32 automatic = 1 then Ok AutomaticMetric
            elif isNull metric then Error "InterfaceMetric has no value"
            else Ok(ManualMetric(Convert.ToInt32 metric))
        with error ->
            Error(Errors.describe error)

    /// Reads only. The time limit applies to the query.
    let read (timeout: TimeSpan) (name: string) : Result<InterfaceMetric, string> =
        try
            let enumeration = EnumerationOptions()
            enumeration.Timeout <- timeout

            use searcher =
                new ManagementObjectSearcher(Wmi.connect Wmi.StandardCimv2, ObjectQuery(query name), enumeration)

            use found = searcher.Get()
            let items = [ for item in found -> item :?> ManagementObject ]

            try
                match items with
                | [] -> Error(sprintf "no IPv4 interface named %s" name)
                | first :: _ -> ofProperties first.["AutomaticMetric"] first.["InterfaceMetric"]
            finally
                for item in items do
                    item.Dispose()
        with error ->
            Error(Wmi.describe (sprintf "metric of %s" name) error)

    /// The arguments of netsh that set the metric in the active store.
    let arguments (name: string) (metric: InterfaceMetric) : string list =
        [ "interface"
          "ipv4"
          "set"
          "interface"
          name
          sprintf "metric=%s" (InterfaceMetric.text metric)
          "store=active" ]

    /// Outcome of the command: only exit code 0 is a success.
    let outcome (result: ProcessResult) : Result<unit, string> =
        match result.ExitCode with
        | Some 0 -> Ok()
        | Some code -> Error(sprintf "netsh exit=%d; %s" code (Errors.singleLine (result.Output.Trim())))
        | None when result.TimedOut -> Error "netsh was killed at the time limit"
        | None -> Error(sprintf "netsh was not run: %s" result.Error)

    /// netsh interface ipv4 set interface <name> metric=<n|automatic> store=active.
    /// Changes the system; needs SYSTEM or an elevated administrator.
    let set (timeout: TimeSpan) (name: string) (metric: InterfaceMetric) : Result<unit, string> =
        Proc.run (Wlan.netshPath ()) (arguments name metric) timeout |> outcome
