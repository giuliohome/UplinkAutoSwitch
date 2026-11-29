namespace UplinkAutoSwitch.Ipc

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// What a LineReader found next on its stream.
type internal LineRead =
    /// One complete line: without its line end and without a leading byte order mark.
    | Line of string
    /// A line longer than the limit. The reader stops there: every later read returns TooLong.
    | TooLong
    /// The stream ended. Text after the last line end is dropped: it never became a message.
    | EndOfStream

/// Reads a UTF-8 stream line by line. A line ends with LF or CRLF; a byte order mark in front of
/// a line is dropped (Windows PowerShell sends one with [Text.Encoding]::UTF8). Never keeps more
/// than the limit of one line in memory, whatever the other end sends.
/// One reader per stream and one read at a time.
[<Sealed>]
type internal LineReader(stream: Stream, maxLineChars: int) =
    // Written as a number: an escape or a literal could end up as an invisible character here.
    static let byteOrderMark = char 0xFEFF

    let bytes: byte[] = Array.zeroCreate 4096
    let chars: char[] = Array.zeroCreate (Encoding.UTF8.GetMaxCharCount 4096)
    // Invalid bytes become U+FFFD instead of an exception: such a line then fails to parse.
    let decoder = UTF8Encoding(false, false).GetDecoder()
    let current = StringBuilder()
    let ready = Queue<LineRead>()
    let mutable final: LineRead option = None

    let takeLine () : string =
        let mutable start = 0
        let mutable length = current.Length

        if length > 0 && current.[length - 1] = '\r' then
            length <- length - 1

        if length > 0 && current.[0] = byteOrderMark then
            start <- 1
            length <- length - 1

        let text = current.ToString(start, length)
        current.Clear() |> ignore
        text

    /// Splits the decoded characters chars.[0 .. count - 1] into lines.
    let accept (count: int) =
        let mutable index = 0

        while index < count && final.IsNone do
            let newline = Array.IndexOf(chars, '\n', index, count - index)
            let stop = if newline < 0 then count else newline
            let run = stop - index

            // A byte order mark and a carriage return are not part of the line: leave room for
            // both until the line is complete. Beyond that the line is too long whatever follows.
            if current.Length + run > maxLineChars + 2 then
                current.Clear() |> ignore
                final <- Some TooLong
            else
                current.Append(chars, index, run) |> ignore

                if newline >= 0 then
                    let text = takeLine ()

                    if text.Length > maxLineChars then
                        final <- Some TooLong
                    else
                        ready.Enqueue(Line text)

                index <- if newline < 0 then count else newline + 1

    /// The next line, TooLong or EndOfStream. Lines read before a TooLong or the end of the
    /// stream are returned first. A cancelled read loses nothing: the next one resumes.
    member _.ReadAsync(cancellation: CancellationToken) : Task<LineRead> =
        task {
            while ready.Count = 0 && final.IsNone do
                // Never back on the caller's synchronization context: callers wait for this task
                // with a blocking Wait, which would then wait for itself.
                let! count = stream.ReadAsync(Memory<byte>(bytes), cancellation).ConfigureAwait false

                if count = 0 then
                    final <- Some EndOfStream
                else
                    accept (decoder.GetChars(bytes, 0, count, chars, 0, false))

            if ready.Count > 0 then
                return ready.Dequeue()
            else
                return (final |> Option.defaultValue EndOfStream)
        }
