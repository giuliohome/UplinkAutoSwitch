/// The settings every test uses. What describes one PC (its three connections, its home
/// network, its Wi-Fi device) has no built-in value, so the tests name an invented PC: no test
/// depends on the computer it runs on, and nothing here is the name of a real connection,
/// network or device.
///
/// This file is compiled into UplinkAutoSwitch.Testing and linked into the test projects that
/// do not reference it.
module UplinkAutoSwitch.TestSettings

open UplinkAutoSwitch

/// The wired uplink.
[<Literal>]
let UsbAdapter = "Ethernet_Uplink"

/// The Wi-Fi uplink, kept as a reserve.
[<Literal>]
let WifiAdapter = "Wi-Fi 9"

/// The private side of Internet Connection Sharing, towards the second router.
[<Literal>]
let PrivateAdapter = "Ethernet_Private"

[<Literal>]
let HomeSsid = "HomeNet-0042"

[<Literal>]
let WifiDeviceInstanceId = @"PCI\VEN_1234&DEV_5678&SUBSYS_56781234&REV_00\4&1A2B3C4D&0&00E0"

/// The built-in values, plus the invented PC.
let settings: Settings =
    { Settings.defaults with
        UsbAdapter = UsbAdapter
        WifiAdapter = WifiAdapter
        PrivateAdapter = PrivateAdapter
        HomeSsid = HomeSsid
        WifiDeviceInstanceId = WifiDeviceInstanceId }
