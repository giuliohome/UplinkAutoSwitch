/// The pure ICS rules of DESIGN.md, section 6.3, branch by branch.
module UplinkAutoSwitch.Core.Tests.DecideTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Core.Tests.Support

/// What a decision amounts to, without its wording.
type private Outcome =
    | Wait
    | Settled
    | EnableOn of string
    | SwitchOff of IcsGoal

let private outcomeOf (decision: IcsDecision) : Outcome =
    match decision with
    | NoAction(_, true) -> Settled
    | NoAction(_, false) -> Wait
    | Enable(source, _) -> EnableOn source
    | Disable(goal, _) -> SwitchOff goal

let private off: IcsState = IcsState.off
let private cableShare: IcsState = IcsState.create [ usb ] [ power ]
let private wifiShare: IcsState = IcsState.create [ wifi ] [ power ]
let private publicOnly: IcsState = IcsState.create [ usb ] []
let private privateOnly: IcsState = IcsState.create [] [ power ]
let private twoPublics: IcsState = IcsState.create [ usb; wifi ] [ power ]

/// Everything ready for an activation on the cable: second router plugged for long, cable stable for long.
let private ready: IcsInputs =
    { Uplink = usb
      UplinkSeconds = 1000.0
      PrivateUp = true
      PrivateSeconds = 1000.0
      Ics = off
      Suspended = None
      WifiForeign = false
      CableDownSeconds = 0.0 }

/// The Wi-Fi as uplink after the cable has been away for long.
let private onWifiUplink: IcsInputs =
    { ready with
        Uplink = wifi
        CableDownSeconds = 1000.0 }

let private decide (inputs: IcsInputs) : Outcome =
    outcomeOf (Decide.ics settings inputs)

let private expect (cases: (string * IcsInputs * Outcome) list) : unit =
    for name, inputs, expected in cases do
        let actual = Decide.ics settings inputs

        Assert.True(
            (outcomeOf actual = expected),
            sprintf "%s: expected %A, got %A (%s)" name expected (outcomeOf actual) (IcsDecision.describe actual)
        )

// ---- rule 1: foreign network -----------------------------------------------------------------------

[<Fact>]
let ``rule 1 - a public Wi-Fi on a foreign network is revoked, whatever else is true`` () =
    let foreignShare = { onWifiUplink with Ics = wifiShare; WifiForeign = true }

    expect
        [ "plain", foreignShare, SwitchOff RevokeGoal
          "no uplink at all", { foreignShare with Uplink = ""; UplinkSeconds = -1.0 }, SwitchOff RevokeGoal
          "during a shutdown hold", { foreignShare with Suspended = Some "a shutdown hold" }, SwitchOff RevokeGoal
          "during manual off", { foreignShare with Suspended = Some "manual off" }, SwitchOff RevokeGoal
          "private side down for one second", { foreignShare with PrivateUp = false; PrivateSeconds = 1.0 }, SwitchOff RevokeGoal
          "private side just up", { foreignShare with PrivateSeconds = 0.0 }, SwitchOff RevokeGoal
          "cable back as uplink", { foreignShare with Uplink = usb; CableDownSeconds = 0.0 }, SwitchOff RevokeGoal
          "two public sides, one of them the Wi-Fi", { foreignShare with Ics = twoPublics }, SwitchOff RevokeGoal
          "Wi-Fi public without a private side", { foreignShare with Ics = IcsState.create [ wifi ] [] }, SwitchOff RevokeGoal ]

[<Fact>]
let ``rule 1 - a foreign Wi-Fi that is not the public side revokes nothing`` () =
    expect
        [ "ICS on the cable, in sync", { ready with Ics = cableShare; WifiForeign = true }, Settled
          "ICS off, second router connected, cable ready", { ready with WifiForeign = true }, EnableOn usb
          "ICS off, no uplink", { ready with Uplink = ""; UplinkSeconds = -1.0; WifiForeign = true }, Wait
          "ICS off during a suspension", { ready with Suspended = Some "manual off"; WifiForeign = true }, Settled
          "private side only", { ready with Ics = privateOnly; WifiForeign = true; Suspended = Some "a shutdown hold" }, SwitchOff EnforceGoal ]

