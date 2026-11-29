module UplinkAutoSwitch.Windows.Tests.IcsComTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading
open Microsoft.Win32
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// The session code of IcsCom, run for real on objects that have the members of HNetCfg.HNetShare
// (the names are those of the type library of hnetcfg.dll) but belong to the test. The late-bound
// calls find the members of such an object by name, as they find those of the COM object, and a
// failure inside a member reaches the session wrapped by reflection, as a COM failure does.
// The real COM object answers "access denied" to this process, and its changes must never run
// in a test: what these tests cannot show is in the list of things to check as SYSTEM.

/// INetConnectionProps
type ShapedProps(name: string) =
    member _.Name: string = name

/// INetSharingConfiguration
type ShapedConfiguration(connection: IcsConnection) =
    member _.SharingEnabled: bool = connection.SharingEnabled()
    member _.SharingConnectionType: int = connection.ConnectionType()
    member _.DisableSharing() : unit = connection.DisableSharing()
    member _.EnableSharing(kind: int) : unit = connection.EnableSharing kind

/// A sharing configuration whose properties answer, but with these values, whatever they are.
type OddConfiguration(sharingEnabled: obj, sharingConnectionType: obj) =
    member _.SharingEnabled: obj = sharingEnabled
    member _.SharingConnectionType: obj = sharingConnectionType
    member _.DisableSharing() : unit = failwith "DisableSharing must not be reached"
    member _.EnableSharing(_kind: int) : unit = failwith "EnableSharing must not be reached"

/// INetSharingManager, the interface of HNetCfg.HNetShare, over the connections of a FakeHNet.
/// A connection is its position in the enumeration: like INetConnection, it has no member that a
/// session could use, so that its name and its sharing configuration can only come from here.
type ShapedShare(hnet: FakeHNet) =
    let connections: IcsConnection[] = hnet.Listing().Connections |> Array.ofList
    let asked = ResizeArray<string>()
    let failures = Dictionary<string, exn>()
    let withoutConfiguration = HashSet<string>()
    let otherConfigurations = Dictionary<string, obj>()

    let mutable enumeration: unit -> obj =
        fun () -> box (ResizeArray<obj>(connections |> Array.mapi (fun index _ -> box index)))

    let check (call: string) : unit =
        match failures.TryGetValue call with
        | true, error -> raise error
        | _ -> ()

    let connectionAt (connection: obj) : IcsConnection =
        connections.[Convert.ToInt32 connection]

    /// Replaces what EnumEveryConnection returns.
    member _.EnumerationIs(result: unit -> obj) : unit = enumeration <- result

    /// Makes a member throw: "EnumEveryConnection", "NetConnectionProps <name>" or
    /// "INetSharingConfigurationForINetConnection <name>".
    member _.FailOn(call: string, error: exn) : unit = failures.[call] <- error

    /// Makes INetSharingConfigurationForINetConnection return nothing for a connection.
    member _.NoConfigurationFor(name: string) : unit = withoutConfiguration.Add name |> ignore

    /// Makes INetSharingConfigurationForINetConnection return this object for a connection.
    member _.ConfigurationIs(name: string, configuration: obj) : unit = otherConfigurations.[name] <- configuration

    /// The connections whose sharing configuration was asked for, in order.
    member _.ConfigurationsAsked: string list = List.ofSeq asked

    // ---- the members of INetSharingManager that a session uses ----

    member _.EnumEveryConnection: obj =
        check "EnumEveryConnection"
        enumeration ()

    member _.NetConnectionProps
        with get (connection: obj): obj =
            let name = (connectionAt connection).Name
            check ("NetConnectionProps " + name)
            box (ShapedProps name)

    member _.INetSharingConfigurationForINetConnection
        with get (connection: obj): obj =
            let found = connectionAt connection
            asked.Add found.Name
            check ("INetSharingConfigurationForINetConnection " + found.Name)

            if withoutConfiguration.Contains found.Name then
                null
            else
                match otherConfigurations.TryGetValue found.Name with
                | true, other -> other
                | _ -> box (ShapedConfiguration found)

