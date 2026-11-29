namespace UplinkAutoSwitch.Ipc

open System
open System.ComponentModel
open System.IO.Pipes
open System.Security
open System.Security.AccessControl
open System.Security.Principal
open UplinkAutoSwitch

/// How the pipe server is set up. DESIGN.md, section 7.
type PipeServerOptions =
    { /// Name of the pipe, without the \\.\pipe\ prefix.
      PipeName: string
      /// Users admitted without elevation, as SID strings (S-1-...). LocalSystem and the
      /// Administrators group are always admitted.
      AllowedUserSids: string list
      /// Tests only; None in production. This SID additionally gets the right to create instances
      /// of the pipe, which a server that is not LocalSystem needs to accept a second connection.
      ServerSidForTests: string option
      /// Connections served at the same time; further ones are told so and closed.
      MaxConnections: int
      /// Longest request line accepted, in characters, line end excluded.
      MaxLineChars: int
      /// A connection that has not sent a complete request line after this long is closed.
      FirstRequestTimeoutSeconds: float }

module PipeServerOptions =
    let defaults: PipeServerOptions =
        { PipeName = "UplinkAutoSwitch"
          AllowedUserSids = []
          ServerSidForTests = None
          MaxConnections = 16
          MaxLineChars = 65536
          FirstRequestTimeoutSeconds = 30.0 }

    /// The defaults with the pipe name and the allowed users of the service settings.
    let ofSettings (settings: Settings) : PipeServerOptions =
        { defaults with
            PipeName = settings.PipeName
            AllowedUserSids = settings.AllowedUserSids }

    /// Problems that make the options unusable; empty when they are fine. SIDs are checked when
    /// the access control list is built.
    let validate (options: PipeServerOptions) : string list =
        [ if String.IsNullOrWhiteSpace options.PipeName then
              yield "PipeName is empty"
          elif options.PipeName.IndexOfAny [| '\\'; '/' |] >= 0 then
              yield "PipeName must be a plain name, without a path"

          if options.MaxConnections < 1 || options.MaxConnections > 1024 then
              yield "MaxConnections must be between 1 and 1024"

          if options.MaxLineChars < 128 || options.MaxLineChars > 16777216 then
              yield "MaxLineChars must be between 128 and 16777216"

          if
              Double.IsNaN options.FirstRequestTimeoutSeconds
              || options.FirstRequestTimeoutSeconds <= 0.0
              || options.FirstRequestTimeoutSeconds > 86400.0
          then
              yield "FirstRequestTimeoutSeconds must be greater than zero and at most 86400" ]

/// Who may open the pipe.
module internal PipeAcl =
    let private parseSid (label: string) (text: string) : Result<SecurityIdentifier, string> =
        let trimmed = if isNull text then "" else text.Trim()

        // Only the numeric form: SDDL aliases such as "WD" (Everyone) must not slip in by accident.
        if not (trimmed.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) then
            Error(sprintf "%s: '%s' is not a SID (S-1-...)" label trimmed)
        else
            try
                Ok(SecurityIdentifier trimmed)
            with ex ->
                Error(sprintf "%s: '%s' is not a valid SID: %s" label trimmed ex.Message)

    let private parseAll (label: string) (texts: string list) : Result<SecurityIdentifier list, string> =
        (Ok [], texts)
        ||> List.fold (fun state text ->
            match state with
            | Error _ -> state
            | Ok sids -> parseSid label text |> Result.map (fun sid -> sids @ [ sid ]))

    /// LocalSystem: full control. Administrators and every allowed user: read and write.
    /// Nobody else. Reading and writing does not include creating instances of the pipe, so an
    /// allowed user cannot pose as the server on the service's own pipe name.
    let build (options: PipeServerOptions) : Result<PipeSecurity, string> =
        match parseAll "AllowedUserSids" options.AllowedUserSids with
        | Error message -> Error message
        | Ok users ->
            match parseAll "ServerSidForTests" (Option.toList options.ServerSidForTests) with
            | Error message -> Error message
            | Ok testSids ->
                try
                    let security = PipeSecurity()
                    // No inherited entries: only what is listed here.
                    security.SetAccessRuleProtection(true, false)

                    let allow (sid: SecurityIdentifier) (rights: PipeAccessRights) =
                        security.AddAccessRule(PipeAccessRule(sid, rights, AccessControlType.Allow))

                    allow (SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)) PipeAccessRights.FullControl
                    allow (SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)) PipeAccessRights.ReadWrite

                    for user in users do
                        allow user PipeAccessRights.ReadWrite

                    for sid in testSids do
                        allow sid PipeAccessRights.CreateNewInstance

                    Ok security
                with ex ->
                    Error(sprintf "the access control list cannot be built: %s" ex.Message)

    /// The discretionary access control list, in SDDL.
    let sddl (security: PipeSecurity) : string =
        security.GetSecurityDescriptorSddlForm AccessControlSections.Access

/// Who is at the other end of a connection.
module internal ClientIdentification =
    /// Takes a copy of the token the calling thread runs under: the client's, while the thread
    /// impersonates it. The only thing that ever runs as a client.
    let private capture (target: WindowsIdentity ref) : unit =
        target.Value <- WindowsIdentity.GetCurrent()

    /// What a token says about its owner.
    let private describe (identity: WindowsIdentity) : Result<ClientIdentity, string> =
        if isNull identity then
            Error "the client presented no token"
        elif identity.IsAnonymous || isNull identity.User then
            Error "the client is anonymous"
        else
            let sid = identity.User.Value

            let name =
                try
                    let found = identity.Name
                    if String.IsNullOrEmpty found then sid else found
                with _ ->
                    sid

            // Administrators present and enabled in the token: an elevated administrator, or
            // LocalSystem. A filtered token carries the group for deny only and gives false.
            let elevated =
                try
                    WindowsPrincipal(identity).IsInRole WindowsBuiltInRole.Administrator
                with _ ->
                    false

            Ok
                { Sid = sid
                  Name = name
                  IsElevatedAdmin = elevated
                  IsSystem = identity.IsSystem }

    /// Runs once, as the process itself, what identify later runs while a thread impersonates a
    /// client. A thread that impersonates a client who only lets itself be identified cannot open
    /// files: code that ran there for the first time and needed an assembly not yet loaded would
    /// fail, and .NET remembers a failed load for as long as the process lives. After this,
    /// nothing is left to be loaded there. To be called before the first client can connect.
    let prepare () : Result<unit, string> =
        try
            let captured: WindowsIdentity ref = ref null
            capture captured
            use identity = captured.Value
            describe identity |> ignore
            // What Windows says to a server whose client hides behind an anonymous token (error
            // 1347) reaches identify as these two.
            Win32Exception(1347).Message |> ignore
            SecurityException("prepared").Message |> ignore
            Ok()
        with ex ->
            Error(sprintf "%s: %s" (ex.GetType().Name) ex.Message)

    /// Identity of the client of a connected pipe, from the token it presented when it opened the
    /// pipe. Works only after something has been read from the pipe, and it can fail: the client
    /// may be gone, or it may have connected anonymously. A client that cannot be identified must
    /// not be served.
    let identify (pipe: NamedPipeServerStream) : Result<ClientIdentity, string> =
        try
            let captured: WindowsIdentity ref = ref null
            // Nothing else runs as the client: the callback only takes a copy of its token.
            pipe.RunAsClient(PipeStreamImpersonationWorker(fun () -> capture captured))
            use identity = captured.Value
            describe identity
        with ex ->
            Error(sprintf "%s: %s" (ex.GetType().Name) ex.Message)
