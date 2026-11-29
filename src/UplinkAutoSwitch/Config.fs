namespace UplinkAutoSwitch.App

open System
open System.Collections.Generic
open System.IO
open System.Security.Principal
open System.Text.Json
open System.Text.RegularExpressions
open UplinkAutoSwitch

/// Security identifiers as text, in the numeric form only (S-1-...).
module Sid =
    /// The SID in its canonical spelling, or why the text is not one. SDDL aliases such as "WD"
    /// (Everyone) are refused: an alias must not slip in by accident.
    let normalise (text: string) : Result<string, string> =
        let trimmed = if isNull text then "" else text.Trim()

        if not (trimmed.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) then
            Error(sprintf "'%s' is not a SID (S-1-...)" trimmed)
        else
            try
                Ok((SecurityIdentifier trimmed).Value)
            with ex ->
                Error(sprintf "'%s' is not a valid SID: %s" trimmed ex.Message)

/// What the executable reads from appsettings.json: the settings of the engine, and where the
/// log goes. DESIGN.md, sections 4 and 12.
type AppConfig =
    { Settings: Settings
      /// Folder of the log file, as a full path.
      LogDirectory: string
      /// True when the file names another folder than the default one, which install creates.
      LogDirectoryConfigured: bool
      /// The file the configuration was read from; None when there is none (built-in values).
      File: string option }

module AppConfig =
    [<Literal>]
    let FileName = "appsettings.json"

    /// The section whose keys are the fields of UplinkAutoSwitch.Settings.
    [<Literal>]
    let Section = "UplinkAutoSwitch"

    /// A key next to the section: the folder of the log file.
    [<Literal>]
    let LogDirectoryKey = "LogDirectory"

    [<Literal>]
    let LogFileName = "UplinkAutoSwitch.log"

    /// %ProgramData%\UplinkAutoSwitch: created by install, writable by SYSTEM and administrators.
    let stateDirectory () : string =
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.CommonApplicationData, ServiceIdentity.Name)

    /// %ProgramData%\UplinkAutoSwitch\logs
    let defaultLogDirectory () : string = Path.Combine(stateDirectory (), "logs")

    let logFile (config: AppConfig) : string =
        Path.Combine(config.LogDirectory, LogFileName)

    /// The file of the sample configuration, shipped next to the executable.
    [<Literal>]
    let SampleFileName = "appsettings.sample.json"

    /// The built-in values: what there is without a configuration file. The keys that describe
    /// one PC are empty in them (Settings.machineKeys), so the service cannot run on these alone.
    let defaults () : AppConfig =
        { Settings = Settings.defaults
          LogDirectory = defaultLogDirectory ()
          LogDirectoryConfigured = false
          File = None }

    /// "A", "A and B", "A, B and C".
    let private listed (names: string list) : string =
        match List.rev names with
        | [] -> ""
        | [ only ] -> only
        | last :: before -> sprintf "%s and %s" (String.Join(", ", List.rev before)) last

    /// Why the service cannot work with this configuration: the keys that describe this PC and
    /// have no value (Settings.unset). None when every one is set. baseDirectory is the folder
    /// of the executable, where appsettings.json belongs. The service does not start, install
    /// refuses and check reports an error; the commands that talk to a running service go on.
    let incomplete (baseDirectory: string) (config: AppConfig) : string option =
        match Settings.unset config.Settings with
        | [] -> None
        | missing ->
            match config.File with
            | None ->
                Some(
                    sprintf
                        "The configuration %s is not there, and %s %s no built-in value: copy %s to %s and set %s."
                        (Path.Combine(baseDirectory, FileName))
                        (listed missing)
                        (if missing.Length = 1 then "has" else "have")
                        SampleFileName
                        FileName
                        (if missing.Length = 1 then "it" else "them")
                )
            | Some path ->
                Some(
                    sprintf
                        "The configuration %s does not set %s, which %s no built-in value (%s shows every key)."
                        path
                        (listed missing)
                        (if missing.Length = 1 then "has" else "have")
                        SampleFileName
                )

