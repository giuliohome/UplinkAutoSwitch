namespace UplinkAutoSwitch.Windows

open System
open System.Globalization
open System.IO
open System.Text

/// The log of the service: one "yyyy-MM-dd HH:mm:ss <line>" per entry, local time, and a single
/// archive "<file>.1" (DESIGN.md, section 12).
///
/// Write never throws and never waits for anything but its own lock: a log that cannot be
/// written must not disturb the service. Lines that could not be written are counted, and the
/// count is reported in the log as soon as writing works again.
///
/// The folder is not created here. The installer creates it, writable by SYSTEM and
/// administrators only; a folder created on demand would get whatever its parent allows.
type FileLog(path: string, maxBytes: int64, now: unit -> DateTime) =
    let sync = obj ()
    let encoding = UTF8Encoding(false)
    let archive = path + ".1"
    let mutable lost = 0
    let mutable lastFailure = ""

    let entry (line: string) : string =
        sprintf
            "%s %s\r\n"
            ((now ()).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
            (Errors.singleLine line)

    /// Above the limit the file becomes the archive, replacing the previous one.
    let rotate () =
        let info = FileInfo path

        if info.Exists && info.Length > maxBytes then
            File.Move(path, archive, true)

    /// Opened for each entry and closed again: nothing stays locked, and the file can be read,
    /// renamed or deleted by an administrator while the service runs.
    let append (text: string) =
        use stream =
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete)

        let bytes = encoding.GetBytes text
        stream.Write(bytes, 0, bytes.Length)

    /// Rotation limit of the service's log: 1 MiB.
    static member DefaultMaxBytes: int64 = 1048576L

    /// The log of the service at this path, with local time and the 1 MiB limit.
    new(path: string) = FileLog(path, FileLog.DefaultMaxBytes, (fun () -> DateTime.Now))

    member _.Path: string = path

    member _.ArchivePath: string = archive

    /// Appends one entry. A line break inside the line becomes a space.
    member _.Write(line: string) : unit =
        try
            lock sync (fun () ->
                try
                    // A rotation that fails must not cost the entry: it goes to the same file,
                    // and the rotation is tried again at the next entry.
                    (try
                        rotate ()
                     with _ ->
                         ())

                    let text =
                        if lost > 0 then
                            entry (
                                sprintf
                                    "LOG: %d line(s) before this one could not be written (%s)."
                                    lost
                                    lastFailure
                            )
                            + entry line
                        else
                            entry line

                    append text
                    lost <- 0
                    lastFailure <- ""
                with error ->
                    if lost < Int32.MaxValue then
                        lost <- lost + 1

                    lastFailure <- error.GetType().Name)
        with _ ->
            ()
