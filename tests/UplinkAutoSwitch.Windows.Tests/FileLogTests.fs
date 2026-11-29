module UplinkAutoSwitch.Windows.Tests.FileLogTests

open System
open System.Globalization
open System.IO
open System.Text.RegularExpressions
open System.Threading
open Xunit
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

let private stamp = "2026-11-28 21:05:09"

/// A log whose clock stands still, so that the expected text is exact.
let private logAt (path: string) (maxBytes: int64) : FileLog =
    FileLog(path, maxBytes, (fun () -> DateTime(2026, 11, 28, 21, 5, 9)))

[<Fact>]
let ``an entry is the local time, a space, the line and a CRLF`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    (logAt path 1000L).Write "Engine 1.0.0 started."
    Assert.Equal(stamp + " Engine 1.0.0 started.\r\n", File.ReadAllText path)

[<Fact>]
let ``the file has no byte order mark`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    (logAt path 1000L).Write "x"
    Assert.Equal(byte '2', (File.ReadAllBytes path).[0])

[<Fact>]
let ``the service's log stamps entries with the current local time`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let before = DateTime.Now
    FileLog(path).Write "now"
    let text = File.ReadAllText path
    Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} now\r\n$", text)

    let written =
        DateTime.ParseExact(text.Substring(0, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)

    Assert.InRange((written - before).TotalSeconds, -2.0, 30.0)

[<Fact>]
let ``entries are appended in the order they are written`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 1000L
    log.Write "one"
    log.Write "two"
    log.Write "three"
    Assert.Equal<string[]>([| stamp + " one"; stamp + " two"; stamp + " three" |], File.ReadAllLines path)

[<Fact>]
let ``a line break inside a line becomes a space, so that an entry stays on one line`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    (logAt path 1000L).Write "exit=1; first\r\n\r\nsecond\nthird"
    Assert.Equal<string[]>([| stamp + " exit=1; first second third" |], File.ReadAllLines path)

[<Fact>]
let ``above the size limit the file becomes the archive and a new file is started`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 100L
    let long = String('a', 80)
    // 19 + 1 + 80 + 2 = 102 bytes: above the limit of 100.
    log.Write long
    Assert.False(File.Exists(path + ".1"))
    log.Write "second"
    Assert.Equal(sprintf "%s %s\r\n" stamp long, File.ReadAllText(path + ".1"))
    Assert.Equal(stamp + " second\r\n", File.ReadAllText path)
    Assert.Equal(path + ".1", log.ArchivePath)

[<Fact>]
let ``a file exactly at the size limit is not rotated`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 102L
    log.Write(String('a', 80))
    Assert.Equal(102L, FileInfo(path).Length)
    log.Write "second"
    Assert.False(File.Exists(path + ".1"))
    Assert.Equal(2, (File.ReadAllLines path).Length)

[<Fact>]
let ``there is a single archive: a later rotation replaces it`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 30L
    log.Write "first entry, long enough"
    log.Write "second entry, long enough"
    log.Write "third entry, long enough"
    Assert.Equal(stamp + " second entry, long enough\r\n", File.ReadAllText(path + ".1"))
    Assert.Equal(stamp + " third entry, long enough\r\n", File.ReadAllText path)
    Assert.Equal<string[]>([| "service.log"; "service.log.1" |], Directory.GetFiles folder.Path |> Array.map Path.GetFileName |> Array.sort)

[<Fact>]
let ``the limit of the service's log is 1 MiB`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    Assert.Equal(1048576L, FileLog.DefaultMaxBytes)
    File.WriteAllBytes(path, Array.create 1048576 (byte 'x'))
    let log = FileLog path
    // Exactly 1 MiB: not above the limit.
    log.Write "appended"
    Assert.False(File.Exists(path + ".1"))
    Assert.True(FileInfo(path).Length > 1048576L)
    // Now it is above.
    log.Write "after the rotation"
    Assert.True(FileInfo(path + ".1").Length > 1048576L)
    Assert.Matches(@"^\S+ \S+ after the rotation\r\n$", File.ReadAllText path)

[<Fact>]
let ``writers on several threads lose no line and tear none`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let path = folder.File "service.log"
        let log = logAt path Int64.MaxValue
        let threads = 8
        let perThread = 250

        let workers =
            [ for thread in 1..threads ->
                  Thread(
                      ThreadStart(fun () ->
                          for line in 1..perThread do
                              log.Write(sprintf "writer %d line %d" thread line)),
                      IsBackground = true
                  ) ]

        for worker in workers do
            worker.Start()

        for worker in workers do
            Assert.True(worker.Join(TimeSpan.FromSeconds 50.0))

        let lines = File.ReadAllLines path
        Assert.Equal(threads * perThread, lines.Length)
        Assert.All(lines, (fun line -> Assert.Matches(@"^2026-11-28 21:05:09 writer \d line \d+$", line)))
        Assert.Equal(threads * perThread, (lines |> Array.distinct).Length))

[<Fact>]
let ``writers on several threads tear no line while the file rotates`` () =
    within 60.0 (fun () ->
        use folder = new TempFolder()
        let path = folder.File "service.log"
        let log = logAt path 2000L

        let workers =
            [ for thread in 1..6 ->
                  Thread(
                      ThreadStart(fun () ->
                          for line in 1..200 do
                              log.Write(sprintf "writer %d line %d" thread line)),
                      IsBackground = true
                  ) ]

        for worker in workers do
            worker.Start()

        for worker in workers do
            Assert.True(worker.Join(TimeSpan.FromSeconds 50.0))

        let lines = Array.append (File.ReadAllLines(path + ".1")) (File.ReadAllLines path)
        Assert.NotEmpty lines
        Assert.All(lines, (fun line -> Assert.Matches(@"^2026-11-28 21:05:09 writer \d line \d+$", line)))
        Assert.Equal(lines.Length, (lines |> Array.distinct).Length)
        // The last line written is in the current file.
        Assert.True(FileInfo(path).Length <= 2000L + 64L))

[<Fact>]
let ``writing does not throw when the folder does not exist, and does not create it`` () =
    use folder = new TempFolder()
    let missing = Path.Combine(folder.Path, "missing")
    let log = FileLog(Path.Combine(missing, "service.log"))
    log.Write "nobody will read this"
    log.Write "nor this"
    Assert.False(Directory.Exists missing)

[<Fact>]
let ``writing does not throw while the file is locked, and the lost lines are counted in the log afterwards`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 1000000L
    log.Write "before"

    (use locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)
     log.Write "lost 1"
     log.Write "lost 2"
     Assert.True(locked.Length > 0L))

    log.Write "after"

    Assert.Equal<string[]>(
        [| stamp + " before"
           stamp + " LOG: 2 line(s) before this one could not be written (IOException)."
           stamp + " after" |],
        File.ReadAllLines path
    )

    // The count starts again.
    log.Write "last"
    Assert.Equal(stamp + " last", (File.ReadAllLines path).[3])