[<Fact>]
let ``rule 1 - a Wi-Fi share is not revoked while the Wi-Fi is not seen on a foreign network`` () =
    // An empty SSID or a missing gateway is not "foreign": the engine passes WifiForeign = false.
    expect
        [ "Wi-Fi share in sync", { onWifiUplink with Ics = wifiShare }, Settled
          "Wi-Fi share, uplink lost (no gateway, or not associated)",
          { onWifiUplink with Ics = wifiShare; Uplink = ""; UplinkSeconds = -1.0 },
          Wait ]

// ---- rule 2: suspension ----------------------------------------------------------------------------

[<Fact>]
let ``rule 2 - during a suspension nothing is enabled and ICS that is on is switched off`` () =
    let held = { ready with Suspended = Some "a shutdown hold" }

    expect
        [ "ICS off, everything ready for an activation", held, Settled
          "ICS off, manual off", { ready with Suspended = Some "manual off" }, Settled
          "ICS off, private side down", { held with PrivateUp = false }, Settled
          "ICS on the cable", { held with Ics = cableShare }, SwitchOff EnforceGoal
          "ICS on the Wi-Fi at home", { held with Ics = wifiShare; Uplink = wifi }, SwitchOff EnforceGoal
          "public side only", { held with Ics = publicOnly }, SwitchOff EnforceGoal
          "private side only", { held with Ics = privateOnly }, SwitchOff EnforceGoal
          "two public sides", { held with Ics = twoPublics }, SwitchOff EnforceGoal
          "ICS on, private side down for one second", { held with Ics = cableShare; PrivateUp = false; PrivateSeconds = 1.0 }, SwitchOff EnforceGoal
          "ICS on, no uplink", { held with Ics = cableShare; Uplink = ""; UplinkSeconds = -1.0 }, SwitchOff EnforceGoal ]

// ---- rule 3: private side Up -----------------------------------------------------------------------

[<Fact>]
let ``rule 3 - ICS that already shares the current uplink to the private side is in sync`` () =
    expect
        [ "cable", { ready with Ics = cableShare }, Settled
          "Wi-Fi", { onWifiUplink with Ics = wifiShare }, Settled
          // In sync is checked first: the delays are for changes, not for what is already right.
          "cable, private side up for one second", { ready with Ics = cableShare; PrivateSeconds = 1.0 }, Settled
          "cable, uplink stable for one second", { ready with Ics = cableShare; UplinkSeconds = 1.0 }, Settled
          "Wi-Fi, cable away for one second only", { onWifiUplink with Ics = wifiShare; CableDownSeconds = 1.0 }, Settled ]

[<Fact>]
let ``rule 3 - no activation before the private side has been Up for EnableDelaySeconds`` () =
    expect
        [ "0 s", { ready with PrivateSeconds = 0.0 }, Wait
          "9.9 s", { ready with PrivateSeconds = 9.9 }, Wait
          "10 s", { ready with PrivateSeconds = 10.0 }, EnableOn usb
          "10 s, towards the Wi-Fi", { onWifiUplink with PrivateSeconds = 10.0 }, EnableOn wifi ]

[<Fact>]
let ``rule 3 - no activation before an uplink has had its gateway for EnableDelaySeconds`` () =
    expect
        [ "no uplink", { ready with Uplink = ""; UplinkSeconds = -1.0 }, Wait
          "no uplink, with stale seconds", { ready with Uplink = ""; UplinkSeconds = 500.0 }, Wait
          "0 s", { ready with UplinkSeconds = 0.0 }, Wait
          "9.9 s", { ready with UplinkSeconds = 9.9 }, Wait
          "10 s", { ready with UplinkSeconds = 10.0 }, EnableOn usb
          "Wi-Fi, 9.9 s", { onWifiUplink with UplinkSeconds = 9.9 }, Wait
          "Wi-Fi, 10 s", { onWifiUplink with UplinkSeconds = 10.0 }, EnableOn wifi ]

