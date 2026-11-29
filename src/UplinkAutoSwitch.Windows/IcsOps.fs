namespace UplinkAutoSwitch.Windows

open System
open UplinkAutoSwitch

/// The connections ICS is ever read or changed on: the three of the topology, nothing else.
type IcsNames =
    { /// Connections that may be the public side, in the order sharing is switched off.
      PublicCandidates: string list
      /// The private side, towards the WAN port of the second router. Windows always lists it.
      PrivateSide: string }

module IcsNames =
    let ofSettings (settings: Settings) : IcsNames =
        { PublicCandidates = [ settings.UsbAdapter; settings.WifiAdapter ]
          PrivateSide = settings.PrivateAdapter }

    /// Windows compares connection names ignoring case.
    let same (left: string) (right: string) : bool =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    /// The three names: the public candidates first, the private side last. Sharing is switched
    /// off in this order, as the Network Connections folder does.
    let all (names: IcsNames) : string list =
        names.PublicCandidates @ [ names.PrivateSide ]

    /// The configured spelling of a connection name Windows reports; None for a connection that
    /// is not part of the topology. The engine compares names exactly, so every name that leaves
    /// this library is in the configured spelling.
    let configured (names: IcsNames) (reported: string) : string option =
        all names |> List.tryFind (same reported)

/// The sharing configuration of one connection (INetSharingConfiguration), as functions.
/// Each function is one COM call and may throw.
type IcsConnection =
    { /// The name Windows reports for the connection.
      Name: string
      SharingEnabled: unit -> bool
      /// SharingConnectionType: 0 public, 1 private. Meaningful only while sharing is enabled.
      ConnectionType: unit -> int
      DisableSharing: unit -> unit
      /// EnableSharing(type): 0 public, 1 private.
      EnableSharing: int -> unit }

/// What one enumeration of HNetCfg produced.
type IcsListing =
    { /// Number of connections the enumeration returned, whatever their names.
      Seen: int
      /// The connections of the topology among them.
      Connections: IcsConnection list }

