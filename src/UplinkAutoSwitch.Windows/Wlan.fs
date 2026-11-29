namespace UplinkAutoSwitch.Windows

open System
open System.ComponentModel
open System.IO
open System.ServiceProcess
open System.Text.RegularExpressions

/// WLAN AutoConfig service and the two netsh commands the controller uses.
module Wlan =
    [<Literal>]
    let ServiceName = "WlanSvc"

    /// netsh.exe of Windows, by full path: a bare name would be looked up next to the service's
    /// own executable first.
    let netshPath () : string =
        Path.Combine(Environment.SystemDirectory, "netsh.exe")

    /// (Get-Service WlanSvc).Status -eq 'Running'. May throw when the service cannot be queried.
    let serviceRunning () : bool =
        use controller = new ServiceController(ServiceName)
        controller.Status = ServiceControllerStatus.Running

    /// Start-Service WlanSvc: starts the service and waits until it runs, for at most timeout.
    let startService (timeout: TimeSpan) : Result<unit, string> =
        try
            use controller = new ServiceController(ServiceName)
            let status = controller.Status

            if status <> ServiceControllerStatus.Running then
                if status <> ServiceControllerStatus.StartPending then
                    controller.Start()

                controller.WaitForStatus(ServiceControllerStatus.Running, timeout)

            Ok()
        with
        | :? System.ServiceProcess.TimeoutException ->
            Error(sprintf "%s is not running after %g s" ServiceName timeout.TotalSeconds)
        | :? InvalidOperationException as error ->
            // Wraps the Win32 error: 5 access denied, 1058 service disabled, 1060 no such service.
            match error.InnerException with
            | :? Win32Exception as inner ->
                Error(
                    sprintf
                        "starting %s: Win32 error %d: %s"
                        ServiceName
                        inner.NativeErrorCode
                        (Errors.singleLine inner.Message)
                )
            | _ -> Error(sprintf "starting %s: %s" ServiceName (Errors.describe error))
        | error -> Error(sprintf "starting %s: %s" ServiceName (Errors.describe error))

    let private matchTimeout = TimeSpan.FromSeconds 2.0

    /// One interface in the text of "netsh wlan show interfaces": from its "Name : <name>" line
    /// up to the next "Name :" line or the end. "Wi-Fi 9" does not match "Wi-Fi" or "Wi-Fi 90".
    /// Connection names are unique whatever their case, so the name is compared ignoring it.
    let private blockOf (interfaceName: string) (text: string) : string =
        let pattern =
            @"(?ms)^\s*Name\s*:\s*(?i:" + Regex.Escape interfaceName + @")\s*$.*?(?=^\s*Name\s*:|\z)"

        Regex.Match(text, pattern, RegexOptions.CultureInvariant, matchTimeout).Value

    /// The SSID line of a block. Only spaces and tabs are skipped around the value, never a line
    /// break: an empty "SSID :" line gives "", not the text of the following line. A line must
    /// begin with "SSID": "BSSID" and "AP BSSID" lines do not match.
    let private ssidLine =
        Regex(@"(?m)^[ \t]*SSID[ \t]*:[ \t]*(.*?)[ \t]*\r?$", RegexOptions.CultureInvariant, matchTimeout)

    /// SSID the interface is associated with, from the text of "netsh wlan show interfaces" with
    /// English labels; "" when the interface is not listed or has no SSID.
    let parseSsid (interfaceName: string) (text: string) : string =
        if String.IsNullOrEmpty interfaceName || String.IsNullOrEmpty text then
            ""
        else
            ssidLine.Match(blockOf interfaceName text).Groups.[1].Value

    /// SSID the interface is associated with, read with "netsh wlan show interfaces"; Error when
    /// the command could not be run or did not end in time. The exit code says nothing: it is 0
    /// also when there is no wireless interface.
    let ssid (timeout: TimeSpan) (interfaceName: string) : Result<string, string> =
        let result = Proc.run (netshPath ()) [ "wlan"; "show"; "interfaces" ] timeout

        if result.Error <> "" then
            Error(sprintf "netsh wlan show interfaces: %s" result.Error)
        elif result.TimedOut then
            Error(sprintf "netsh wlan show interfaces did not end within %g s: killed" timeout.TotalSeconds)
        else
            Ok(parseSsid interfaceName result.Output)

    /// The text the controller logs after a connection request: "exit=<code>; <output>".
    let connectText (result: ProcessResult) : string =
        let output = result.Output.Trim()

        match result.ExitCode with
        | Some code -> sprintf "exit=%d; %s" code output
        | None when result.TimedOut -> sprintf "exit=none (killed at the time limit); %s" output
        | None -> sprintf "exit=none (not run); %s" result.Error

    /// netsh wlan connect name=<profile> interface=<interface>. The request is asynchronous: the
    /// text only describes the outcome of the command. Changes the system.
    let connect (timeout: TimeSpan) (profile: string) (interfaceName: string) : string =
        Proc.run
            (netshPath ())
            [ "wlan"
              "connect"
              sprintf "name=%s" profile
              sprintf "interface=%s" interfaceName ]
            timeout
        |> connectText