[<Fact>]
let ``rule 3 - ICS goes to the Wi-Fi only after the cable has been away for UplinkSwitchDelaySeconds`` () =
    expect
        [ "cable away 0 s", { onWifiUplink with CableDownSeconds = 0.0 }, Wait
          "cable away 12 s", { onWifiUplink with CableDownSeconds = 12.0 }, Wait
          "cable away 179.9 s", { onWifiUplink with CableDownSeconds = 179.9 }, Wait
          "cable away 180 s", { onWifiUplink with CableDownSeconds = 180.0 }, EnableOn wifi
          // The share is still on the cable that went away: it is moved, not left in place.
          "share still on the cable, away 179.9 s", { onWifiUplink with Ics = cableShare; CableDownSeconds = 179.9 }, Wait
          "share still on the cable, away 180 s", { onWifiUplink with Ics = cableShare; CableDownSeconds = 180.0 }, EnableOn wifi ]

[<Fact>]
let ``rule 3 - the threshold towards the Wi-Fi is UplinkSwitchDelaySeconds, not EnableDelaySeconds`` () =
    let custom =
        { settings with
            EnableDelaySeconds = 10.0
            UplinkSwitchDelaySeconds = 60.0 }

    let at (seconds: float) : Outcome =
        outcomeOf (Decide.ics custom { onWifiUplink with CableDownSeconds = seconds })

    Assert.Equal(Wait, at 10.0)
    Assert.Equal(Wait, at 59.9)
    Assert.Equal(EnableOn wifi, at 60.0)

    // And the other way round: a long EnableDelaySeconds holds back an early activation.
    let slow =
        { settings with
            EnableDelaySeconds = 40.0
            UplinkSwitchDelaySeconds = 20.0 }

    let slowAt (uplinkSeconds: float) (cableDown: float) : Outcome =
        outcomeOf (
            Decide.ics
                slow
                { onWifiUplink with
                    UplinkSeconds = uplinkSeconds
                    CableDownSeconds = cableDown }
        )

    Assert.Equal(Wait, slowAt 39.0 100.0)
    Assert.Equal(Wait, slowAt 100.0 19.0)
    Assert.Equal(EnableOn wifi, slowAt 40.0 20.0)

[<Fact>]
let ``rule 3 - ICS returns to the cable as soon as the cable is stable, with one activation, also from the Wi-Fi`` () =
    expect
        [ "share on the Wi-Fi, cable stable 9.9 s", { ready with Ics = wifiShare; UplinkSeconds = 9.9 }, Wait
          "share on the Wi-Fi, cable stable 10 s", { ready with Ics = wifiShare; UplinkSeconds = 10.0 }, EnableOn usb
          // No other wait towards the cable: how long it had been away does not matter.
          "ICS off, cable stable 10 s, was away for long", { ready with UplinkSeconds = 10.0; CableDownSeconds = 0.0 }, EnableOn usb ]

[<Fact>]
let ``rule 3 - partial and wrong states are repaired by an activation of the current uplink`` () =
    expect
        [ "public side only", { ready with Ics = publicOnly }, EnableOn usb
          "private side only", { ready with Ics = privateOnly }, EnableOn usb
          "two public sides", { ready with Ics = twoPublics }, EnableOn usb
          "two public sides, Wi-Fi uplink", { onWifiUplink with Ics = twoPublics }, EnableOn wifi
          "wrong private side", { ready with Ics = IcsState.create [ usb ] [ wifi ] }, EnableOn usb
          "two private sides", { ready with Ics = IcsState.create [ usb ] [ power; wifi ] }, EnableOn usb
          // The same delays apply to a repair.
          "public side only, private side just up", { ready with Ics = publicOnly; PrivateSeconds = 2.0 }, Wait
          "public side only, no uplink", { ready with Ics = publicOnly; Uplink = ""; UplinkSeconds = -1.0 }, Wait ]

