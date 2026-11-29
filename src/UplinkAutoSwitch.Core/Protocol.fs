namespace UplinkAutoSwitch

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks

/// Who is at the other end of a control connection, as established by the pipe server.
type ClientIdentity =
    { Sid: string
      Name: string
      /// Member of BUILTIN\Administrators with the group enabled: an elevated token.
      IsElevatedAdmin: bool
      IsSystem: bool }

/// Requests a client can send. One JSON line each; see DESIGN.md, sections 7 to 9.
type Request =
    | Status
    | ShutdownPrepare
    | ShutdownConfirm
    /// clearConfirmed also drops a confirmed shutdown hold (used by the CLI to recover).
    | ShutdownCancel of clearConfirmed: bool
    | IcsOn
    | IcsOff
    | IcsAuto
    | Pause
    | Resume

module ResponseCode =
    [<Literal>]
    let Ok = "ok"

    [<Literal>]
    let Unauthorized = "unauthorized"

    [<Literal>]
    let BadRequest = "bad-request"

    /// The ICS state could not be read.
    [<Literal>]
    let IcsUnknown = "ics-unknown"

    /// An ICS change failed, or its verification did.
    [<Literal>]
    let IcsFailed = "ics-failed"

    /// Refused because a shutdown hold is active.
    [<Literal>]
    let HoldActive = "hold-active"

    /// No home uplink to share.
    [<Literal>]
    let NoUplink = "no-uplink"

    /// shutdown-confirm without a shutdown-prepare on the same connection.
    [<Literal>]
    let NotPrepared = "not-prepared"

    [<Literal>]
    let Internal = "internal"

/// What the service knows right now; returned by every request so a client can show it.
type StatusSnapshot =
    { Version: string
      Uptime: float
      /// auto | manual-off | paused | passive | starting (markers not readable yet)
      Mode: string
      HoldActive: bool
      HoldSessions: int
      ConfirmedSecondsAgo: float option
      IcsKnown: bool
      Ics: IcsState
      IcsAgeSeconds: float option
      IcsError: string
      Uplink: string
      UplinkStableSeconds: float
      PrivateUp: bool
      PrivateSeconds: float
      UsbState: string
      WifiDevice: string
      WifiAdapter: string
      Ssid: string
      BootRepair: string
      LastError: string
      /// The Internet probe (DESIGN.md, section 6.8): off | on
      Probe: string
      /// unknown | passing | failing
      CableProbe: string
      WifiProbe: string
      /// The cable has the demoted metric and the Wi-Fi may take its place.
      CableDemoted: bool }

type Response =
    { Ok: bool
      Code: string
      Message: string
      /// ICS roles read by the service for this request, when it read them.
      Ics: IcsState option
      /// Connections whose sharing this request switched off.
      Changed: string list
      /// What did not go fully well although the request did what it was asked: a setting that
      /// could not be saved, a restart of the private adapter that failed. Empty when all is well.
      Warnings: string list
      Status: StatusSnapshot option }

module Response =
    let ok (message: string) : Response =
        { Ok = true
          Code = ResponseCode.Ok
          Message = message
          Ics = None
          Changed = []
          Warnings = []
          Status = None }

    let error (code: string) (message: string) : Response =
        { Ok = false
          Code = code
          Message = message
          Ics = None
          Changed = []
          Warnings = []
          Status = None }

