module UplinkAutoSwitch.Windows.Tests.IcsOpsTests

open System
open System.Runtime.InteropServices
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

// What a session does with the connections Windows lists, on an HNetCfg kept in memory.
// No COM object is involved.

let private usb = "Ethernet_Uplink"
let private wifi = "Wi-Fi 9"
let private power = "Ethernet_Private"

/// The three connections of the PC among others, none sharing.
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

let private comFailure () : exn =
    COMException("The RPC server is unavailable.", 0x800706BA |> int) :> exn

// ---- read ------------------------------------------------------------------------------------

[<Fact>]
let ``read gives no roles when nothing is shared`` () =
    let hnet = idle ()
    Assert.Equal(Ok allListedOff, IcsOps.read names (hnet.Listing()))
    Assert.False(IcsState.isOn allListedOff)

[<Fact>]
let ``read gives the public and the private side`` () =
    Assert.Equal(Ok(allListed [ wifi ] [ power ]), IcsOps.read names ((sharing wifi).Listing()))
    Assert.Equal(Ok(allListed [ usb ] [ power ]), IcsOps.read names ((sharing usb).Listing()))

[<Fact>]
let ``read changes nothing`` () =
    let hnet = sharing wifi
    IcsOps.read names (hnet.Listing()) |> ignore
    Assert.Empty hnet.Changes
    Assert.Equal<(string * int option) list>([ usb, None; wifi, Some 0; power, Some 1 ], hnet.Roles)

[<Theory>]
[<InlineData(0)>]
[<InlineData(7)>]
let ``read is an error when the private connection is not listed, whatever else is`` (seen: int) =
    // An enumeration that lists nothing must never read as "ICS off".
    let empty = FakeHNet()

    Assert.Equal(
        Error(sprintf "HNetCfg does not list 'Ethernet_Private' (connections seen: %d): the ICS state is unknown" seen),
        IcsOps.read names (empty.Listing seen)
    )

    let publicOnly = FakeHNet()
    publicOnly.Add usb
    publicOnly.Add(wifi, 0)

    Assert.Equal(
        Error(sprintf "HNetCfg does not list 'Ethernet_Private' (connections seen: %d): the ICS state is unknown" seen),
        IcsOps.read names (publicOnly.Listing seen)
    )

[<Fact>]
let ``read works when the public connections are not listed`` () =
    // Only what the enumeration contains was examined, and only that is in Listed.
    let alone = FakeHNet()
    alone.Add power
    Assert.Equal(Ok(IcsState.createListed [] [] [ power ]), IcsOps.read names (alone.Listing 12))

    let wifiMissing = FakeHNet()
    wifiMissing.Add(usb, 0)
    wifiMissing.Add(power, 1)

    Assert.Equal(
        Ok(IcsState.createListed [ usb ] [ power ] [ usb; power ]),
        IcsOps.read names (wifiMissing.Listing 12)
    )

[<Fact>]
let ``read gives the names in the configured spelling, which is what the engine compares`` () =
    let hnet = FakeHNet()
    hnet.Add("ETHERNET_UPLINK")
    hnet.Add("wi-fi 9", 0)
    hnet.Add("ethernet_private", 1)

    match IcsOps.read names (hnet.Listing()) with
    | Ok state ->
        Assert.Equal<string list>([ "Wi-Fi 9" ], state.Public)
        Assert.Equal<string list>([ "Ethernet_Private" ], state.Private)
        Assert.Equal<string list>([ "Ethernet_Private"; "Ethernet_Uplink"; "Wi-Fi 9" ], state.Listed)
        Assert.True(IcsState.isExactly "Wi-Fi 9" "Ethernet_Private" state)
    | Error message -> failwith message

[<Fact>]
let ``read ignores a connection that is not part of the topology, even one that shares`` () =
    let hnet = idle ()
    hnet.Add("Ethernet 5", 0)
    hnet.Add("vEthernet (WSL)", 1)
    Assert.Equal(Ok allListedOff, IcsOps.read names (hnet.Listing()))
    Assert.DoesNotContain("SharingEnabled Ethernet 5", hnet.Reads)