[<Fact>]
let ``a rotation that fails does not cost the entry`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 30L
    log.Write "first entry, long enough"
    File.WriteAllText(path + ".1", "previous archive")

    (use locked = new FileStream(path + ".1", FileMode.Open, FileAccess.Read, FileShare.None)
     log.Write "written while the archive is locked"
     Assert.True(locked.Length > 0L))

    Assert.Equal("previous archive", File.ReadAllText(path + ".1"))

    Assert.Equal<string[]>(
        [| stamp + " first entry, long enough"; stamp + " written while the archive is locked" |],
        File.ReadAllLines path
    )

    // The rotation is tried again at the next entry.
    log.Write "next"
    Assert.Equal(2, (File.ReadAllLines(path + ".1")).Length)
    Assert.Equal<string[]>([| stamp + " next" |], File.ReadAllLines path)

[<Fact>]
let ``writing does not throw for a missing line, an unusable path or a clock that fails`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    (logAt path 1000L).Write null
    Assert.Equal(stamp + " \r\n", File.ReadAllText path)

    for unusable in [ null; ""; "   "; @"C:\this<is>not|a?path*\service.log"; folder.Path ] do
        FileLog(unusable).Write "nowhere"

    FileLog(folder.File "other.log", 1000L, (fun () -> failwith "no clock")).Write "x"
    Assert.False(File.Exists(folder.File "other.log"))

[<Fact>]
let ``a line never reaches another file than the log and its archive`` () =
    use folder = new TempFolder()
    let path = folder.File "service.log"
    let log = logAt path 10L

    for index in 1..20 do
        log.Write(sprintf "entry %d" index)

    let files = Directory.GetFiles folder.Path |> Array.map Path.GetFileName |> Array.sort
    Assert.Equal<string[]>([| "service.log"; "service.log.1" |], files)
    Assert.True(Regex.IsMatch(File.ReadAllText path, @"entry 20\r\n$"))