let private usb = "Ethernet_Uplink"
let private wifi = "Wi-Fi 9"
let private power = "Ethernet_Private"

/// The three connections of the PC, none sharing.
let private idle () : FakeHNet =
    let hnet = FakeHNet()
    hnet.Add usb
    hnet.Add wifi
    hnet.Add power
    hnet

/// Sharing source -> Ethernet_Private.
let private sharing (source: string) : FakeHNet =
    let hnet = FakeHNet()

    for name in [ usb; wifi ] do
        if name = source then hnet.Add(name, 0) else hnet.Add name

    hnet.Add(power, 1)
    hnet

/// The sessions of IcsCom, working on this object instead of HNetCfg.HNetShare.
let private sessionsOf (share: ShapedShare) : IcsSessions =
    IcsCom.sessionsOn (fun () -> box share) names

let private rpcFailure () : exn =
    COMException("The RPC server is unavailable.", 0x800706BA |> int) :> exn

// ---- what a session does -----------------------------------------------------------------------

[<Fact>]
let ``a read session finds the connections by their names and gives their roles, changing nothing`` () =
    let hnet = sharing wifi
    Assert.Equal(Ok(allListed [ wifi ] [ power ]), (sessionsOf (ShapedShare hnet)).Read())
    Assert.Equal(Ok(allListed [ usb ] [ power ]), (sessionsOf (ShapedShare(sharing usb))).Read())
    Assert.Equal(Ok allListedOff, (sessionsOf (ShapedShare(idle ()))).Read())
    Assert.Empty hnet.Changes

[<Fact>]
let ``the sharing configuration is asked only for the connections of the topology`` () =
    let hnet = FakeHNet()
    hnet.Add "Ethernet 5"
    hnet.Add usb
    hnet.Add("vEthernet (WSL)", 0)
    hnet.Add wifi
    hnet.Add power
    hnet.Add "Bluetooth Network Connection"
    let share = ShapedShare hnet
    Assert.Equal(Ok allListedOff, (sessionsOf share).Read())
    Assert.Equal<string list>([ usb; wifi; power ], share.ConfigurationsAsked)
    Assert.DoesNotContain("SharingEnabled vEthernet (WSL)", hnet.Reads)

[<Fact>]
let ``a read session says which connections it examined: a Wi-Fi that the enumeration does not contain is not among them`` () =
    // What HNetShare enumerates decides: the Wi-Fi connection is not there, the read succeeds, and
    // its result does not vouch for the Wi-Fi (the engine then leaves the Wi-Fi device enabled).
    let hnet = FakeHNet()
    hnet.Add "Ethernet 5"
    hnet.Add(usb, 0)
    hnet.Add(power, 1)
    let share = ShapedShare hnet

    match (sessionsOf share).Read() with
    | Ok state ->
        Assert.Equal<string list>([ usb ], state.Public)
        Assert.Equal<string list>([ power ], state.Private)
        Assert.Equal<string list>([ power; usb ], state.Listed)
        Assert.False(IcsState.provesNotPublic wifi state)
        Assert.True(IcsState.provesNotPublic power state)
    | Error message -> failwith message

    Assert.Equal<string list>([ usb; power ], share.ConfigurationsAsked)

[<Fact>]
let ``a read session lists a Wi-Fi that the enumeration contains, public or not, and the private side always`` () =
    match (sessionsOf (ShapedShare(sharing usb))).Read() with
    | Ok state ->
        Assert.Contains(wifi, state.Listed)
        Assert.Contains(power, state.Listed)
        Assert.DoesNotContain(wifi, state.Public)
        Assert.True(IcsState.provesNotPublic wifi state)
    | Error message -> failwith message

    match (sessionsOf (ShapedShare(sharing wifi))).Read() with
    | Ok state ->
        Assert.Contains(wifi, state.Listed)
        Assert.Contains(power, state.Listed)
        Assert.Contains(wifi, state.Public)
        Assert.False(IcsState.provesNotPublic wifi state)
    | Error message -> failwith message