[<Fact>]
let ``read reports a public candidate that shares as a private side for what it is`` () =
    let hnet = FakeHNet()
    hnet.Add(usb, 1)
    hnet.Add wifi
    hnet.Add power
    Assert.Equal(Ok(allListed [] [ usb ]), IcsOps.read names (hnet.Listing()))

[<Fact>]
let ``read asks for the role only of a connection that shares`` () =
    let hnet = sharing wifi
    IcsOps.read names (hnet.Listing()) |> ignore

    Assert.Equal<string list>(
        [ "SharingEnabled Ethernet_Uplink"
          "SharingEnabled Wi-Fi 9"
          "SharingConnectionType Wi-Fi 9"
          "SharingEnabled Ethernet_Private"
          "SharingConnectionType Ethernet_Private" ],
        hnet.Reads
    )

[<Fact>]
let ``read is an error that names the call and carries type, HRESULT and message when a COM call fails`` () =
    let hnet = sharing wifi
    hnet.FailOn("SharingEnabled Wi-Fi 9", comFailure ())

    Assert.Equal(
        Error "SharingEnabled of 'Wi-Fi 9': COMException 0x800706BA: The RPC server is unavailable.",
        IcsOps.read names (hnet.Listing())
    )

    let other = sharing wifi
    other.FailOn("SharingConnectionType Ethernet_Private", UnauthorizedAccessException "Access is denied.")

    Assert.Equal(
        Error "SharingConnectionType of 'Ethernet_Private': UnauthorizedAccessException 0x80070005: Access is denied.",
        IcsOps.read names (other.Listing())
    )

[<Fact>]
let ``read counts a connection listed twice once`` () =
    let hnet = FakeHNet()
    hnet.Add(wifi, 0)
    hnet.Add(wifi, 0)
    hnet.Add(power, 1)

    Assert.Equal(
        Ok(IcsState.createListed [ wifi ] [ power ] [ wifi; power ]),
        IcsOps.read names (hnet.Listing())
    )

// ---- what a read examined (IcsState.Listed) --------------------------------------------------
// The engine disables the Wi-Fi device only after a read that proves that the Wi-Fi connection is
// not a public side (property P2). A read proves that only for a connection it examined.

let private readOk (hnet: FakeHNet) (seen: int) : IcsState =
    match IcsOps.read names (hnet.Listing seen) with
    | Ok state -> state
    | Error message -> failwithf "the read failed: %s" message

[<Fact>]
let ``a Wi-Fi connection that the enumeration does not contain is not in Listed, and the read still succeeds`` () =
    let cableShared = FakeHNet()
    cableShared.Add(usb, 0)
    cableShared.Add(power, 1)
    let state = readOk cableShared 12
    Assert.DoesNotContain(wifi, state.Listed)
    Assert.Equal<string list>([ power; usb ], state.Listed)
    Assert.Equal<string list>([ usb ], state.Public)
    Assert.Equal<string list>([ power ], state.Private)
    // Not examined: this read does not prove that the Wi-Fi shares nothing.
    Assert.False(IcsState.provesNotPublic wifi state)

    // The same when nothing is shared at all: "off" says nothing about a connection not listed.
    let nothingShared = FakeHNet()
    nothingShared.Add usb
    nothingShared.Add power
    let off = readOk nothingShared 12
    Assert.False(IcsState.isOn off)
    Assert.DoesNotContain(wifi, off.Listed)
    Assert.False(IcsState.provesNotPublic wifi off)
    Assert.True(IcsState.provesNotPublic usb off)

[<Fact>]
let ``a Wi-Fi connection that is listed and does not share is in Listed and not in Public`` () =
    for hnet in [ idle (); sharing usb ] do
        let state = readOk hnet 12
        Assert.Contains(wifi, state.Listed)
        Assert.DoesNotContain(wifi, state.Public)
        Assert.DoesNotContain(wifi, state.Private)
        // Examined and found not public: what the engine needs before it disables the device.
        Assert.True(IcsState.provesNotPublic wifi state)

