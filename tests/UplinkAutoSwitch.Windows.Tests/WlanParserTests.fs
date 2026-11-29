module UplinkAutoSwitch.Windows.Tests.WlanParserTests

open System
open System.IO
open Xunit
open UplinkAutoSwitch.Windows

let private text (newline: string) (lines: string list) : string =
    String.Join(newline, lines) + newline

/// "netsh wlan show interfaces" with the Wi-Fi connected: the sample used by the probe.
let private connected: string list =
    [ "There is 1 interface on the system:"
      ""
      "    Name                   : Wi-Fi 9"
      "    Description            : Contoso Wi-Fi 6 Wireless LAN Card"
      "    GUID                   : ebe0bb82-a431-4b3a-b27b-2b34a444b50c"
      "    Physical address       : aa:bb:cc:dd:ee:ff"
      "    Interface type         : Primary"
      "    State                  : connected"
      "    SSID                   : HomeNet-0042"
      "    AP BSSID               : 11:22:33:44:55:66"
      "    Band                   : 5 GHz" ]

/// The whole block Windows 11 prints for a connected interface.
let private connectedInFull: string list =
    [ "There is 1 interface on the system:"
      ""
      "    Name                   : Wi-Fi 9"
      "    Description            : Contoso Wi-Fi 6/6E Wireless LAN Card"
      "    GUID                   : ebe0bb82-a431-4b3a-b27b-2b34a444b50c"
      "    Physical address       : aa:bb:cc:dd:ee:ff"
      "    Interface type         : Primary"
      "    State                  : connected"
      "    SSID                   : HomeNet-0042"
      "    AP BSSID               : 11:22:33:44:55:66"
      "    Band                   : 5 GHz"
      "    Channel                : 36"
      "    Network type           : Infrastructure"
      "    Radio type             : 802.11ax"
      "    Authentication         : WPA2-Personal"
      "    Cipher                 : CCMP"
      "    Connection mode        : Profile"
      "    Receive rate (Mbps)    : 1201"
      "    Transmit rate (Mbps)   : 1201"
      "    Signal                 : 86%"
      "    Profile                : SomeOtherProfileName"
      ""
      "    Hosted network status  : Not available"
      "" ]

let private disconnected: string list =
    [ "There is 1 interface on the system:"
      ""
      "    Name                   : Wi-Fi 9"
      "    Description            : Contoso Wi-Fi 6/6E Wireless LAN Card"
      "    GUID                   : ebe0bb82-a431-4b3a-b27b-2b34a444b50c"
      "    Physical address       : aa:bb:cc:dd:ee:ff"
      "    Interface type         : Primary"
      "    State                  : disconnected"
      "    Radio status           : Hardware On"
      "                             Software On"
      ""
      "    Hosted network status  : Not available"
      "" ]

let private three: string list =
    [ "There are 3 interfaces on the system:"
      ""
      "    Name                   : Wi-Fi"
      "    State                  : connected"
      "    SSID                   : OtherNet"
      "    AP BSSID               : 00:00:00:00:00:01"
      ""
      "    Name                   : Wi-Fi 9"
      "    State                  : connected"
      "    SSID                   : HomeNet-0042"
      "    AP BSSID               : 11:22:33:44:55:66"
      ""
      "    Name                   : Wi-Fi 90"
      "    State                  : connected"
      "    SSID                   : ThirdNet"
      "    AP BSSID               : 00:00:00:00:00:03" ]

[<Fact>]
let ``the sample output with CRLF line ends gives the SSID`` () =
    Assert.Equal("HomeNet-0042", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" connected))

[<Fact>]
let ``the sample output with LF line ends gives the SSID`` () =
    Assert.Equal("HomeNet-0042", Wlan.parseSsid "Wi-Fi 9" (text "\n" connected))

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``the full block of a connected interface gives the SSID, not the profile`` (newline: string) =
    Assert.Equal("HomeNet-0042", Wlan.parseSsid "Wi-Fi 9" (text newline connectedInFull))

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``an empty SSID line gives an empty SSID, never the text of the following line`` (newline: string) =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    State                  : connected"
          "    SSID                   : "
          "    AP BSSID               : 11:22:33:44:55:66"
          "    Band                   : 5 GHz" ]

    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text newline lines))

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``an SSID line that ends right after the colon gives an empty SSID`` (newline: string) =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    SSID                   :"
          "    AP BSSID               : 11:22:33:44:55:66" ]

    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text newline lines))

[<Fact>]
let ``BSSID lines before the SSID line are not taken for it`` () =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    BSSID                  : 22:22:22:22:22:22"
          "    AP BSSID               : 11:22:33:44:55:66"
          "    SSID                   : HomeNet-0042" ]

    Assert.Equal("HomeNet-0042", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Fact>]
let ``BSSID lines after the SSID line do not change it`` () =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    SSID                   : HomeNet-0042"
          "    BSSID                  : 22:22:22:22:22:22"
          "    AP BSSID               : 11:22:33:44:55:66" ]

    Assert.Equal("HomeNet-0042", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``a block with BSSID lines only has no SSID`` (newline: string) =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    State                  : connected"
          "    AP BSSID               : 11:22:33:44:55:66"
          "    BSSID                  : 11:22:33:44:55:66" ]

    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text newline lines))

[<Theory>]
[<InlineData("Wi-Fi", "OtherNet")>]
[<InlineData("Wi-Fi 9", "HomeNet-0042")>]
[<InlineData("Wi-Fi 90", "ThirdNet")>]
[<InlineData("Wi-Fi 3", "")>]
[<InlineData("Wi", "")>]
[<InlineData("Fi 2", "")>]
let ``with several interfaces only the block of the one asked for is read`` (interfaceName: string, expected: string) =
    Assert.Equal(expected, Wlan.parseSsid interfaceName (text "\r\n" three))
    Assert.Equal(expected, Wlan.parseSsid interfaceName (text "\n" three))