[<Fact>]
let ``a Wi-Fi that is enumerated but whose sharing configuration cannot be had is never reported as examined: the read fails`` () =
    let hnet = sharing usb
    let share = ShapedShare hnet
    share.NoConfigurationFor wifi
    Assert.Equal(Error "HNetShare gave no sharing configuration for 'Wi-Fi 9'", (sessionsOf share).Read())

[<Fact>]
let ``a disable session calls DisableSharing on the public side, then on the private side, and returns both names`` () =
    let hnet = sharing wifi
    Assert.Equal(Ok [ wifi; power ], (sessionsOf (ShapedShare hnet)).Disable())
    Assert.Equal<string list>([ "DisableSharing Wi-Fi 9"; "DisableSharing Ethernet_Private" ], hnet.Changes)
    Assert.Equal(Ok allListedOff, (sessionsOf (ShapedShare hnet)).Read())
    // Nothing left to switch off.
    Assert.Equal(Ok [], (sessionsOf (ShapedShare hnet)).Disable())

[<Fact>]
let ``an enable session switches the old sharing off, then calls EnableSharing(0) on the source and EnableSharing(1) on the private side`` () =
    let hnet = sharing wifi
    Assert.Equal(Ok(), (sessionsOf (ShapedShare hnet)).Enable(usb, power))

    Assert.Equal<string list>(
        [ "DisableSharing Wi-Fi 9"
          "DisableSharing Ethernet_Private"
          "EnableSharing(0) Ethernet_Uplink"
          "EnableSharing(1) Ethernet_Private" ],
        hnet.Changes
    )

    match (sessionsOf (ShapedShare hnet)).Read() with
    | Ok state -> Assert.True(IcsState.isExactly usb power state, IcsState.describe state)
    | Error message -> failwith message

[<Fact>]
let ``every session creates an object of its own`` () =
    let hnet = sharing wifi
    let created = Counter()

    let sessions =
        IcsCom.sessionsOn
            (fun () ->
                created.Increment()
                box (ShapedShare hnet))
            names

    sessions.Read() |> ignore
    sessions.Read() |> ignore
    sessions.Disable() |> ignore
    sessions.Enable(usb, power) |> ignore
    Assert.Equal(4, created.Value)

[<Fact>]
let ``an enable session for a pair outside the topology is refused before an object is created`` () =
    let created = Counter()

    let sessions =
        IcsCom.sessionsOn
            (fun () ->
                created.Increment()
                forbidden "creating HNetShare")
            names

    Assert.Equal(
        Error "'Ethernet 5' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)",
        sessions.Enable("Ethernet 5", power)
    )

    Assert.Equal(
        Error "'Wi-Fi' is not the private connection of this service ('Ethernet_Private')",
        sessions.Enable(wifi, "Wi-Fi")
    )

    Assert.Equal(0, created.Value)

// ---- failures ----------------------------------------------------------------------------------

[<Fact>]
let ``access denied at the enumeration, which is what a process without elevation gets, is an Error with type, HRESULT and message`` () =
    let hnet = sharing wifi
    let share = ShapedShare hnet
    share.FailOn("EnumEveryConnection", UnauthorizedAccessException "Access is denied.")
    let text = "HNetShare.EnumEveryConnection: UnauthorizedAccessException 0x80070005: Access is denied."
    let sessions = sessionsOf share
    Assert.Equal(Error text, sessions.Read())
    Assert.Equal(Error text, sessions.Disable())
    Assert.Equal(Error text, sessions.Enable(usb, power))
    Assert.Empty hnet.Changes
    Assert.Empty share.ConfigurationsAsked