[<Fact>]
let ``a Wi-Fi connection that is listed and public is in Listed and in Public`` () =
    let state = readOk (sharing wifi) 12
    Assert.Contains(wifi, state.Listed)
    Assert.Contains(wifi, state.Public)
    Assert.False(IcsState.provesNotPublic wifi state)
    // The cable was examined as well, and it is not the public side.
    Assert.True(IcsState.provesNotPublic usb state)

[<Fact>]
let ``a Wi-Fi connection that is listed and shares as a private side is in Listed, and is not a public side`` () =
    let hnet = FakeHNet()
    hnet.Add usb
    hnet.Add(wifi, 1)
    hnet.Add power
    let state = readOk hnet 3
    Assert.Equal<string list>([ wifi ], state.Private)
    Assert.Contains(wifi, state.Listed)
    Assert.True(IcsState.provesNotPublic wifi state)

/// Every shape of enumeration for which a read succeeds: (description, connections as name and role).
let private readable: (string * (string * int option) list) list =
    [ "the three connections, none sharing", [ usb, None; wifi, None; power, None ]
      "Wi-Fi shared", [ usb, None; wifi, Some 0; power, Some 1 ]
      "cable shared", [ usb, Some 0; wifi, None; power, Some 1 ]
      "the private side alone", [ power, None ]
      "the private side alone, sharing", [ power, Some 1 ]
      "Wi-Fi missing", [ usb, Some 0; power, Some 1 ]
      "cable missing", [ wifi, Some 0; power, Some 1 ]
      "the private side sharing as a public side", [ usb, None; wifi, None; power, Some 0 ]
      "two public sides", [ usb, Some 0; wifi, Some 0; power, Some 1 ]
      "half configured: a public side only", [ usb, Some 0; wifi, None; power, None ]
      "other spellings", [ "ETHERNET_UPLINK", None; "wi-fi 9", Some 0; "ethernet_private", Some 1 ]
      "a connection listed twice", [ wifi, Some 0; wifi, None; power, Some 1; power, Some 1 ]
      "strangers around", [ "Ethernet 5", Some 0; usb, None; power, None; "vEthernet (WSL)", Some 1 ] ]

let private enumeration (connections: (string * int option) list) : FakeHNet =
    let hnet = FakeHNet()

    for (name, role) in connections do
        match role with
        | Some kind -> hnet.Add(name, kind)
        | None -> hnet.Add name

    hnet

[<Fact>]
let ``the private side is in Listed whenever the read succeeds`` () =
    for (description, connections) in readable do
        let state = readOk (enumeration connections) 20
        Assert.True(List.contains power state.Listed, description)

    // And without the private side there is no successful read at all.
    for (description, connections) in readable do
        let withoutPrivate =
            connections |> List.filter (fun (name, _) -> not (IcsNames.same name power))

        Assert.True(Result.isError (IcsOps.read names ((enumeration withoutPrivate).Listing 20)), description)

[<Fact>]
let ``Listed is exactly the connections of the topology that the enumeration contains, in the configured spelling, sorted, each once`` () =
    for (description, connections) in readable do
        let state = readOk (enumeration connections) 20

        let expected =
            IcsNames.all names
            |> List.filter (fun name -> connections |> List.exists (fun (reported, _) -> IcsNames.same reported name))
            |> List.sort

        Assert.True((expected = state.Listed), sprintf "%s: Listed is %A" description state.Listed)

[<Fact>]
let ``every connection that shares is in Listed`` () =
    for (description, connections) in readable do
        let state = readOk (enumeration connections) 20

        for name in state.Public @ state.Private do
            Assert.True(List.contains name state.Listed, sprintf "%s: %s is missing from Listed" description name)

