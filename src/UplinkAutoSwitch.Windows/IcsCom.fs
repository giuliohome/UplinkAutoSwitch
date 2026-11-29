namespace UplinkAutoSwitch.Windows

open System
open UplinkAutoSwitch

/// The three ICS operations, each one complete session on the calling thread.
/// IcsCom.sessions gives the real ones; tests give their own.
type IcsSessions =
    { /// The state must say which connections it examined (IcsState.createListed), the private
      /// side always among them.
      Read: unit -> Result<IcsState, string>
      /// publicName, privateName
      Enable: string * string -> Result<unit, string>
      /// Returns the names it changed.
      Disable: unit -> Result<string list, string> }

/// Internet Connection Sharing through the COM class HNetCfg.HNetShare (the API behind
/// ncpa.cpl), late bound, as the PowerShell scripts did. The caller must be SYSTEM or an elevated
/// administrator: for anyone else EnumEveryConnection fails with E_ACCESSDENIED.
///
/// Every function here is one session: it creates a new HNetShare, works on the calling thread
/// and releases every COM object before it returns. No COM object ever leaves a session.
/// What a session does with the connections is in IcsOps.
module IcsCom =
    [<Literal>]
    let ProgId = "HNetCfg.HNetShare"

    /// New-Object -ComObject HNetCfg.HNetShare
    let private createShare () : obj = ComLate.create ProgId

    /// The value of a property of a sharing configuration. A property that answers without a value
    /// fails the operation: "no value" must never read as "does not share" or as a role.
    let private valueOf (configuration: obj) (property: string) : obj =
        match ComLate.get configuration property with
        | null -> failwith "the property has no value"
        | :? DBNull -> failwith "the property has no value"
        | value -> value

    /// INetSharingConfiguration of a connection, as the functions IcsOps works with.
    let private connectionOf (name: string) (configuration: obj) : IcsConnection =
        { Name = name
          SharingEnabled = (fun () -> Convert.ToBoolean(valueOf configuration "SharingEnabled"))
          ConnectionType = (fun () -> Convert.ToInt32(valueOf configuration "SharingConnectionType"))
          DisableSharing = (fun () -> ComLate.call configuration "DisableSharing" [] |> ignore)
          EnableSharing = (fun kind -> ComLate.call configuration "EnableSharing" [ box kind ] |> ignore) }

    /// Opens HNetCfg (the object create gives), enumerates every connection and hands work the
    /// sharing configuration of the connections of the topology. Every COM object is released
    /// before returning, whatever happens; the listing must not be used afterwards.
    let private session
        (create: unit -> obj)
        (names: IcsNames)
        (work: IcsListing -> Result<'T, string>)
        : Result<'T, string> =
        let owned = ResizeArray<obj>()

        let own (item: obj) : obj =
            if not (isNull item) then
                owned.Add item

            item

        try
            Steps.run (fun () ->
                let share = own (Steps.step "creating HNetCfg.HNetShare" create)

                if isNull share then
                    Steps.fail "creating HNetCfg.HNetShare gave no object"

                // Without privileges E_ACCESSDENIED arrives here. PowerShell hides it and shows $null.
                let collection =
                    own (Steps.step "HNetShare.EnumEveryConnection" (fun () -> ComLate.get share "EnumEveryConnection"))

                if isNull collection then
                    Steps.fail "HNetShare.EnumEveryConnection returned nothing"

                let found = ResizeArray<IcsConnection>()
                let seen = ref 0

                Steps.step "enumerating the connections of HNetShare" (fun () ->
                    ComLate.iterate collection (fun connection ->
                        own connection |> ignore
                        seen.Value <- seen.Value + 1

                        // INetConnection has no IDispatch: its name comes from NetConnectionProps.
                        let properties =
                            own (
                                Steps.step "HNetShare.NetConnectionProps" (fun () ->
                                    ComLate.getWith share "NetConnectionProps" [ connection ])
                            )

                        let name =
                            Steps.step "INetConnectionProps.Name" (fun () -> string (ComLate.get properties "Name"))

                        // The sharing configuration is asked only for the connections of the topology.
                        if (IcsNames.configured names name).IsSome then
                            let configuration =
                                own (
                                    Steps.step
                                        (sprintf "HNetShare.INetSharingConfigurationForINetConnection of '%s'" name)
                                        (fun () ->
                                            ComLate.getWith share "INetSharingConfigurationForINetConnection" [ connection ])
                                )

                            if isNull configuration then
                                Steps.fail (sprintf "HNetShare gave no sharing configuration for '%s'" name)

                            found.Add(connectionOf name configuration)))

                { Seen = seen.Value
                  Connections = List.ofSeq found })
            |> Result.bind (fun listing ->
                // IcsOps reports its own failures; this only keeps a session from ever throwing.
                try
                    work listing
                with error ->
                    Error(Errors.describe error))
        finally
            for index in owned.Count - 1 .. -1 .. 0 do
                ComLate.release owned.[index]

    /// The three sessions on the object that create gives, anew, to each of them. The service uses
    /// sessions, where that object is HNetCfg.HNetShare; tests give an object with the same members.
    /// Enable accepts only the connections of the topology: any other pair is refused before an
    /// object is created.
    let sessionsOn (create: unit -> obj) (names: IcsNames) : IcsSessions =
        { Read = (fun () -> session create names (IcsOps.read names))
          Enable =
            (fun (publicName, privateName) ->
                match IcsOps.validate names publicName privateName with
                | Error message -> Error message
                | Ok() -> session create names (IcsOps.enable names publicName privateName))
          Disable = (fun () -> session create names (IcsOps.disable names)) }

    /// The real sessions for these connections.
    let sessions (names: IcsNames) : IcsSessions = sessionsOn createShare names

    /// Roles of the connections of the topology. The public candidates may be missing from the
    /// enumeration; the private side may not. IcsState.Listed names the connections that the
    /// enumeration contained and whose sharing configuration was read: a public candidate that
    /// is missing from it was not examined. Changes nothing.
    let read (names: IcsNames) : Result<IcsState, string> = (sessions names).Read()

    /// Switches sharing off wherever it is on among the connections of the topology and returns
    /// the names it changed. No verification, no restart of the adapter. CHANGES THE SYSTEM.
    let disable (names: IcsNames) : Result<string list, string> = (sessions names).Disable()

    /// Switches sharing off wherever it is on among the connections of the topology, then makes
    /// publicName the public side and privateName the private side. Only the connections of the
    /// topology are accepted: any other pair is refused before a COM object is created.
    /// No verification, no restart of the adapter. CHANGES THE SYSTEM.
    let enable (names: IcsNames) (publicName: string) (privateName: string) : Result<unit, string> =
        (sessions names).Enable(publicName, privateName)
