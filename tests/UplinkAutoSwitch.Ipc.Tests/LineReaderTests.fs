/// The line reader both ends of the channel use, fed by a stream that returns exactly the pieces
/// a test gives it.
module UplinkAutoSwitch.Ipc.Tests.LineReaderTests

open System
open System.Collections.Generic
open System.IO
open System.IO.Pipes
open System.Text
open System.Threading
open Xunit
open UplinkAutoSwitch.Ipc
open UplinkAutoSwitch.Ipc.Tests.Support

/// Hands out the given pieces, one per read, then ends.
type PieceStream(pieces: byte[] list) =
    inherit Stream()
    let queue = Queue<byte[]>(pieces)

    member _.PiecesLeft: int = queue.Count

    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = raise (NotSupportedException())

    override _.Position
        with get () = raise (NotSupportedException())
        and set (_: int64) = raise (NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_: int64, _: SeekOrigin) : int64 = raise (NotSupportedException())
    override _.SetLength(_: int64) : unit = raise (NotSupportedException())
    override _.Write(_: byte[], _: int, _: int) : unit = raise (NotSupportedException())

    override _.Read(buffer: byte[], offset: int, count: int) : int =
        if queue.Count = 0 then
            0
        else
            let piece = queue.Dequeue()

            if piece.Length > count then
                failwithf "test piece of %d bytes does not fit a read of %d" piece.Length count

            Array.Copy(piece, 0, buffer, offset, piece.Length)
            piece.Length

let private utf8 (text: string) : byte[] = UTF8Encoding(false).GetBytes text

let private next (reader: LineReader) : LineRead =
    let read = reader.ReadAsync CancellationToken.None
    Assert.True(read.Wait 5000, "the read did not complete")
    read.Result

/// Everything the reader returns, up to and including the end of the stream or a too long line.
let private readAll (reader: LineReader) : LineRead list =
    let rec loop (found: LineRead list) =
        match next reader with
        | Line _ as line -> loop (line :: found)
        | last -> List.rev (last :: found)

    loop []

let private readPieces (limit: int) (pieces: byte[] list) : LineRead list =
    use stream = new PieceStream(pieces)
    readAll (LineReader(stream, limit))

[<Fact>]
let ``a line ends with LF or CRLF and comes without its line end`` () =
    let found = readPieces 100 [ utf8 "one\ntwo\r\nthree\n" ]
    Assert.Equal<LineRead list>([ Line "one"; Line "two"; Line "three"; EndOfStream ], found)

[<Fact>]
let ``a line split over several reads is put together`` () =
    let found =
        readPieces 100 [ utf8 "{\"cmd\":"; utf8 "\"sta"; utf8 "tus\"}"; utf8 "\n{\"cmd\""; utf8 ":\"pause\"}\n" ]

    Assert.Equal<LineRead list>([ Line "{\"cmd\":\"status\"}"; Line "{\"cmd\":\"pause\"}"; EndOfStream ], found)

[<Fact>]
let ``a carriage return and its line feed may arrive in different reads`` () =
    let found = readPieces 100 [ utf8 "one\r"; utf8 "\ntwo\r\n" ]
    Assert.Equal<LineRead list>([ Line "one"; Line "two"; EndOfStream ], found)

[<Fact>]
let ``a carriage return inside a line is kept`` () =
    let found = readPieces 100 [ utf8 "one\rtwo\r\n" ]
    Assert.Equal<LineRead list>([ Line "one\rtwo"; EndOfStream ], found)

[<Fact>]
let ``a character of several bytes split between two reads is decoded whole`` () =
    // U+00E8 is C3 A8, U+20AC is E2 82 AC, U+1F600 is F0 9F 98 80.
    let text = "aèb€c\U0001F600d"
    let bytes = utf8 (text + "\n")

    for cut in 1 .. bytes.Length - 1 do
        let found = readPieces 100 [ bytes.[.. cut - 1]; bytes.[cut..] ]
        Assert.Equal<LineRead list>([ Line text; EndOfStream ], found)

[<Fact>]
let ``a byte order mark in front of a line is dropped`` () =
    let mark = [| 0xEFuy; 0xBBuy; 0xBFuy |]

    let found =
        readPieces 100 [ Array.append mark (utf8 "first\n"); Array.append mark (utf8 "second\r\n"); utf8 "third\n" ]

    Assert.Equal<LineRead list>([ Line "first"; Line "second"; Line "third"; EndOfStream ], found)

[<Fact>]
let ``only one byte order mark is dropped and only at the start of a line`` () =
    let mark = [| 0xEFuy; 0xBBuy; 0xBFuy |]
    // Written as a number: a literal mark in the source would be invisible.
    let markChar = String(char 0xFEFF, 1)
    let found = readPieces 100 [ Array.concat [ mark; mark; utf8 "a"; mark; utf8 "b\n" ] ]
    Assert.Equal<LineRead list>([ Line(markChar + "a" + markChar + "b"); EndOfStream ], found)