[<Fact>]
let ``an enumeration that returns nothing is an Error, never a state without sharing`` () =
    let hnet = sharing wifi
    let share = ShapedShare hnet
    share.EnumerationIs(fun () -> null)
    let sessions = sessionsOf share
    Assert.Equal(Error "HNetShare.EnumEveryConnection returned nothing", sessions.Read())
    Assert.Equal(Error "HNetShare.EnumEveryConnection returned nothing", sessions.Disable())
    Assert.Empty hnet.Changes

[<Fact>]
let ``an enumeration that cannot be walked is an Error that names the step, never a state without sharing`` () =
    let hnet = sharing wifi
    let share = ShapedShare hnet
    // Something that is not a collection in the place of the connections.
    share.EnumerationIs(fun () -> box 5)
    let sessions = sessionsOf share

    for result in [ sessions.Read() |> Result.map ignore; sessions.Disable() |> Result.map ignore; sessions.Enable(usb, power) ] do
        match result with
        | Error message -> Assert.StartsWith("enumerating the connections of HNetShare: MissingMethodException 0x80131513:", message)
        | Ok() -> failwith "a session succeeded on an enumeration that cannot be walked"

    Assert.Empty hnet.Changes
    Assert.Empty share.ConfigurationsAsked

[<Fact>]
let ``an enumeration without connections is an Error: the private connection is not listed`` () =
    let hnet = sharing wifi
    let share = ShapedShare hnet
    share.EnumerationIs(fun () -> box (ResizeArray<obj>()))
    let text = "HNetCfg does not list 'Ethernet_Private' (connections seen: 0): the ICS state is unknown"
    let sessions = sessionsOf share
    Assert.Equal(Error text, sessions.Read())
    Assert.Equal(Error text, sessions.Disable())
    Assert.Equal(Error text, sessions.Enable(usb, power))
    Assert.Empty hnet.Changes

[<Fact>]
let ``a connection whose name cannot be read fails the session, whatever it is: it could be one of the three`` () =
    let hnet = sharing wifi
    hnet.Add "Broken VPN"
    let share = ShapedShare hnet
    share.FailOn("NetConnectionProps Broken VPN", rpcFailure ())
    let text = "HNetShare.NetConnectionProps: COMException 0x800706BA: The RPC server is unavailable."
    let sessions = sessionsOf share
    Assert.Equal(Error text, sessions.Read())
    Assert.Equal(Error text, sessions.Disable())
    Assert.Equal(Error text, sessions.Enable(usb, power))
    Assert.Empty hnet.Changes

[<Fact>]
let ``a sharing configuration that cannot be had fails the session and names the connection`` () =
    let hnet = sharing wifi
    let failing = ShapedShare hnet
    failing.FailOn("INetSharingConfigurationForINetConnection Wi-Fi 9", InvalidCastException "No such interface supported")

    Assert.Equal(
        Error
            "HNetShare.INetSharingConfigurationForINetConnection of 'Wi-Fi 9': InvalidCastException 0x80004002: No such interface supported",
        (sessionsOf failing).Read()
    )

    let missing = ShapedShare hnet
    missing.NoConfigurationFor wifi
    Assert.Equal(Error "HNetShare gave no sharing configuration for 'Wi-Fi 9'", (sessionsOf missing).Read())
    Assert.Equal(Error "HNetShare gave no sharing configuration for 'Wi-Fi 9'", (sessionsOf missing).Disable())
    Assert.Empty hnet.Changes

[<Fact>]
let ``an object that cannot be created is an Error that says so`` () =
    let failing =
        IcsCom.sessionsOn (fun () -> failwith "COM class 'HNetCfg.HNetShare' is not registered") names

    Assert.Equal(
        Error "creating HNetCfg.HNetShare: Exception 0x80131500: COM class 'HNetCfg.HNetShare' is not registered",
        failing.Read()
    )

    let nothing = IcsCom.sessionsOn (fun () -> null) names
    Assert.Equal(Error "creating HNetCfg.HNetShare gave no object", nothing.Read())
    Assert.Equal(Error "creating HNetCfg.HNetShare gave no object", nothing.Disable())