[<Fact>]
let ``a connection outside the topology is never in Listed, whether it shares or not`` () =
    let hnet = idle ()
    hnet.Add("Ethernet 5", 0)
    hnet.Add "Bluetooth Network Connection"
    let state = readOk hnet 5
    Assert.Equal<string list>([ power; usb; wifi ], state.Listed)

[<Fact>]
let ``a connection whose sharing properties cannot be read is not reported as examined: the whole read fails`` () =
    // Wi-Fi is in the enumeration, but its SharingEnabled cannot be read. A state that left it out
    // of Listed, or put it there unread, would both be wrong: the read is an Error.
    let unreadable = sharing usb
    unreadable.FailOn("SharingEnabled Wi-Fi 9", comFailure ())
    Assert.True(Result.isError (IcsOps.read names (unreadable.Listing())))

    // The same when it shares and its role cannot be read.
    let roleUnknown = sharing wifi
    roleUnknown.FailOn("SharingConnectionType Wi-Fi 9", comFailure ())

    Assert.Equal(
        Error "SharingConnectionType of 'Wi-Fi 9': COMException 0x800706BA: The RPC server is unavailable.",
        IcsOps.read names (roleUnknown.Listing())
    )

[<Fact>]
let ``a role that is neither public nor private fails the read: it is not taken for a private side`` () =
    let hnet = FakeHNet()
    hnet.Add usb
    hnet.Add(wifi, 2)
    hnet.Add(power, 1)

    Assert.Equal(
        Error "SharingConnectionType of 'Wi-Fi 9' is 2: neither public (0) nor private (1)",
        IcsOps.read names (hnet.Listing())
    )

    // Switching sharing off does not depend on the role, and still works.
    Assert.Equal(Ok [ wifi; power ], IcsOps.disable names (hnet.Listing()))
    Assert.Equal(Ok allListedOff, IcsOps.read names (hnet.Listing()))

[<Fact>]
let ``after a disable on an enumeration without the Wi-Fi, the read that verifies it still does not vouch for the Wi-Fi`` () =
    let hnet = FakeHNet()
    hnet.Add(usb, 0)
    hnet.Add(power, 1)
    Assert.Equal(Ok [ usb; power ], IcsOps.disable names (hnet.Listing 9))
    let state = readOk hnet 9
    Assert.False(IcsState.isOn state)
    Assert.Equal<string list>([ power; usb ], state.Listed)
    Assert.False(IcsState.provesNotPublic wifi state)

// ---- disable ---------------------------------------------------------------------------------

[<Fact>]
let ``disable does nothing and changes no name when nothing is shared`` () =
    let hnet = idle ()
    Assert.Equal(Ok [], IcsOps.disable names (hnet.Listing()))
    Assert.Empty hnet.Changes

[<Fact>]
let ``disable switches the public side off first, then the private side, and returns both names`` () =
    let hnet = sharing wifi
    Assert.Equal(Ok [ wifi; power ], IcsOps.disable names (hnet.Listing()))
    Assert.Equal<string list>([ "DisableSharing Wi-Fi 9"; "DisableSharing Ethernet_Private" ], hnet.Changes)
    Assert.Equal(Ok allListedOff, IcsOps.read names (hnet.Listing()))

[<Fact>]
let ``disable keeps that order whatever the order of the enumeration`` () =
    let hnet = FakeHNet()
    hnet.Add(power, 1)
    hnet.Add(wifi, 0)
    hnet.Add(usb, 0)
    Assert.Equal(Ok [ usb; wifi; power ], IcsOps.disable names (hnet.Listing()))

    Assert.Equal<string list>(
        [ "DisableSharing Ethernet_Uplink"
          "DisableSharing Wi-Fi 9"
          "DisableSharing Ethernet_Private" ],
        hnet.Changes
    )