// ---- rule 4: private side down ---------------------------------------------------------------------

[<Fact>]
let ``rule 4 - with the private side down and ICS off there is nothing to do`` () =
    let unplugged = { ready with PrivateUp = false }

    expect
        [ "down for long", unplugged, Settled
          "down for one second", { unplugged with PrivateSeconds = 1.0 }, Settled
          "no uplink", { unplugged with Uplink = ""; UplinkSeconds = -1.0 }, Settled ]

[<Fact>]
let ``rule 4 - ICS is switched off only after DisableDelaySeconds down and DisableUplinkDelaySeconds of stable uplink`` () =
    let unplugged = { ready with PrivateUp = false; Ics = cableShare }

    expect
        [ "down 0 s", { unplugged with PrivateSeconds = 0.0 }, Wait
          "down 180 s (a second router that reboots)", { unplugged with PrivateSeconds = 180.0 }, Wait
          "down 599.9 s", { unplugged with PrivateSeconds = 599.9 }, Wait
          "down 600 s", { unplugged with PrivateSeconds = 600.0 }, SwitchOff DisableGoal
          "down 600 s, no uplink", { unplugged with PrivateSeconds = 600.0; Uplink = ""; UplinkSeconds = -1.0 }, Wait
          "down 600 s, uplink stable 119.9 s", { unplugged with PrivateSeconds = 600.0; UplinkSeconds = 119.9 }, Wait
          "down 600 s, uplink stable 120 s", { unplugged with PrivateSeconds = 600.0; UplinkSeconds = 120.0 }, SwitchOff DisableGoal
          "down for long, share on the Wi-Fi at home", { unplugged with Ics = wifiShare; Uplink = wifi; CableDownSeconds = 500.0 }, SwitchOff DisableGoal
          "down for long, public side only", { unplugged with Ics = publicOnly }, SwitchOff DisableGoal
          "down for long, private side only", { unplugged with Ics = privateOnly }, SwitchOff DisableGoal
          "down for long, two public sides", { unplugged with Ics = twoPublics }, SwitchOff DisableGoal ]

// ---- the decision as a value -----------------------------------------------------------------------

[<Fact>]
let ``only a decision that wants nothing and found the wanted state counts as settled`` () =
    Assert.True(IcsDecision.isSettled (Decide.ics settings { ready with Ics = cableShare }))
    Assert.True(IcsDecision.isSettled (Decide.ics settings { ready with Suspended = Some "manual off" }))
    Assert.True(IcsDecision.isSettled (Decide.ics settings { ready with PrivateUp = false }))
    Assert.False(IcsDecision.isSettled (Decide.ics settings { ready with PrivateSeconds = 1.0 }))
    Assert.False(IcsDecision.isSettled (Decide.ics settings ready))
    Assert.False(IcsDecision.isSettled (Decide.ics settings { ready with PrivateUp = false; Ics = cableShare }))
    Assert.Equal(Settled, decide { ready with Ics = cableShare })

[<Fact>]
let ``goals have the names of section 6_5 and only activations are limited in number`` () =
    Assert.Equal("Enable:Ethernet_Uplink", IcsGoal.name (EnableGoal usb))
    Assert.Equal("Enable:Wi-Fi 9", IcsGoal.name (EnableGoal wifi))
    Assert.Equal("Disable", IcsGoal.name DisableGoal)
    Assert.Equal("Revoke", IcsGoal.name RevokeGoal)
    Assert.Equal("Release", IcsGoal.name ReleaseGoal)
    Assert.Equal("Repair", IcsGoal.name RepairGoal)
    Assert.Equal("Enforce", IcsGoal.name EnforceGoal)

    Assert.True(IcsGoal.isActivation (EnableGoal usb))

    for goal in [ DisableGoal; RevokeGoal; ReleaseGoal; RepairGoal; EnforceGoal ] do
        Assert.False(IcsGoal.isActivation goal, IcsGoal.name goal)
