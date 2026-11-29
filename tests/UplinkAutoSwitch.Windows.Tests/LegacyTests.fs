module UplinkAutoSwitch.Windows.Tests.LegacyTests

open System
open System.IO
open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows
open UplinkAutoSwitch.Windows.Tests.Support

let private now = DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc)

/// A file that was last written the given number of seconds before now.
let private writtenAgo (folder: TempFolder) (secondsAgo: float) : string =
    let path = folder.File "AutoWiFi.log"
    File.WriteAllText(path, "2026-11-28 21:00:00 STATE: Ethernet Up; Wi-Fi disabled (PnP 22).\r\n")
    File.SetLastWriteTimeUtc(path, now.AddSeconds(-secondsAgo))
    path

[<Theory>]
[<InlineData(0.0, true)>]
[<InlineData(2.0, true)>]
[<InlineData(61.0, true)>]
[<InlineData(149.0, true)>]
[<InlineData(150.0, false)>]
[<InlineData(151.0, false)>]
[<InlineData(3600.0, false)>]
[<InlineData(86400.0, false)>]
let ``a log written less than the heartbeat ago means the controller is alive`` (secondsAgo: float, expected: bool) =
    use folder = new TempFolder()
    let path = writtenAgo folder secondsAgo
    Assert.Equal(expected, Legacy.controllerActive path 150.0 now)
    Assert.Equal(expected, Legacy.isRecent 150.0 now (now.AddSeconds(-secondsAgo)))

[<Theory>]
[<InlineData(-1.0, true)>]
[<InlineData(-149.0, true)>]
[<InlineData(-150.0, false)>]
[<InlineData(-3600.0, false)>]
let ``a time of writing in the future counts only within the heartbeat`` (secondsAgo: float, expected: bool) =
    // The system clock was set back after the log was written.
    use folder = new TempFolder()
    let path = writtenAgo folder secondsAgo
    Assert.Equal(expected, Legacy.controllerActive path 150.0 now)

[<Fact>]
let ``the heartbeat of the settings is what decides`` () =
    use folder = new TempFolder()
    let path = writtenAgo folder 100.0
    Assert.True(Legacy.controllerActive path Settings.defaults.LegacyHeartbeatSeconds now)
    Assert.False(Legacy.controllerActive path 60.0 now)
    Assert.Equal(150.0, Settings.defaults.LegacyHeartbeatSeconds)

[<Fact>]
let ``a log that does not exist means the controller is not running`` () =
    use folder = new TempFolder()
    Assert.False(Legacy.controllerActive (folder.File "AutoWiFi.log") 150.0 now)
    Assert.False(Legacy.controllerActive (Path.Combine(folder.Path, "missing", "AutoWiFi.log")) 150.0 now)

[<Fact>]
let ``a folder in the place of the log is not a log`` () =
    use folder = new TempFolder()
    Directory.SetLastWriteTimeUtc(folder.Path, now)
    Assert.False(Legacy.controllerActive folder.Path 150.0 now)

[<Theory>]
[<InlineData(null)>]
[<InlineData("")>]
[<InlineData("   ")>]
[<InlineData("C:\\this<is>not|a?path*\\AutoWiFi.log")>]
[<InlineData("\\\\?\\")>]
let ``a path that cannot be a file gives false and never an exception`` (path: string) =
    Assert.False(Legacy.controllerActive path 150.0 now)

[<Fact>]
let ``the log is only looked at, never changed`` () =
    use folder = new TempFolder()
    let path = writtenAgo folder 10.0
    let before = File.ReadAllBytes path
    Assert.True(Legacy.controllerActive path 150.0 now)
    Assert.Equal<byte[]>(before, File.ReadAllBytes path)
    Assert.Equal(now.AddSeconds -10.0, File.GetLastWriteTimeUtc path)