[<Fact>]
let ``disable touches only the connections that share`` () =
    let hnet = FakeHNet()
    hnet.Add usb
    hnet.Add wifi
    hnet.Add(power, 1)
    Assert.Equal(Ok [ power ], IcsOps.disable names (hnet.Listing()))
    Assert.Equal<string list>([ "DisableSharing Ethernet_Private" ], hnet.Changes)

[<Fact>]
let ``disable never touches a connection outside the topology`` () =
    let hnet = sharing wifi
    hnet.Add("Ethernet 5", 0)
    Assert.Equal(Ok [ wifi; power ], IcsOps.disable names (hnet.Listing()))
    Assert.DoesNotContain("DisableSharing Ethernet 5", hnet.Changes)
    Assert.Contains(("Ethernet 5", Some 0), hnet.Roles)

[<Fact>]
let ``disable is an error and changes nothing when the private connection is not listed`` () =
    let hnet = FakeHNet()
    hnet.Add(wifi, 0)

    Assert.Equal(
        Error "HNetCfg does not list 'Ethernet_Private' (connections seen: 1): the ICS state is unknown",
        IcsOps.disable names (hnet.Listing())
    )

    Assert.Empty hnet.Changes

[<Fact>]
let ``disable returns the names in the configured spelling`` () =
    let hnet = FakeHNet()
    hnet.Add("WI-FI 9", 0)
    hnet.Add("ethernet_private", 1)
    Assert.Equal(Ok [ "Wi-Fi 9"; "Ethernet_Private" ], IcsOps.disable names (hnet.Listing()))

[<Fact>]
let ``a disable that fails half way says what it had already switched off`` () =
    let hnet = sharing wifi
    hnet.FailOn("DisableSharing Ethernet_Private", comFailure ())

    Assert.Equal(
        Error
            "DisableSharing on 'Ethernet_Private': COMException 0x800706BA: The RPC server is unavailable.; sharing was already switched off on [Wi-Fi 9]",
        IcsOps.disable names (hnet.Listing())
    )

    Assert.Equal<string list>([ "DisableSharing Wi-Fi 9" ], hnet.Changes)

[<Fact>]
let ``a disable that fails at its first change says nothing about progress`` () =
    let hnet = sharing wifi
    hnet.FailOn("DisableSharing Wi-Fi 9", comFailure ())

    Assert.Equal(
        Error "DisableSharing on 'Wi-Fi 9': COMException 0x800706BA: The RPC server is unavailable.",
        IcsOps.disable names (hnet.Listing())
    )

    Assert.Empty hnet.Changes

// ---- enable ----------------------------------------------------------------------------------

[<Fact>]
let ``enable makes the source public, then the private side private`` () =
    let hnet = idle ()
    Assert.Equal(Ok(), IcsOps.enable names usb power (hnet.Listing()))

    Assert.Equal<string list>(
        [ "EnableSharing(0) Ethernet_Uplink"; "EnableSharing(1) Ethernet_Private" ],
        hnet.Changes
    )

    match IcsOps.read names (hnet.Listing()) with
    | Ok state -> Assert.True(IcsState.isExactly usb power state)
    | Error message -> failwith message

[<Fact>]
let ``enable switches existing sharing off first: public side, private side, then the new roles`` () =
    // Moving ICS from the Wi-Fi to the cable. Windows allows a single public side.
    let hnet = sharing wifi
    Assert.Equal(Ok(), IcsOps.enable names usb power (hnet.Listing()))

    Assert.Equal<string list>(
        [ "DisableSharing Wi-Fi 9"
          "DisableSharing Ethernet_Private"
          "EnableSharing(0) Ethernet_Uplink"
          "EnableSharing(1) Ethernet_Private" ],
        hnet.Changes
    )

    Assert.Equal<(string * int option) list>([ usb, Some 0; wifi, None; power, Some 1 ], hnet.Roles)