[<Fact>]
let ``a failure inside a member of the sharing configuration arrives with the call, the type and the HRESULT`` () =
    // The members are reached by name: their failures arrive wrapped, as those of a COM call do.
    let reading = sharing wifi
    reading.FailOn("SharingEnabled Wi-Fi 9", rpcFailure ())

    Assert.Equal(
        Error "SharingEnabled of 'Wi-Fi 9': COMException 0x800706BA: The RPC server is unavailable.",
        (sessionsOf (ShapedShare reading)).Read()
    )

    let disabling = sharing wifi
    disabling.FailOn("DisableSharing Ethernet_Private", UnauthorizedAccessException "Access is denied.")

    Assert.Equal(
        Error
            "DisableSharing on 'Ethernet_Private': UnauthorizedAccessException 0x80070005: Access is denied.; sharing was already switched off on [Wi-Fi 9]",
        (sessionsOf (ShapedShare disabling)).Disable()
    )

    let enabling = sharing wifi
    enabling.FailOn("EnableSharing(1) Ethernet_Private", rpcFailure ())

    Assert.Equal(
        Error
            "EnableSharing(private) on 'Ethernet_Private': COMException 0x800706BA: The RPC server is unavailable.; sharing was already switched off on [Wi-Fi 9, Ethernet_Private]; 'Ethernet_Uplink' was already made public",
        (sessionsOf (ShapedShare enabling)).Enable(usb, power)
    )

/// A read on the three connections with the cable shared, where the sharing configuration of the
/// Wi-Fi answers with these values.
let private readWithWifiAnswering (sharingEnabled: obj) (sharingConnectionType: obj) : Result<IcsState, string> =
    let share = ShapedShare(sharing usb)
    share.ConfigurationIs(wifi, box (OddConfiguration(sharingEnabled, sharingConnectionType)))
    (sessionsOf share).Read()

[<Fact>]
let ``a sharing property that answers without a value fails the session: it is never read as not sharing`` () =
    Assert.Equal(
        Error "SharingEnabled of 'Wi-Fi 9': Exception 0x80131500: the property has no value",
        readWithWifiAnswering null (box 0)
    )

    Assert.Equal(
        Error "SharingEnabled of 'Wi-Fi 9': Exception 0x80131500: the property has no value",
        readWithWifiAnswering (box DBNull.Value) (box 0)
    )

    // The role of a connection that shares.
    Assert.Equal(
        Error "SharingConnectionType of 'Wi-Fi 9': Exception 0x80131500: the property has no value",
        readWithWifiAnswering (box true) null
    )

    // A change does not rest on such an answer either.
    let hnet = sharing usb
    let share = ShapedShare hnet
    share.ConfigurationIs(power, box (OddConfiguration(null, null)))

    match (sessionsOf share).Enable(wifi, power) with
    | Error message ->
        Assert.StartsWith("SharingEnabled of 'Ethernet_Private': Exception 0x80131500: the property has no value", message)
    | Ok() -> failwith "the session went ahead on a property without a value"

[<Fact>]
let ``sharing properties are understood in the types COM may hand them over in, and a role that is not one of the two is refused`` () =
    // VARIANT_BOOL and the role arrive as Boolean and Int32; other integer types mean the same.
    Assert.Equal(Ok(allListed [ usb ] [ power ]), readWithWifiAnswering (box false) (box 0))
    Assert.Equal(Ok(allListed [ usb; wifi ] [ power ]), readWithWifiAnswering (box true) (box 0))
    Assert.Equal(Ok(allListed [ usb ] [ power; wifi ]), readWithWifiAnswering (box true) (box 1))
    Assert.Equal(Ok(allListed [ usb; wifi ] [ power ]), readWithWifiAnswering (box -1s) (box 0s))
    Assert.Equal(Ok(allListed [ usb ] [ power; wifi ]), readWithWifiAnswering (box 1) (box 1u))
    Assert.Equal(Ok(allListed [ usb ] [ power ]), readWithWifiAnswering (box 0s) (box 7))

    Assert.Equal(
        Error "SharingConnectionType of 'Wi-Fi 9' is 2: neither public (0) nor private (1)",
        readWithWifiAnswering (box true) (box 2)
    )

    match readWithWifiAnswering (box "perhaps") (box 0) with
    | Error message -> Assert.StartsWith("SharingEnabled of 'Wi-Fi 9': FormatException 0x80131537:", message)
    | Ok state -> failwithf "the read answered %s" (IcsState.describe state)

