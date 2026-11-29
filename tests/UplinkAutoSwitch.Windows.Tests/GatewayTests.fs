module UplinkAutoSwitch.Windows.Tests.GatewayTests

open System.Net
open Xunit
open UplinkAutoSwitch.Windows

[<Fact>]
let ``an IPv4 gateway counts`` () =
    Assert.True(Gateway.hasUsableIPv4 [ IPAddress.Parse "192.0.2.1" ])

[<Fact>]
let ``no gateway at all does not count`` () =
    Assert.False(Gateway.hasUsableIPv4 [])

[<Fact>]
let ``the all-zero gateway does not count`` () =
    Assert.False(Gateway.hasUsableIPv4 [ IPAddress.Any ])
    Assert.False(Gateway.hasUsableIPv4 [ IPAddress.Parse "0.0.0.0" ])

[<Fact>]
let ``an IPv6 gateway alone does not count`` () =
    Assert.False(Gateway.hasUsableIPv4 [ IPAddress.Parse "fe80::1"; IPAddress.IPv6Any ])

[<Fact>]
let ``one usable IPv4 gateway among others is enough`` () =
    Assert.True(Gateway.hasUsableIPv4 [ IPAddress.Parse "fe80::1"; IPAddress.Any; IPAddress.Parse "198.51.100.1" ])

[<Fact>]
let ``a missing address is ignored`` () =
    Assert.False(Gateway.hasUsableIPv4 [ null ])

[<Fact>]
let ``no name has no gateway, without asking Windows`` () =
    Assert.False(Gateway.hasIPv4Gateway "")
    Assert.False(Gateway.hasIPv4Gateway null)