[<Fact>]
let ``no wireless interface on the system is no SSID`` () =
    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" "There is no wireless interface on the system.\r\n")
    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" "There is no wireless interface on the system.\n")

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``a disconnected interface has no SSID`` (newline: string) =
    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text newline disconnected))

[<Theory>]
[<InlineData("\r\n")>]
[<InlineData("\n")>]
let ``the SSID of the next interface is not given to a disconnected one`` (newline: string) =
    let lines =
        [ "There are 2 interfaces on the system:"
          ""
          "    Name                   : Wi-Fi 9"
          "    State                  : disconnected"
          "    Radio status           : Hardware On"
          "                             Software On"
          ""
          "    Name                   : Wi-Fi 3"
          "    State                  : connected"
          "    SSID                   : ThirdNet"
          "    AP BSSID               : 00:00:00:00:00:03" ]

    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text newline lines))
    Assert.Equal("ThirdNet", Wlan.parseSsid "Wi-Fi 3" (text newline lines))

[<Fact>]
let ``spaces inside the SSID are kept and blanks around it are dropped`` () =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    SSID                   :   My Home Net \t "
          "    AP BSSID               : 11:22:33:44:55:66" ]

    Assert.Equal("My Home Net", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))
    Assert.Equal("My Home Net", Wlan.parseSsid "Wi-Fi 9" (text "\n" lines))

[<Fact>]
let ``a colon inside the SSID belongs to it`` () =
    let lines = [ "    Name                   : Wi-Fi 9"; "    SSID                   : cafe: wifi" ]
    Assert.Equal("cafe: wifi", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Fact>]
let ``the SSID is returned with its own case: the engine compares it exactly`` () =
    let lines = [ "    Name                   : Wi-Fi 9"; "    SSID                   : homenet-0042" ]
    Assert.Equal("homenet-0042", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Fact>]
let ``only a line that begins with SSID is the SSID line`` () =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    SSID name              : not this"
          "    Profile                : not this either"
          "    Description            : SSID : nor this" ]

    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Fact>]
let ``the first SSID line of the block is the one that counts`` () =
    let lines =
        [ "    Name                   : Wi-Fi 9"
          "    SSID                   : first"
          "    SSID                   : HomeNet-0042" ]

    Assert.Equal("first", Wlan.parseSsid "Wi-Fi 9" (text "\r\n" lines))

[<Fact>]
let ``the interface name is compared ignoring case, as Windows does for connection names`` () =
    Assert.Equal("HomeNet-0042", Wlan.parseSsid "wi-fi 9" (text "\r\n" connected))
    Assert.Equal("HomeNet-0042", Wlan.parseSsid "WI-FI 9" (text "\n" connected))

[<Fact>]
let ``characters that mean something in a pattern are plain text in an interface name`` () =
    let lines =
        [ "    Name                   : Wi-Fi (2)"
          "    SSID                   : Bracketed"
          ""
          "    Name                   : WiXFi 2"
          "    SSID                   : Wrong" ]

    Assert.Equal("Bracketed", Wlan.parseSsid "Wi-Fi (2)" (text "\r\n" lines))
    Assert.Equal("", Wlan.parseSsid "Wi.Fi 2" (text "\r\n" lines))
    Assert.Equal("", Wlan.parseSsid ".*" (text "\r\n" lines))

[<Fact>]
let ``no text or no interface name is no SSID`` () =
    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" "")
    Assert.Equal("", Wlan.parseSsid "Wi-Fi 9" null)
    Assert.Equal("", Wlan.parseSsid "" (text "\r\n" connected))
    Assert.Equal("", Wlan.parseSsid null (text "\r\n" connected))

[<Fact>]
let ``the text for the log after a connection request is the exit code and the trimmed output`` () =
    let result =
        { ExitCode = Some 0
          Output = "Connection request was completed successfully.\r\n\r\n"
          TimedOut = false
          Error = ""
          ProcessId = 1234 }

    Assert.Equal("exit=0; Connection request was completed successfully.", Wlan.connectText result)

    let missing =
        { result with
            ExitCode = Some 1
            Output = "There is no profile \"HomeNet-0042\" assigned to the specified interface.\r\n" }

    Assert.Equal(
        "exit=1; There is no profile \"HomeNet-0042\" assigned to the specified interface.",
        Wlan.connectText missing
    )

[<Fact>]
let ``a connection request that was killed or could not be run says so instead of an exit code`` () =
    let killed =
        { ExitCode = None
          Output = "partial\r\n"
          TimedOut = true
          Error = ""
          ProcessId = 1234 }

    Assert.Equal("exit=none (killed at the time limit); partial", Wlan.connectText killed)

    let notStarted =
        { ExitCode = None
          Output = ""
          TimedOut = false
          Error = "Win32Exception 0x80004005: The system cannot find the file specified."
          ProcessId = 0 }

    Assert.Equal(
        "exit=none (not run); Win32Exception 0x80004005: The system cannot find the file specified.",
        Wlan.connectText notStarted
    )

[<Fact>]
let ``netsh is taken from the system folder of Windows, by full path`` () =
    let path = Wlan.netshPath ()
    Assert.True(Path.IsPathFullyQualified path)
    Assert.Equal(Environment.SystemDirectory, Path.GetDirectoryName path)
    Assert.Equal("netsh.exe", Path.GetFileName path)
    Assert.True(File.Exists path)