[<Fact>]
let ``enable on roles that are already the wanted ones sets them again from scratch`` () =
    let hnet = sharing usb
    Assert.Equal(Ok(), IcsOps.enable names usb power (hnet.Listing()))

    Assert.Equal<string list>(
        [ "DisableSharing Ethernet_Uplink"
          "DisableSharing Ethernet_Private"
          "EnableSharing(0) Ethernet_Uplink"
          "EnableSharing(1) Ethernet_Private" ],
        hnet.Changes
    )

[<Fact>]
let ``enable is an error and changes nothing when the source is not listed`` () =
    let hnet = FakeHNet()
    hnet.Add(usb, 0)
    hnet.Add(power, 1)

    Assert.Equal(
        Error "HNetCfg does not list 'Wi-Fi 9' (connections seen: 2)",
        IcsOps.enable names wifi power (hnet.Listing())
    )

    Assert.Empty hnet.Changes

[<Fact>]
let ``enable is an error and changes nothing when the private connection is not listed`` () =
    let hnet = FakeHNet()
    hnet.Add usb
    hnet.Add wifi

    Assert.Equal(
        Error "HNetCfg does not list 'Ethernet_Private' (connections seen: 2): the ICS state is unknown",
        IcsOps.enable names usb power (hnet.Listing())
    )

    Assert.Empty hnet.Changes

[<Fact>]
let ``enable is an error and changes nothing when a connection is listed twice`` () =
    let hnet = idle ()
    hnet.Add usb

    Assert.Equal(
        Error "HNetCfg lists 2 connections named 'Ethernet_Uplink'",
        IcsOps.enable names usb power (hnet.Listing())
    )

    Assert.Empty hnet.Changes

[<Theory>]
[<InlineData("Ethernet 5", "Ethernet_Private", "'Ethernet 5' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)")>]
[<InlineData("Ethernet_Private", "Ethernet_Private", "'Ethernet_Private' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)")>]
[<InlineData("", "Ethernet_Private", "'' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)")>]
[<InlineData(null, "Ethernet_Private", "'' is not a connection this service shares (Ethernet_Uplink, Wi-Fi 9)")>]
[<InlineData("Wi-Fi 9", "Ethernet 5", "'Ethernet 5' is not the private connection of this service ('Ethernet_Private')")>]
[<InlineData("Wi-Fi 9", "Ethernet_Uplink", "'Ethernet_Uplink' is not the private connection of this service ('Ethernet_Private')")>]
[<InlineData("Ethernet_Uplink", "", "'' is not the private connection of this service ('Ethernet_Private')")>]
[<InlineData("Ethernet_Uplink", null, "'' is not the private connection of this service ('Ethernet_Private')")>]
let ``enable refuses a pair that is not a public candidate towards the private side, and changes nothing`` (publicName: string, privateName: string, expected: string) =
    let hnet = idle ()
    hnet.Add "Ethernet 5"
    Assert.Equal(Error expected, IcsOps.validate names publicName privateName)
    Assert.Equal(Error expected, IcsOps.enable names publicName privateName (hnet.Listing()))
    Assert.Empty hnet.Changes
    Assert.Empty hnet.Reads

[<Fact>]
let ``enable refuses one connection as both sides`` () =
    let odd =
        { PublicCandidates = [ "A"; "b" ]
          PrivateSide = "B" }

    Assert.Equal(Error "'b' cannot be both the public and the private connection", IcsOps.validate odd "b" "B")
    Assert.Equal(Ok(), IcsOps.validate odd "A" "B")

[<Fact>]
let ``enable accepts the names whatever their case and works in the configured spelling`` () =
    let hnet = idle ()
    Assert.Equal(Ok(), IcsOps.validate names "wi-fi 9" "ETHERNET_PRIVATE")
    Assert.Equal(Ok(), IcsOps.enable names "wi-fi 9" "ETHERNET_PRIVATE" (hnet.Listing()))
    Assert.Equal<string list>([ "EnableSharing(0) Wi-Fi 9"; "EnableSharing(1) Ethernet_Private" ], hnet.Changes)

