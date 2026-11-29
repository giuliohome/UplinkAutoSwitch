/// The count of changes per goal within AttemptWindowSeconds (DESIGN.md, section 6.5).
module UplinkAutoSwitch.Core.Tests.AttemptsTests

open Xunit
open UplinkAutoSwitch
open UplinkAutoSwitch.Core.Tests.Support

let private goal: string = IcsGoal.name (EnableGoal usb)
let private other: string = IcsGoal.name (EnableGoal wifi)

let private recordAt (times: float list) (name: string) (attempts: Attempts.T) : Attempts.T =
    times |> List.fold (fun known at -> Attempts.record settings at name known) attempts

[<Fact>]
let ``nothing recorded: no attempt counted and the next one is allowed`` () =
    Assert.Equal(0, Attempts.count settings 1000.0 goal Attempts.empty)
    Assert.True(Attempts.allowed settings 1000.0 goal Attempts.empty)

[<Fact>]
let ``the defaults allow three attempts in six hundred seconds`` () =
    Assert.Equal(3, settings.MaxAttempts)
    Assert.Equal(600.0, settings.AttemptWindowSeconds)

[<Fact>]
let ``attempts are counted up to MaxAttempts and then no further one is allowed`` () =
    let one = recordAt [ 1000.0 ] goal Attempts.empty
    let two = recordAt [ 1060.0 ] goal one
    let three = recordAt [ 1120.0 ] goal two

    Assert.Equal(1, Attempts.count settings 1000.0 goal one)
    Assert.True(Attempts.allowed settings 1000.0 goal one)
    Assert.Equal(2, Attempts.count settings 1060.0 goal two)
    Assert.True(Attempts.allowed settings 1060.0 goal two)
    Assert.Equal(3, Attempts.count settings 1120.0 goal three)
    Assert.False(Attempts.allowed settings 1120.0 goal three)

[<Fact>]
let ``an attempt leaves the window exactly AttemptWindowSeconds after it was made`` () =
    let three = recordAt [ 1000.0; 1060.0; 1120.0 ] goal Attempts.empty

    // Still three one instant before the first one is 600 s old.
    Assert.Equal(3, Attempts.count settings 1599.9 goal three)
    Assert.False(Attempts.allowed settings 1599.9 goal three)

    // At 600 s the first one no longer counts.
    Assert.Equal(2, Attempts.count settings 1600.0 goal three)
    Assert.True(Attempts.allowed settings 1600.0 goal three)

    Assert.Equal(1, Attempts.count settings 1660.0 goal three)
    Assert.Equal(0, Attempts.count settings 1720.0 goal three)
    Assert.Equal(0, Attempts.count settings 99999.0 goal three)

[<Fact>]
let ``every goal has its own count`` () =
    let attempts =
        Attempts.empty
        |> recordAt [ 1000.0; 1010.0; 1020.0 ] goal
        |> recordAt [ 1005.0 ] other
        |> recordAt [ 1007.0 ] (IcsGoal.name RevokeGoal)

    Assert.Equal(3, Attempts.count settings 1020.0 goal attempts)
    Assert.False(Attempts.allowed settings 1020.0 goal attempts)
    Assert.Equal(1, Attempts.count settings 1020.0 other attempts)
    Assert.True(Attempts.allowed settings 1020.0 other attempts)
    Assert.Equal(1, Attempts.count settings 1020.0 (IcsGoal.name RevokeGoal) attempts)
    Assert.Equal(0, Attempts.count settings 1020.0 (IcsGoal.name EnforceGoal) attempts)

[<Fact>]
let ``recording drops what has left the window, so the memory does not grow`` () =
    // One attempt a minute for a whole day.
    let times = [ for minute in 0..1439 -> 1000.0 + 60.0 * float minute ]
    let attempts = recordAt times goal Attempts.empty
    let kept = Map.find goal attempts

    // 600 s at one per minute: the last ten.
    Assert.Equal(10, kept.Length)
    Assert.True(kept |> List.forall (fun at -> List.last times - at < settings.AttemptWindowSeconds))
    Assert.Equal(10, Attempts.count settings (List.last times) goal attempts)

[<Fact>]
let ``the window and the limit come from the settings`` () =
    let strict =
        { settings with
            MaxAttempts = 1
            AttemptWindowSeconds = 50.0 }

    let one = Attempts.record strict 1000.0 goal Attempts.empty
    Assert.False(Attempts.allowed strict 1000.0 goal one)
    Assert.False(Attempts.allowed strict 1049.9 goal one)
    Assert.True(Attempts.allowed strict 1050.0 goal one)

    let generous = { settings with MaxAttempts = 5 }
    let four = recordAt [ 1.0; 2.0; 3.0; 4.0 ] goal Attempts.empty
    Assert.True(Attempts.allowed generous 4.0 goal four)
    Assert.False(Attempts.allowed settings 4.0 goal four)

[<Fact>]
let ``recording changes nothing in the value it was given`` () =
    let before = recordAt [ 1000.0 ] goal Attempts.empty
    let after = Attempts.record settings 1001.0 goal before
    Assert.Equal(1, Attempts.count settings 1001.0 goal before)
    Assert.Equal(2, Attempts.count settings 1001.0 goal after)