// ---- COM objects in a session --------------------------------------------------------------------

/// True when the COM object was released: it cannot be used any more.
let private released (item: obj) : bool =
    try
        ComLate.get item "Count" |> ignore
        false
    with error ->
        Errors.unwrap error :? InvalidComObjectException

[<Fact>]
let ``the connections are enumerated from a COM collection, which the session lets go of`` () =
    // A real COM collection in the place of the one of HNetShare: a Scripting.Dictionary, whose
    // enumeration gives its keys. It lives in memory only.
    onSta (fun () ->
        let hnet = sharing wifi
        let share = ShapedShare hnet
        let dictionary = ComLate.create "Scripting.Dictionary"

        try
            for index in 0..2 do
                ComLate.call dictionary "Add" [ box index; box "a connection" ] |> ignore

            share.EnumerationIs(fun () -> dictionary)
            Assert.False(released dictionary)
            Assert.Equal(Ok(allListed [ wifi ] [ power ]), (sessionsOf share).Read())
            Assert.Equal<string list>([ usb; wifi; power ], share.ConfigurationsAsked)
            Assert.True(released dictionary)
        finally
            ComLate.release dictionary)

[<Fact>]
let ``a session lets go of its COM objects also when it fails`` () =
    onSta (fun () ->
        // An object that is not HNetShare: the first call on it fails with "unknown name".
        let created = ComLate.create "Scripting.Dictionary"

        try
            let sessions = IcsCom.sessionsOn (fun () -> created) names

            match sessions.Read() with
            | Error message -> Assert.StartsWith("HNetShare.EnumEveryConnection: COMException 0x80020006:", message)
            | Ok state -> failwithf "the read answered %s" (IcsState.describe state)

            Assert.True(released created)
        finally
            ComLate.release created

        // A collection that the session got, when a later step fails.
        let hnet = sharing wifi
        let share = ShapedShare hnet
        share.FailOn("NetConnectionProps Wi-Fi 9", rpcFailure ())
        let dictionary = ComLate.create "Scripting.Dictionary"

        try
            for index in 0..2 do
                ComLate.call dictionary "Add" [ box index; box "a connection" ] |> ignore

            share.EnumerationIs(fun () -> dictionary)

            Assert.Equal(
                Error "HNetShare.NetConnectionProps: COMException 0x800706BA: The RPC server is unavailable.",
                (sessionsOf share).Disable()
            )

            Assert.True(released dictionary)
            Assert.Empty hnet.Changes
        finally
            ComLate.release dictionary)

// ---- the chain above the sessions ---------------------------------------------------------------

[<Fact>]
let ``through the port, the object is created and used on the STA thread of its session`` () =
    within 60.0 (fun () ->
        let hnet = sharing wifi
        let caller = Environment.CurrentManagedThreadId
        let seen = ConcurrentQueue<ApartmentState * int>()

        let create () : obj =
            seen.Enqueue((Thread.CurrentThread.GetApartmentState(), Environment.CurrentManagedThreadId))
            box (ShapedShare hnet)

        let port = IcsPort(IcsCom.sessionsOn create names, TimeSpan.FromSeconds 30.0, ignore)
        Assert.Equal(Ok(allListed [ wifi ] [ power ]), port.Read())
        Assert.Equal(Ok [ wifi; power ], port.Disable())
        let sessions = List.ofSeq seen
        Assert.Equal(2, sessions.Length)

        for (apartment, thread) in sessions do
            Assert.Equal(ApartmentState.STA, apartment)
            Assert.NotEqual(caller, thread))