/// Reads appsettings.json. Strict on purpose: the service must not start with a configuration
/// it does not understand, so an unknown key, a value of the wrong type and a value that
/// Settings.validate rejects are all errors. A key that is absent keeps its built-in value;
/// the keys that describe one PC have none, and the service does not start without them
/// (AppConfig.incomplete).
module Config =
    type private Field =
        | Text of (Settings -> string -> Settings)
        | Seconds of (Settings -> float -> Settings)
        | Whole of (Settings -> int -> Settings)
        | Flag of (Settings -> bool -> Settings)
        | Texts of (Settings -> string list -> Settings)

    /// Every key of the section, in the order of DESIGN.md, section 4.
    let private fields: (string * Field) list =
        [ "UsbAdapter", Text(fun (s: Settings) v -> { s with UsbAdapter = v })
          "WifiAdapter", Text(fun (s: Settings) v -> { s with WifiAdapter = v })
          "PrivateAdapter", Text(fun (s: Settings) v -> { s with PrivateAdapter = v })
          "HomeSsid", Text(fun (s: Settings) v -> { s with HomeSsid = v })
          "WifiDeviceInstanceId", Text(fun (s: Settings) v -> { s with WifiDeviceInstanceId = v })
          "TickSeconds", Seconds(fun (s: Settings) v -> { s with TickSeconds = v })
          "ConnectIntervalSeconds", Seconds(fun (s: Settings) v -> { s with ConnectIntervalSeconds = v })
          "EnableDelaySeconds", Seconds(fun (s: Settings) v -> { s with EnableDelaySeconds = v })
          "UplinkSwitchDelaySeconds", Seconds(fun (s: Settings) v -> { s with UplinkSwitchDelaySeconds = v })
          "WifiOffDelaySeconds", Seconds(fun (s: Settings) v -> { s with WifiOffDelaySeconds = v })
          "DisableDelaySeconds", Seconds(fun (s: Settings) v -> { s with DisableDelaySeconds = v })
          "DisableUplinkDelaySeconds", Seconds(fun (s: Settings) v -> { s with DisableUplinkDelaySeconds = v })
          "IcsReadIntervalSeconds", Seconds(fun (s: Settings) v -> { s with IcsReadIntervalSeconds = v })
          "ActionSpacingSeconds", Seconds(fun (s: Settings) v -> { s with ActionSpacingSeconds = v })
          "FailureSpacingSeconds", Seconds(fun (s: Settings) v -> { s with FailureSpacingSeconds = v })
          "MaxAttempts", Whole(fun (s: Settings) v -> { s with MaxAttempts = v })
          "AttemptWindowSeconds", Seconds(fun (s: Settings) v -> { s with AttemptWindowSeconds = v })
          "SettleClearSeconds", Seconds(fun (s: Settings) v -> { s with SettleClearSeconds = v })
          "BootRepairUptimeSeconds", Seconds(fun (s: Settings) v -> { s with BootRepairUptimeSeconds = v })
          "BootRepairDelaySeconds", Seconds(fun (s: Settings) v -> { s with BootRepairDelaySeconds = v })
          "ConfirmedHoldSeconds", Seconds(fun (s: Settings) v -> { s with ConfirmedHoldSeconds = v })
          "MarkerRetrySeconds", Seconds(fun (s: Settings) v -> { s with MarkerRetrySeconds = v })
          "OperationTimeoutSeconds", Seconds(fun (s: Settings) v -> { s with OperationTimeoutSeconds = v })
          "DisableIcsOnSystemShutdown", Flag(fun (s: Settings) v -> { s with DisableIcsOnSystemShutdown = v })
          "LegacyLogPath", Text(fun (s: Settings) v -> { s with LegacyLogPath = v })
          "LegacyHeartbeatSeconds", Seconds(fun (s: Settings) v -> { s with LegacyHeartbeatSeconds = v })
          "LegacyCheckIntervalSeconds", Seconds(fun (s: Settings) v -> { s with LegacyCheckIntervalSeconds = v })
          "StateLogIntervalSeconds", Seconds(fun (s: Settings) v -> { s with StateLogIntervalSeconds = v })
          "IcsStateLogIntervalSeconds", Seconds(fun (s: Settings) v -> { s with IcsStateLogIntervalSeconds = v })
          "PipeName", Text(fun (s: Settings) v -> { s with PipeName = v })
          "AllowedUserSids", Texts(fun (s: Settings) v -> { s with AllowedUserSids = v })
          "ProbeEnabled", Flag(fun (s: Settings) v -> { s with ProbeEnabled = v })
          "ProbeTargets", Texts(fun (s: Settings) v -> { s with ProbeTargets = v })
          "ProbeIntervalSeconds", Seconds(fun (s: Settings) v -> { s with ProbeIntervalSeconds = v })
          "ProbeTimeoutSeconds", Seconds(fun (s: Settings) v -> { s with ProbeTimeoutSeconds = v })
          "ProbeFailCount", Whole(fun (s: Settings) v -> { s with ProbeFailCount = v })
          "ProbeRecoverCount", Whole(fun (s: Settings) v -> { s with ProbeRecoverCount = v })
          "DemotedMetric", Whole(fun (s: Settings) v -> { s with DemotedMetric = v }) ]

    /// The keys the section may contain: one for each field of UplinkAutoSwitch.Settings.
    let keys: string list = fields |> List.map fst

    /// Comments and a comma after the last entry are accepted, as in any appsettings.json.
    let private documentOptions =
        JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true)

    let private kindText (kind: JsonValueKind) : string =
        match kind with
        | JsonValueKind.String -> "a text"
        | JsonValueKind.Number -> "a number"
        | JsonValueKind.True
        | JsonValueKind.False -> "true or false"
        | JsonValueKind.Array -> "a list"
        | JsonValueKind.Object -> "an object"
        | JsonValueKind.Null -> "null"
        | _ -> "nothing"

    let private wrongType (key: string) (wanted: string) (value: JsonElement) : Result<Settings, string> =
        Error(sprintf "%s must be %s, found %s" key wanted (kindText value.ValueKind))

    let private applyField (key: string) (field: Field) (value: JsonElement) (settings: Settings) : Result<Settings, string> =
        match field, value.ValueKind with
        | Text set, JsonValueKind.String -> Ok(set settings (value.GetString()))
        | Text _, _ -> wrongType key "a text (in double quotes)" value
        | Seconds set, JsonValueKind.Number ->
            match value.TryGetDouble() with
            | true, number when Double.IsFinite number -> Ok(set settings number)
            | _ -> Error(sprintf "%s is not a usable number" key)
        | Seconds _, _ -> wrongType key "a number of seconds (without quotes)" value
        | Whole set, JsonValueKind.Number ->
            match value.TryGetInt32() with
            | true, number -> Ok(set settings number)
            | _ -> Error(sprintf "%s must be a whole number" key)
        | Whole _, _ -> wrongType key "a whole number (without quotes)" value
        | Flag set, JsonValueKind.True -> Ok(set settings true)
        | Flag set, JsonValueKind.False -> Ok(set settings false)
        | Flag _, _ -> wrongType key "true or false (without quotes)" value
        | Texts set, JsonValueKind.Array ->
            let items = List.ofSeq (value.EnumerateArray())

            match items |> List.tryFind (fun item -> item.ValueKind <> JsonValueKind.String) with
            | Some wrong -> Error(sprintf "%s must be a list of texts, found %s in it" key (kindText wrong.ValueKind))
            | None -> Ok(set settings (items |> List.map (fun item -> item.GetString())))
        | Texts _, _ -> wrongType key "a list of texts ([\"...\", \"...\"])" value

    /// The settings of the section over the built-in values; what is wrong goes to problems.
    let private readSection (section: JsonElement) (problems: ResizeArray<string>) : Settings =
        let seen = HashSet<string>(StringComparer.Ordinal)
        let mutable settings = Settings.defaults

        for property in section.EnumerateObject() do
            let key = property.Name

            if not (seen.Add key) then
                problems.Add(sprintf "%s appears more than once" key)
            else
                match fields |> List.tryFind (fun (name, _) -> name = key) with
                | Some(_, field) ->
                    match applyField key field property.Value settings with
                    | Ok updated -> settings <- updated
                    | Error problem -> problems.Add problem
                | None ->
                    let hint =
                        match keys |> List.tryFind (fun name -> String.Equals(name, key, StringComparison.OrdinalIgnoreCase)) with
                        | Some name -> sprintf " (the key is \"%s\": upper and lower case count)" name
                        | None -> ""

                    problems.Add(sprintf "unknown key \"%s\" in \"%s\"%s" key AppConfig.Section hint)

        settings

    let private undefinedVariable = Regex(@"%[^%\\/:]+%", RegexOptions.CultureInvariant)

    /// A folder named in the configuration, as a full path. Environment variables such as
    /// %ProgramData% are expanded; a relative path is relative to the executable, never to the
    /// current directory (a service starts in System32).
    let resolveDirectory (baseDirectory: string) (text: string) : Result<string, string> =
        if String.IsNullOrWhiteSpace text then
            Error(sprintf "%s is empty" AppConfig.LogDirectoryKey)
        else
            let expanded = Environment.ExpandEnvironmentVariables(text.Trim())

            if undefinedVariable.IsMatch expanded then
                Error(sprintf "%s: '%s' names an environment variable that is not defined" AppConfig.LogDirectoryKey text)
            elif Path.IsPathRooted expanded && not (Path.IsPathFullyQualified expanded) then
                Error(
                    sprintf
                        "%s: '%s' must be a full path (C:\\...) or a path relative to the executable"
                        AppConfig.LogDirectoryKey
                        text
                )
            else
                try
                    let rooted =
                        if Path.IsPathFullyQualified expanded then
                            expanded
                        else
                            Path.Combine(baseDirectory, expanded)

                    Ok(Path.TrimEndingDirectorySeparator(Path.GetFullPath rooted))
                with ex ->
                    Error(sprintf "%s: '%s' is not a usable path: %s" AppConfig.LogDirectoryKey text ex.Message)

    /// What the values themselves have wrong, once every key has the right type.
    let private validate (settings: Settings) : string list * Settings =
        let fromCore = Settings.validate settings

        // The pipe server refuses a name with a path in it; say so here, not at the start.
        let fromPipe =
            UplinkAutoSwitch.Ipc.PipeServerOptions.validate (UplinkAutoSwitch.Ipc.PipeServerOptions.ofSettings settings)
            |> List.filter (fun problem -> problem.StartsWith("PipeName", StringComparison.Ordinal))
            |> List.filter (fun problem -> not (List.contains problem fromCore))

        let sids = settings.AllowedUserSids |> List.map Sid.normalise

        let fromSids =
            sids
            |> List.choose (fun result ->
                match result with
                | Error problem -> Some(sprintf "AllowedUserSids: %s" problem)
                | Ok _ -> None)

        let normalised =
            sids
            |> List.choose (fun result ->
                match result with
                | Ok sid -> Some sid
                | Error _ -> None)
            |> List.distinct

        fromCore @ fromPipe @ fromSids, { settings with AllowedUserSids = normalised }

    /// The configuration in a text. baseDirectory is the folder of the executable: a relative
    /// LogDirectory is taken from there. Error lists everything that is wrong, not only the first.
    let parse (baseDirectory: string) (json: string) : Result<AppConfig, string list> =
        try
            use document = JsonDocument.Parse((if isNull json then "" else json), documentOptions)
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error [ sprintf "the file must contain one JSON object, found %s" (kindText root.ValueKind) ]
            else
                let problems = ResizeArray<string>()
                let seen = HashSet<string>(StringComparer.Ordinal)
                let mutable settings = Settings.defaults
                let mutable logDirectory: string option = None

                for property in root.EnumerateObject() do
                    let key = property.Name
                    let value = property.Value

                    if not (seen.Add key) then
                        problems.Add(sprintf "\"%s\" appears more than once" key)
                    elif key = AppConfig.Section then
                        if value.ValueKind = JsonValueKind.Object then
                            settings <- readSection value problems
                        else
                            problems.Add(
                                sprintf "\"%s\" must be an object ({ ... }), found %s" AppConfig.Section (kindText value.ValueKind)
                            )
                    elif key = AppConfig.LogDirectoryKey then
                        if value.ValueKind = JsonValueKind.String then
                            match resolveDirectory baseDirectory (value.GetString()) with
                            | Ok directory -> logDirectory <- Some directory
                            | Error problem -> problems.Add problem
                        else
                            problems.Add(
                                sprintf
                                    "%s must be a text (in double quotes), found %s"
                                    AppConfig.LogDirectoryKey
                                    (kindText value.ValueKind)
                            )
                    else
                        problems.Add(
                            sprintf
                                "unknown key \"%s\" (the file may contain \"%s\" and \"%s\")"
                                key
                                AppConfig.Section
                                AppConfig.LogDirectoryKey
                        )

                let invalid, checkedSettings = validate settings
                problems.AddRange invalid

                if problems.Count > 0 then
                    Error(List.ofSeq problems)
                else
                    let standard = AppConfig.defaultLogDirectory ()
                    let directory = logDirectory |> Option.defaultValue standard

                    Ok
                        { Settings = checkedSettings
                          LogDirectory = directory
                          // Naming the default folder changes nothing: install still creates it.
                          LogDirectoryConfigured =
                            not (String.Equals(directory, standard, StringComparison.OrdinalIgnoreCase))
                          File = None }
        with :? JsonException as ex ->
            Error [ sprintf "not valid JSON: %s" ex.Message ]

    /// The configuration of the executable in baseDirectory: appsettings.json there, or the
    /// built-in values when the file does not exist. Error is one line that names the file.
    let load (baseDirectory: string) : Result<AppConfig, string> =
        let path = Path.Combine(baseDirectory, AppConfig.FileName)

        try
            if not (File.Exists path) then
                Ok(AppConfig.defaults ())
            else
                match parse baseDirectory (File.ReadAllText path) with
                | Ok config -> Ok { config with File = Some path }
                | Error problems -> Error(sprintf "The configuration %s is not valid: %s." path (String.Join("; ", problems)))
        with ex ->
            Error(sprintf "The configuration %s cannot be read: %s" path ex.Message)