/// The three ICS operations over an enumeration. No COM here: IcsCom supplies the enumeration of
/// the real connections, tests supply their own.
module IcsOps =
    /// ICSSHARINGTYPE_PUBLIC
    [<Literal>]
    let SharingPublic = 0

    /// ICSSHARINGTYPE_PRIVATE
    [<Literal>]
    let SharingPrivate = 1

    /// The connections of the listing that go by this configured name.
    let private named (listing: IcsListing) (name: string) : IcsConnection list =
        listing.Connections |> List.filter (fun connection -> IcsNames.same connection.Name name)

    /// An enumeration without the private side says nothing about ICS: it must never read as
    /// "nothing is shared". The public candidates may be missing; the private side may not.
    let private requirePrivateSide (names: IcsNames) (listing: IcsListing) : unit =
        if List.isEmpty (named listing names.PrivateSide) then
            Steps.fail (
                sprintf
                    "HNetCfg does not list '%s' (connections seen: %d): the ICS state is unknown"
                    names.PrivateSide
                    listing.Seen
            )

    let private sharingEnabled (name: string) (connection: IcsConnection) : bool =
        Steps.step (sprintf "SharingEnabled of '%s'" name) connection.SharingEnabled

    /// The role of a connection that shares. HNetCfg defines two: any other value fails the
    /// operation, because a role that is not understood must not be read as "not public".
    let private isPublic (name: string) (connection: IcsConnection) : bool =
        match Steps.step (sprintf "SharingConnectionType of '%s'" name) connection.ConnectionType with
        | SharingPublic -> true
        | SharingPrivate -> false
        | other ->
            Steps.fail (
                sprintf "SharingConnectionType of '%s' is %d: neither public (0) nor private (1)" name other
            )

    /// DisableSharing on every connection of the topology that shares: the public candidates
    /// first, then the private side. Notes each name in changed as it goes.
    let private switchOff (names: IcsNames) (listing: IcsListing) (changed: ResizeArray<string>) : unit =
        for name in IcsNames.all names do
            for connection in named listing name do
                if sharingEnabled name connection then
                    Steps.step (sprintf "DisableSharing on '%s'" name) connection.DisableSharing

                    if not (changed.Contains name) then
                        changed.Add name

    /// What an operation had already done when it failed: the state is no longer the one it found.
    let private withProgress (changed: ResizeArray<string>) (madePublic: string option ref) (message: string) : string =
        let switchedOff =
            if changed.Count = 0 then
                ""
            else
                sprintf "; sharing was already switched off on [%s]" (String.Join(", ", changed))

        let enabled =
            match madePublic.Value with
            | Some name -> sprintf "; '%s' was already made public" name
            | None -> ""

        message + switchedOff + enabled

    /// Roles of the connections of the topology, in the configured spelling, and which of them
    /// this read examined (IcsState.Listed): a connection is listed when the enumeration contains
    /// it and its sharing properties were read. A public candidate that the enumeration does not
    /// contain is not listed: the read still succeeds, and says nothing about that connection.
    /// The private side is listed whenever the read succeeds.
    /// Error when the private side is not listed, and when a COM call fails: no state is ever
    /// built from an enumeration that was examined only in part. Changes nothing.
    let read (names: IcsNames) (listing: IcsListing) : Result<IcsState, string> =
        Steps.run (fun () ->
            requirePrivateSide names listing
            let publicSide = ResizeArray<string>()
            let privateSide = ResizeArray<string>()
            let examined = ResizeArray<string>()

            for name in IcsNames.all names do
                for connection in named listing name do
                    if sharingEnabled name connection then
                        if isPublic name connection then
                            publicSide.Add name
                        else
                            privateSide.Add name

                    // Reached only once the sharing properties of this connection were read:
                    // a read that fails leaves the whole operation through Steps.step.
                    examined.Add name

            IcsState.createListed publicSide privateSide examined)

    /// Switches sharing off wherever it is on among the connections of the topology and returns
    /// the names it changed, in the configured spelling. Error when the private side is not
    /// listed (nothing is changed then), and when a COM call fails.
    let disable (names: IcsNames) (listing: IcsListing) : Result<string list, string> =
        let changed = ResizeArray<string>()

        Steps.run (fun () ->
            requirePrivateSide names listing
            switchOff names listing changed
            List.ofSeq changed)
        |> Result.mapError (withProgress changed (ref None))

    /// The only pairs enable accepts: a public candidate towards the private side.
    let validate (names: IcsNames) (publicName: string) (privateName: string) : Result<unit, string> =
        if not (IcsNames.same privateName names.PrivateSide) then
            Error(sprintf "'%s' is not the private connection of this service ('%s')" privateName names.PrivateSide)
        elif not (names.PublicCandidates |> List.exists (IcsNames.same publicName)) then
            Error(
                sprintf
                    "'%s' is not a connection this service shares (%s)"
                    publicName
                    (String.Join(", ", names.PublicCandidates))
            )
        elif IcsNames.same publicName privateName then
            Error(sprintf "'%s' cannot be both the public and the private connection" publicName)
        else
            Ok()

    /// Switches sharing off wherever it is on among the connections of the topology, then makes
    /// publicName the public side and privateName the private side. Both must be listed, once
    /// each, before anything is changed.
    let enable
        (names: IcsNames)
        (publicName: string)
        (privateName: string)
        (listing: IcsListing)
        : Result<unit, string> =
        match validate names publicName privateName with
        | Error message -> Error message
        | Ok() ->
            // From here on the names are in the configured spelling.
            let publicName = IcsNames.configured names publicName |> Option.defaultValue publicName
            let privateName = names.PrivateSide
            let changed = ResizeArray<string>()
            let madePublic: string option ref = ref None

            Steps.run (fun () ->
                requirePrivateSide names listing

                let only (name: string) : IcsConnection =
                    match named listing name with
                    | [ one ] -> one
                    | [] -> Steps.fail (sprintf "HNetCfg does not list '%s' (connections seen: %d)" name listing.Seen)
                    | several -> Steps.fail (sprintf "HNetCfg lists %d connections named '%s'" several.Length name)

                let source = only publicName
                let target = only privateName
                switchOff names listing changed

                Steps.step (sprintf "EnableSharing(public) on '%s'" publicName) (fun () ->
                    source.EnableSharing SharingPublic)

                madePublic.Value <- Some publicName

                Steps.step (sprintf "EnableSharing(private) on '%s'" privateName) (fun () ->
                    target.EnableSharing SharingPrivate))
            |> Result.mapError (withProgress changed madePublic)
