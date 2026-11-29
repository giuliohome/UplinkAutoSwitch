namespace UplinkAutoSwitch.Windows

open System
open System.Diagnostics
open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets
open System.Threading.Tasks
open UplinkAutoSwitch

/// The Internet probe of DESIGN.md, section 6.8: TCP connections that leave through one
/// interface only, so that the answer is about that uplink whatever route Windows prefers.
module Probe =
    /// IP_UNICAST_IF (ws2ipdef.h): the IPv4 interface a socket sends through, as an interface
    /// index in network byte order. With it a connection through an interface whose link is
    /// down fails with "network unreachable" instead of leaving through another one; on an
    /// interface whose device is disabled the option itself is refused.
    let private unicastInterface: SocketOptionName = enum 31

    /// The IPv4 interface index of the connection with this name.
    let interfaceIndex (name: string) : Result<int, string> =
        try
            let found =
                NetworkInterface.GetAllNetworkInterfaces()
                |> Array.tryFind (fun candidate -> String.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))

            match found with
            | None -> Error "no such connection"
            | Some candidate ->
                let ipv4 = candidate.GetIPProperties().GetIPv4Properties()

                if isNull ipv4 then
                    Error "IPv4 is not enabled on the connection"
                else
                    Ok ipv4.Index
        with error ->
            Error(Errors.describe error)

    /// True when the two networks, each an address with its prefix length, overlap: one of the
    /// addresses is inside the subnet of the other.
    let subnetsOverlap (first: IPAddress, firstPrefix: int) (second: IPAddress, secondPrefix: int) : bool =
        let bits (address: IPAddress) =
            let bytes = address.GetAddressBytes()
            (uint32 bytes.[0] <<< 24) ||| (uint32 bytes.[1] <<< 16) ||| (uint32 bytes.[2] <<< 8) ||| uint32 bytes.[3]

        let prefix = max 0 (min 32 (min firstPrefix secondPrefix))
        let mask = if prefix = 0 then 0u else UInt32.MaxValue <<< (32 - prefix)
        (bits first &&& mask) = (bits second &&& mask)

    /// The IPv4 addresses of the connection with this name, each with its prefix length; none
    /// when there is no such connection.
    let addresses (name: string) : (IPAddress * int) list =
        NetworkInterface.GetAllNetworkInterfaces()
        |> Array.tryFind (fun candidate -> String.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun candidate ->
            [ for unicast in candidate.GetIPProperties().UnicastAddresses do
                  // 169.254.x.x is what a connection gives itself without a network: not a subnet
                  // two uplinks share.
                  if
                      unicast.Address.AddressFamily = AddressFamily.InterNetwork
                      && not (unicast.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                  then
                      yield unicast.Address, unicast.PrefixLength ])
        |> Option.defaultValue []

    /// True when the two connections have IPv4 addresses in the same subnet.
    let shareSubnet (first: string) (second: string) : bool =
        let ofFirst = addresses first
        let ofSecond = addresses second
        ofFirst |> List.exists (fun one -> ofSecond |> List.exists (subnetsOverlap one))

    /// Starts one connection, tied to the interface when an index is given. The caller disposes
    /// the socket, which also ends a connection that is still being attempted.
    let private start (index: int option) (address: IPAddress, port: int) : Socket * Task =
        let socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)

        try
            match index with
            | Some value ->
                socket.SetSocketOption(SocketOptionLevel.IP, unicastInterface, IPAddress.HostToNetworkOrder value)
            | None -> ()

            let attempt = socket.ConnectAsync(address, port)

            // A connection that fails, or is cut by the dispose, must not surface later as an
            // exception nobody observed.
            attempt.ContinueWith((fun (failed: Task) -> failed.Exception |> ignore), TaskContinuationOptions.OnlyOnFaulted)
            |> ignore

            socket, attempt
        with _ ->
            socket.Dispose()
            reraise ()

    /// One round: every connection is probed at every target, all together. A connection
    /// passes as soon as one handshake completes and fails when none did by the time limit;
    /// one whose probes could not be started is "not sent". The index of each connection is
    /// given by the caller: Ok None sends through whatever route Windows picks (tests).
    /// clock runs from the start of the round: looking the interfaces up and starting the
    /// connections count towards the time limit.
    let private roundWithin
        (clock: Stopwatch)
        (timeout: TimeSpan)
        (targets: (IPAddress * int) list)
        (connections: (string * Result<int option, string>) list)
        : (string * ProbeOutcome) list =
        let sockets = ResizeArray<Socket>()

        try
            let started: (string * Result<Task list, string>) list =
                connections
                |> List.map (fun (name, index) ->
                    match index with
                    | Error reason -> name, Error reason
                    | Ok _ when List.isEmpty targets -> name, Error "no probe target"
                    | Ok index ->
                        try
                            let attempts =
                                targets
                                |> List.map (fun target ->
                                    let socket, attempt = start index target
                                    sockets.Add socket
                                    attempt)

                            name, Ok attempts
                        with error ->
                            name, Error(Errors.describe error))

            let passed (attempts: Task list) =
                attempts |> List.exists (fun attempt -> attempt.IsCompletedSuccessfully)

            let decided (outcome: Result<Task list, string>) =
                match outcome with
                | Error _ -> true
                | Ok attempts -> passed attempts || attempts |> List.forall (fun attempt -> attempt.IsCompleted)

            let all =
                started
                |> List.collect (fun (_, outcome) ->
                    match outcome with
                    | Ok attempts -> attempts
                    | Error _ -> [])
                |> Array.ofList

            let mutable waiting = true

            while waiting do
                let remaining = timeout - clock.Elapsed
                let pending = all |> Array.filter (fun attempt -> not attempt.IsCompleted)

                if remaining <= TimeSpan.Zero || pending.Length = 0 || started |> List.forall (snd >> decided) then
                    waiting <- false
                else
                    try
                        Task.WaitAny(pending, remaining) |> ignore
                    with _ ->
                        waiting <- false

            started
            |> List.map (fun (name, outcome) ->
                match outcome with
                | Error reason -> name, ProbeNotSent reason
                | Ok attempts -> name, (if passed attempts then ProbePassed else ProbeFailed))
        finally
            for socket in sockets do
                try
                    socket.Dispose()
                with _ ->
                    ()

    let roundThrough
        (timeout: TimeSpan)
        (targets: (IPAddress * int) list)
        (connections: (string * Result<int option, string>) list)
        : (string * ProbeOutcome) list =
        roundWithin (Stopwatch.StartNew()) timeout targets connections

    /// One round through the interfaces of the named connections.
    let round (timeout: TimeSpan) (targets: (IPAddress * int) list) (names: string list) : (string * ProbeOutcome) list =
        let clock = Stopwatch.StartNew()

        names
        |> List.map (fun name -> name, interfaceIndex name |> Result.map Some)
        |> roundWithin clock timeout targets