[<Fact>]
let ``the whole chain runs, from the ports of the engine to the object: read, enable, read, disable, read`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let hnet = idle ()

        let ports =
            WindowsPorts(
                { TestSettings.settings with
                    OperationTimeoutSeconds = 30.0 },
                folder.File "service.log",
                // A key that nothing here creates: no marker is set.
                markers = MarkerStore(RegistryHive.CurrentUser, @"Software\UplinkAutoSwitch.Tests\never-created"),
                icsSessions = IcsCom.sessionsOn (fun () -> box (ShapedShare hnet)) names,
                actions = forbiddenActions
            )
            :> IPorts

        Assert.Equal(Ok allListedOff, ports.ReadIcs())
        Assert.Equal(Ok(), ports.EnableIcsRaw(usb, power))

        match ports.ReadIcs() with
        | Ok state ->
            Assert.True(IcsState.isExactly usb power state, IcsState.describe state)
            // The Wi-Fi was examined too: this read proves that it is not the public side.
            Assert.True(IcsState.provesNotPublic wifi state)
        | Error message -> failwith message

        Assert.Equal(Ok [ usb; power ], ports.DisableIcsRaw())
        Assert.Equal(Ok allListedOff, ports.ReadIcs())

        Assert.Equal<string list>(
            [ "EnableSharing(0) Ethernet_Uplink"
              "EnableSharing(1) Ethernet_Private"
              "DisableSharing Ethernet_Uplink"
              "DisableSharing Ethernet_Private" ],
            hnet.Changes
        ))

[<Fact>]
let ``through the ports of the engine, a read tells which connections it examined`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()

        let portsOver (hnet: FakeHNet) : IPorts =
            WindowsPorts(
                { TestSettings.settings with
                    OperationTimeoutSeconds = 30.0 },
                folder.File "service.log",
                markers = MarkerStore(RegistryHive.CurrentUser, @"Software\UplinkAutoSwitch.Tests\never-created"),
                icsSessions = IcsCom.sessionsOn (fun () -> box (ShapedShare hnet)) names,
                actions = forbiddenActions
            )
            :> IPorts

        // Wi-Fi absent from the enumeration: Ok, and not in Listed.
        let withoutWifi = FakeHNet()
        withoutWifi.Add(usb, 0)
        withoutWifi.Add(power, 1)

        match (portsOver withoutWifi).ReadIcs() with
        | Ok state ->
            Assert.Equal<string list>([ power; usb ], state.Listed)
            Assert.False(IcsState.provesNotPublic wifi state)
        | Error message -> failwith message

        // Wi-Fi present and not sharing: in Listed, not in Public.
        match (portsOver (sharing usb)).ReadIcs() with
        | Ok state ->
            Assert.Equal<string list>([ power; usb; wifi ], state.Listed)
            Assert.DoesNotContain(wifi, state.Public)
            Assert.True(IcsState.provesNotPublic wifi state)
        | Error message -> failwith message

        // Wi-Fi present and public: in Listed and in Public.
        match (portsOver (sharing wifi)).ReadIcs() with
        | Ok state ->
            Assert.Equal<string list>([ power; usb; wifi ], state.Listed)
            Assert.Equal<string list>([ wifi ], state.Public)
            Assert.False(IcsState.provesNotPublic wifi state)
        | Error message -> failwith message

        // The private side absent: not a state at all.
        let withoutPrivate = FakeHNet()
        withoutPrivate.Add usb
        withoutPrivate.Add(wifi, 0)

        Assert.Equal(
            Error "HNetCfg does not list 'Ethernet_Private' (connections seen: 2): the ICS state is unknown",
            (portsOver withoutPrivate).ReadIcs()
        ))
