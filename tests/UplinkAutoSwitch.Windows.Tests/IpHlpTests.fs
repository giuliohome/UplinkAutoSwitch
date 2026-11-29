module UplinkAutoSwitch.Windows.Tests.IpHlpTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Windows

let private status (operational: int) (administrative: int) (flags: int) : IfStatus =
    { Operational = operational
      Administrative = administrative
      Flags = byte flags }

// The first three rows are what the probe measured on the PC, with the Status that
// Get-NetAdapter showed for the same adapter at the same time.

[<Fact>]
let ``operational 1 is Up - Ethernet_Uplink with the cable in`` () =
    Assert.Equal(Up, IpHlp.classify (status 1 1 0x05))

[<Fact>]
let ``operational 2 with administrative 2 is AdminDisabled - Wi-Fi 9 with the device disabled`` () =
    Assert.Equal(AdminDisabled, IpHlp.classify (status 2 2 0x05))

[<Fact>]
let ``operational 2 with administrative 1 is Disconnected - Ethernet_Private without a cable`` () =
    Assert.Equal(Disconnected, IpHlp.classify (status 2 1 0x15))

[<Theory>]
[<InlineData(6, 2, 0x01)>] // the phantom "Wi-Fi" of the PC, Teredo, 6to4: 'Not Present'
[<InlineData(6, 1, 0x00)>]
[<InlineData(6, 3, 0xFF)>]
let ``operational 6, Not Present, is Absent whatever the rest`` (operational: int, administrative: int, flags: int) =
    Assert.Equal(Absent, IpHlp.classify (status operational administrative flags))

[<Theory>]
[<InlineData(1, 2, 0x05)>]
[<InlineData(1, 1, 0x00)>]
[<InlineData(1, 1, 0x15)>]
let ``operational 1 is Up whatever the rest`` (operational: int, administrative: int, flags: int) =
    Assert.Equal(Up, IpHlp.classify (status operational administrative flags))

[<Theory>]
[<InlineData(2, 1, 0x05)>] // down with no reason given: Get-NetAdapter shows an empty Status
[<InlineData(2, 1, 0x0D)>] // 'Not Authenticated'
[<InlineData(2, 1, 0x55)>] // 'Disconnected, Low Power State'
[<InlineData(2, 3, 0x05)>] // administratively 'testing'
[<InlineData(3, 1, 0x05)>] // 'Testing'
[<InlineData(4, 1, 0x05)>] // 'Unknown'
[<InlineData(5, 1, 0x05)>] // 'Dormant'
[<InlineData(7, 1, 0x05)>] // 'Lower Layer Down'
[<InlineData(7, 2, 0x05)>]
[<InlineData(0, 0, 0x00)>]
let ``anything else is Disconnected - the flags only say why an interface is down`` (operational: int, administrative: int, flags: int) =
    Assert.Equal(Disconnected, IpHlp.classify (status operational administrative flags))

[<Fact>]
let ``administrative 2 alone is not AdminDisabled - only together with operational 2`` () =
    Assert.Equal(Disconnected, IpHlp.classify (status 5 2 0x05))
    Assert.Equal(Absent, IpHlp.classify (status 6 2 0x05))
    Assert.Equal(Up, IpHlp.classify (status 1 2 0x05))

[<Fact>]
let ``the words in the log are those of Get-NetAdapter for the measured cases`` () =
    Assert.Equal("Up", AdapterState.text (IpHlp.classify (status 1 1 0x05)))
    Assert.Equal("Disabled", AdapterState.text (IpHlp.classify (status 2 2 0x05)))
    Assert.Equal("Disconnected", AdapterState.text (IpHlp.classify (status 2 1 0x15)))
    Assert.Equal("Not Present", AdapterState.text (IpHlp.classify (status 6 2 0x01)))

[<Fact>]
let ``no name is no interface, without asking Windows`` () =
    // Windows would convert an empty alias to the identifier of some filter interface.
    Assert.Equal(Ok None, IpHlp.read "")
    Assert.Equal(Ok None, IpHlp.read null)
    Assert.Equal(Ok Absent, IpHlp.adapterState "")
    Assert.Equal(Ok Absent, IpHlp.adapterState null)