[<Fact>]
let ``an empty line comes out as an empty line`` () =
    let found = readPieces 100 [ utf8 "\n\r\none\n\n" ]
    Assert.Equal<LineRead list>([ Line ""; Line ""; Line "one"; Line ""; EndOfStream ], found)

[<Fact>]
let ``text after the last line end is dropped when the stream ends`` () =
    let found = readPieces 100 [ utf8 "whole\nhalf a li"; utf8 "ne" ]
    Assert.Equal<LineRead list>([ Line "whole"; EndOfStream ], found)

[<Fact>]
let ``the end of the stream is reported again on every later read`` () =
    use stream = new PieceStream([ utf8 "one\n" ])
    let reader = LineReader(stream, 100)
    Assert.Equal(Line "one", next reader)
    Assert.Equal(EndOfStream, next reader)
    Assert.Equal(EndOfStream, next reader)

[<Fact>]
let ``a line of exactly the limit passes and one character more is too long`` () =
    let exact = String('x', 50)
    Assert.Equal<LineRead list>([ Line exact; EndOfStream ], readPieces 50 [ utf8 (exact + "\n") ])
    Assert.Equal<LineRead list>([ TooLong ], readPieces 50 [ utf8 (exact + "y\n") ])

[<Fact>]
let ``the limit counts characters, not bytes`` () =
    // Fifty characters of three bytes each (U+20AC).
    let exact = String('€', 50)
    Assert.Equal<LineRead list>([ Line exact; EndOfStream ], readPieces 50 [ utf8 (exact + "\n") ])
    Assert.Equal<LineRead list>([ TooLong ], readPieces 50 [ utf8 (exact + "€\n") ])

[<Fact>]
let ``a byte order mark and a carriage return do not count towards the limit`` () =
    let exact = String('x', 50)
    let mark = [| 0xEFuy; 0xBBuy; 0xBFuy |]
    let found = readPieces 50 [ Array.append mark (utf8 (exact + "\r\n")) ]
    Assert.Equal<LineRead list>([ Line exact; EndOfStream ], found)
    let tooLong = readPieces 50 [ Array.append mark (utf8 (exact + "y\r\n")) ]
    Assert.Equal<LineRead list>([ TooLong ], tooLong)

[<Fact>]
let ``a line without end is cut off as soon as it passes the limit, without reading on`` () =
    let pieces = List.replicate 40 (utf8 (String('x', 100)))
    use stream = new PieceStream(pieces)
    let reader = LineReader(stream, 1000)
    Assert.Equal(TooLong, next reader)
    // 1000 characters and the two of allowance fit in eleven pieces: the rest was never read.
    Assert.Equal(40 - 11, stream.PiecesLeft)

[<Fact>]
let ``lines before a too long one are delivered and too long is final`` () =
    use stream = new PieceStream([ utf8 ("fine\n" + String('x', 200) + "\nnever seen\n") ])
    let reader = LineReader(stream, 100)
    Assert.Equal(Line "fine", next reader)
    Assert.Equal(TooLong, next reader)
    Assert.Equal(TooLong, next reader)

[<Fact>]
let ``bytes that are not UTF-8 become replacement characters instead of an error`` () =
    let found = readPieces 100 [ [| byte 'a'; 0xFFuy; 0xC3uy; byte 'b'; 10uy |] ]
    Assert.Equal<LineRead list>([ Line "a��b"; EndOfStream ], found)

[<Fact>]
let ``a cancelled read on a pipe loses nothing: the next read resumes the line`` () =
    within 20.0 (fun scope ->
        let name = newPipeName ()

        // With buffers: a write to a pipe without any completes only when the other end reads.
        let near =
            scope.Use(
                new NamedPipeServerStream(
                    name,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    4096,
                    4096
                )
            )

        let far =
            scope.Use(new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))

        let connected = near.WaitForConnectionAsync()
        far.Connect 5000
        Assert.True(connected.Wait 5000, "the pipe did not connect")

        let reader = LineReader(near, 100)
        far.Write(utf8 "half", 0, 4)
        use cancel = new CancellationTokenSource(200)
        let cancelled = reader.ReadAsync cancel.Token

        let failure =
            Assert.ThrowsAny<Exception>(fun () ->
                if not (cancelled.Wait 5000) then
                    failwith "the read was not cancelled")

        Assert.True(cancelled.IsCanceled, sprintf "expected a cancelled read, got: %O" failure)
        far.Write(utf8 " line\n", 0, 6)
        Assert.Equal(Line "half line", next reader))