/// Line-delimited JSON codec. Field names are part of the contract with the PowerShell clients.
module Protocol =
    [<Literal>]
    let Version = 1

    let commandName (request: Request) =
        match request with
        | Status -> "status"
        | ShutdownPrepare -> "shutdown-prepare"
        | ShutdownConfirm -> "shutdown-confirm"
        | ShutdownCancel _ -> "shutdown-cancel"
        | IcsOn -> "ics-on"
        | IcsOff -> "ics-off"
        | IcsAuto -> "ics-auto"
        | Pause -> "pause"
        | Resume -> "resume"

    /// Requests reserved to an elevated administrator or LocalSystem.
    let requiresAdmin (request: Request) =
        match request with
        | IcsOn
        | IcsOff
        | IcsAuto
        | Pause
        | Resume -> true
        | Status
        | ShutdownPrepare
        | ShutdownConfirm
        | ShutdownCancel _ -> false

    let private render (write: Utf8JsonWriter -> unit) : string =
        use stream = new MemoryStream()
        let writer = new Utf8JsonWriter(stream)
        write writer
        writer.Flush()
        writer.Dispose()
        Encoding.UTF8.GetString(stream.ToArray())

    let private writeStrings (writer: Utf8JsonWriter) (name: string) (values: string list) =
        writer.WriteStartArray name

        for value in values do
            writer.WriteStringValue value

        writer.WriteEndArray()

    let private writeIcs (writer: Utf8JsonWriter) (name: string) (ics: IcsState) =
        writer.WriteStartObject name
        writeStrings writer "public" ics.Public
        writeStrings writer "private" ics.Private

        // "listed" is written only when it says more than the two roles do.
        if ics.Listed |> List.exists (fun name -> not (List.contains name ics.Public || List.contains name ics.Private)) then
            writeStrings writer "listed" ics.Listed

        writer.WriteEndObject()

    let private writeOptionalNumber (writer: Utf8JsonWriter) (name: string) (value: float option) =
        match value with
        | Some number -> writer.WriteNumber(name, number)
        | None -> writer.WriteNull name

    let private writeRequest (id: int option) (request: Request) : string =
        render (fun writer ->
            writer.WriteStartObject()
            writer.WriteNumber("v", Version)

            match id with
            | Some number -> writer.WriteNumber("id", number)
            | None -> ()

            writer.WriteString("cmd", commandName request)

            match request with
            | ShutdownCancel clearConfirmed -> writer.WriteBoolean("confirmed", clearConfirmed)
            | _ -> ()

            writer.WriteEndObject())

    let encodeRequest (request: Request) : string = writeRequest None request

    /// A client may number its requests: the server echoes the number in the answer, so a late
    /// answer to a request the client gave up on is not taken for the answer to the next one.
    let encodeRequestWithId (id: int) (request: Request) : string = writeRequest (Some id) request

    let private tryString (element: JsonElement) (name: string) : string option =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> Some(value.GetString())
        | _ -> None

    let private tryBool (element: JsonElement) (name: string) : bool option =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.True -> Some true
        | true, value when value.ValueKind = JsonValueKind.False -> Some false
        | _ -> None

    let private tryNumber (element: JsonElement) (name: string) : float option =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Number -> Some(value.GetDouble())
        | _ -> None

    let private strings (element: JsonElement) (name: string) : string list =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Array ->
            [ for item in value.EnumerateArray() do
                  if item.ValueKind = JsonValueKind.String then
                      yield item.GetString() ]
        | _ -> []

    let private tryObject (element: JsonElement) (name: string) : JsonElement option =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.Object -> Some value
        | _ -> None

    /// Ok None without an "id" (or with null); Ok(Some n) for a whole number that fits an Int32,
    /// however it is written (7, 7.0, 7e0); Error for anything else: it could not be echoed.
    let private readId (root: JsonElement) : Result<int option, string> =
        match root.TryGetProperty "id" with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            let number = value.GetDouble()

            if number = Math.Truncate number && number >= -2147483648.0 && number <= 2147483647.0 then
                Result.Ok(Some(int number))
            else
                Error "\"id\" must be a whole number between -2147483648 and 2147483647"
        | true, value when value.ValueKind <> JsonValueKind.Null -> Error "\"id\" must be a number"
        | _ -> Result.Ok None

    /// "v" may be missing; when present it must be exactly this version.
    let private readVersion (root: JsonElement) : Result<unit, string> =
        match root.TryGetProperty "v" with
        | true, value when value.ValueKind = JsonValueKind.Number ->
            let number = value.GetDouble()

            if number = float Version then
                Result.Ok()
            else
                Error(sprintf "unsupported protocol version %g" number)
        | true, value when value.ValueKind <> JsonValueKind.Null -> Error "\"v\" must be a number"
        | _ -> Result.Ok()

    /// A text that came from the other side, cut before it goes into a message or the log.
    let private shorten (text: string) : string =
        if text.Length <= 40 then
            text
        else
            // Never cut a surrogate pair in half: the result must stay valid text.
            let length = if Char.IsHighSurrogate text.[39] then 39 else 40
            text.Substring(0, length) + "..."

    /// The "id" of a request or response line, when it has one that can be echoed. Never throws.
    let messageId (line: string) : int option =
        try
            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind = JsonValueKind.Object then
                match readId root with
                | Result.Ok id -> id
                | Error _ -> None
            else
                None
        with _ ->
            None

    let decodeRequest (line: string) : Result<Request, string> =
        try
            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error "the request is not a JSON object"
            else
                match readVersion root, readId root with
                | Error message, _
                | _, Error message -> Error message
                | Result.Ok(), Result.Ok _ ->
                    match tryString root "cmd" with
                    | None -> Error "the request has no \"cmd\""
                    | Some "status" -> Result.Ok Status
                    | Some "shutdown-prepare" -> Result.Ok ShutdownPrepare
                    | Some "shutdown-confirm" -> Result.Ok ShutdownConfirm
                    | Some "shutdown-cancel" ->
                        Result.Ok(ShutdownCancel(tryBool root "confirmed" |> Option.defaultValue false))
                    | Some "ics-on" -> Result.Ok IcsOn
                    | Some "ics-off" -> Result.Ok IcsOff
                    | Some "ics-auto" -> Result.Ok IcsAuto
                    | Some "pause" -> Result.Ok Pause
                    | Some "resume" -> Result.Ok Resume
                    | Some other -> Error(sprintf "unknown command \"%s\"" (shorten other))
        with
        | :? JsonException as ex -> Error(sprintf "the request is not valid JSON: %s" ex.Message)
        // JsonDocument accepts an escape such as \ud800 without its pair, and reading that string
        // fails later with another exception type; a null line fails before parsing.
        | ex -> Error(sprintf "the request cannot be read: %s" ex.Message)

    let private writeStatus (writer: Utf8JsonWriter) (status: StatusSnapshot) =
        writer.WriteStartObject "status"
        writer.WriteString("version", status.Version)
        writer.WriteNumber("uptime", status.Uptime)
        writer.WriteString("mode", status.Mode)
        writer.WriteBoolean("holdActive", status.HoldActive)
        writer.WriteNumber("holdSessions", status.HoldSessions)
        writeOptionalNumber writer "confirmedSecondsAgo" status.ConfirmedSecondsAgo
        writer.WriteBoolean("icsKnown", status.IcsKnown)
        writeIcs writer "ics" status.Ics
        writeOptionalNumber writer "icsAgeSeconds" status.IcsAgeSeconds
        writer.WriteString("icsError", status.IcsError)
        writer.WriteString("uplink", status.Uplink)
        writer.WriteNumber("uplinkStableSeconds", status.UplinkStableSeconds)
        writer.WriteBoolean("privateUp", status.PrivateUp)
        writer.WriteNumber("privateSeconds", status.PrivateSeconds)
        writer.WriteString("usbState", status.UsbState)
        writer.WriteString("wifiDevice", status.WifiDevice)
        writer.WriteString("wifiAdapter", status.WifiAdapter)
        writer.WriteString("ssid", status.Ssid)
        writer.WriteString("bootRepair", status.BootRepair)
        writer.WriteString("lastError", status.LastError)
        writer.WriteString("probe", status.Probe)
        writer.WriteString("cableProbe", status.CableProbe)
        writer.WriteString("wifiProbe", status.WifiProbe)
        writer.WriteBoolean("cableDemoted", status.CableDemoted)
        writer.WriteEndObject()

    let private writeResponse (id: int option) (response: Response) : string =
        render (fun writer ->
            writer.WriteStartObject()
            writer.WriteNumber("v", Version)

            match id with
            | Some number -> writer.WriteNumber("id", number)
            | None -> ()

            writer.WriteBoolean("ok", response.Ok)
            writer.WriteString("code", response.Code)
            writer.WriteString("message", response.Message)

            match response.Ics with
            | Some ics -> writeIcs writer "ics" ics
            | None -> writer.WriteNull "ics"

            writeStrings writer "changed" response.Changed

            if not (List.isEmpty response.Warnings) then
                writeStrings writer "warnings" response.Warnings

            match response.Status with
            | Some status -> writeStatus writer status
            | None -> writer.WriteNull "status"

            writer.WriteEndObject())

    let encodeResponse (response: Response) : string = writeResponse None response

    /// The answer to a numbered request carries the same number.
    let encodeResponseWithId (id: int option) (response: Response) : string = writeResponse id response

    let private readIcs (element: JsonElement) : IcsState =
        IcsState.createListed (strings element "public") (strings element "private") (strings element "listed")

    let private readStatus (element: JsonElement) : StatusSnapshot =
        let text name =
            tryString element name |> Option.defaultValue ""

        let number name =
            tryNumber element name |> Option.defaultValue 0.0

        let flag name =
            tryBool element name |> Option.defaultValue false

        { Version = text "version"
          Uptime = number "uptime"
          Mode = text "mode"
          HoldActive = flag "holdActive"
          HoldSessions = int (number "holdSessions")
          ConfirmedSecondsAgo = tryNumber element "confirmedSecondsAgo"
          IcsKnown = flag "icsKnown"
          Ics =
            (match tryObject element "ics" with
             | Some ics -> readIcs ics
             | None -> IcsState.off)
          IcsAgeSeconds = tryNumber element "icsAgeSeconds"
          IcsError = text "icsError"
          Uplink = text "uplink"
          UplinkStableSeconds = number "uplinkStableSeconds"
          PrivateUp = flag "privateUp"
          PrivateSeconds = number "privateSeconds"
          UsbState = text "usbState"
          WifiDevice = text "wifiDevice"
          WifiAdapter = text "wifiAdapter"
          Ssid = text "ssid"
          BootRepair = text "bootRepair"
          LastError = text "lastError"
          // Absent in the answer of a service older than 1.1.0: no probe there.
          Probe = tryString element "probe" |> Option.defaultValue "off"
          CableProbe = tryString element "cableProbe" |> Option.defaultValue "unknown"
          WifiProbe = tryString element "wifiProbe" |> Option.defaultValue "unknown"
          CableDemoted = flag "cableDemoted" }

    let decodeResponse (line: string) : Result<Response, string> =
        try
            use document = JsonDocument.Parse line
            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error "the response is not a JSON object"
            else
                match tryBool root "ok", tryString root "code" with
                | Some ok, Some code ->
                    Result.Ok
                        { Ok = ok
                          Code = code
                          Message = tryString root "message" |> Option.defaultValue ""
                          Ics = tryObject root "ics" |> Option.map readIcs
                          Changed = strings root "changed"
                          Warnings = strings root "warnings"
                          Status = tryObject root "status" |> Option.map readStatus }
                | _ -> Error "the response has no \"ok\" or no \"code\""
        with
        | :? JsonException as ex -> Error(sprintf "the response is not valid JSON: %s" ex.Message)
        | ex -> Error(sprintf "the response cannot be read: %s" ex.Message)

/// The pipe server hands every request to this; the engine runner implements it.
/// What the caller guarantees (the shutdown holds of the engine depend on it):
/// - the requests of a session are handed over one at a time: the next one only after the task
///   of the previous one has completed;
/// - SessionClosed is called exactly once for every session, after the task of its last
///   HandleAsync has completed, and no HandleAsync with that number follows;
/// - a session number is never given to another connection while this handler is in use.
type IRequestHandler =
    /// session identifies the connection: the same number for every request it sends.
    abstract HandleAsync: identity: ClientIdentity * session: int * request: Request -> Task<Response>

    /// The connection is gone, however it ended, and all its requests have completed.
    abstract SessionClosed: session: int -> unit