[<Fact>]
let ``an enable that fails while switching the old sharing off says what it had done`` () =
    let hnet = sharing wifi
    hnet.FailOn("DisableSharing Ethernet_Private", comFailure ())

    Assert.Equal(
        Error
            "DisableSharing on 'Ethernet_Private': COMException 0x800706BA: The RPC server is unavailable.; sharing was already switched off on [Wi-Fi 9]",
        IcsOps.enable names usb power (hnet.Listing())
    )

    Assert.Equal<string list>([ "DisableSharing Wi-Fi 9" ], hnet.Changes)

[<Fact>]
let ``an enable that fails on the private side says that the source is already public`` () =
    let hnet = sharing wifi
    hnet.FailOn("EnableSharing(1) Ethernet_Private", comFailure ())

    Assert.Equal(
        Error
            "EnableSharing(private) on 'Ethernet_Private': COMException 0x800706BA: The RPC server is unavailable.; sharing was already switched off on [Wi-Fi 9, Ethernet_Private]; 'Ethernet_Uplink' was already made public",
        IcsOps.enable names usb power (hnet.Listing())
    )

    // The state it leaves is not "off": the read that follows in the engine sees it.
    Assert.Equal(Ok(allListed [ usb ] []), IcsOps.read names (hnet.Listing()))

[<Fact>]
let ``an enable that fails on the source leaves sharing off`` () =
    let hnet = sharing wifi
    hnet.FailOn("EnableSharing(0) Ethernet_Uplink", comFailure ())

    Assert.Equal(
        Error
            "EnableSharing(public) on 'Ethernet_Uplink': COMException 0x800706BA: The RPC server is unavailable.; sharing was already switched off on [Wi-Fi 9, Ethernet_Private]",
        IcsOps.enable names usb power (hnet.Listing())
    )

    Assert.Equal(Ok allListedOff, IcsOps.read names (hnet.Listing()))

[<Fact>]
let ``enable never touches a connection outside the topology`` () =
    let hnet = sharing wifi
    hnet.Add("Ethernet 5", 0)
    Assert.Equal(Ok(), IcsOps.enable names usb power (hnet.Listing()))
    Assert.Contains(("Ethernet 5", Some 0), hnet.Roles)
    Assert.All(hnet.Changes, (fun change -> Assert.DoesNotContain("Ethernet 5", change)))

// ---- names -----------------------------------------------------------------------------------

[<Fact>]
let ``the names of the topology come from the settings`` () =
    let fromSettings = IcsNames.ofSettings TestSettings.settings
    Assert.Equal<string list>([ "Ethernet_Uplink"; "Wi-Fi 9" ], fromSettings.PublicCandidates)
    Assert.Equal("Ethernet_Private", fromSettings.PrivateSide)
    Assert.Equal<string list>([ "Ethernet_Uplink"; "Wi-Fi 9"; "Ethernet_Private" ], IcsNames.all fromSettings)

[<Theory>]
[<InlineData("Wi-Fi 9", "Wi-Fi 9")>]
[<InlineData("wi-fi 9", "Wi-Fi 9")>]
[<InlineData("ETHERNET_PRIVATE", "Ethernet_Private")>]
[<InlineData("Ethernet_Uplink", "Ethernet_Uplink")>]
let ``a name Windows reports is mapped to its configured spelling`` (reported: string, expected: string) =
    Assert.Equal(Some expected, IcsNames.configured names reported)

[<Theory>]
[<InlineData("Wi-Fi")>]
[<InlineData("Wi-Fi 90")>]
[<InlineData("Wi-Fi 9 ")>]
[<InlineData("Ethernet 5")>]
[<InlineData("")>]
[<InlineData(null)>]
let ``a name outside the topology is mapped to nothing`` (reported: string) =
    Assert.Equal(None, IcsNames.configured names reported)

[<Fact>]
let ``the sharing types are those of HNetCfg`` () =
    Assert.Equal(0, IcsOps.SharingPublic)
    Assert.Equal(1, IcsOps.SharingPrivate)
