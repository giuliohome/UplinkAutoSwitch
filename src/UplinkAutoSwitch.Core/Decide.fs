namespace UplinkAutoSwitch

/// Why the engine wants to change ICS. Attempts are counted per goal (DESIGN.md, section 6.5).
type IcsGoal =
    | EnableGoal of source: string
    /// The private side has been down long enough.
    | DisableGoal
    /// The public side is a Wi-Fi on a foreign network.
    | RevokeGoal
    /// The Wi-Fi device is about to be disabled.
    | ReleaseGoal
    /// ICS was left enabled across a boot.
    | RepairGoal
    /// ICS is on during a suspension.
    | EnforceGoal

module IcsGoal =
    let name (goal: IcsGoal) =
        match goal with
        | EnableGoal source -> "Enable:" + source
        | DisableGoal -> "Disable"
        | RevokeGoal -> "Revoke"
        | ReleaseGoal -> "Release"
        | RepairGoal -> "Repair"
        | EnforceGoal -> "Enforce"

    /// Activations are the changes that can loop (an activation that does not last restarts the
    /// private adapter every time): only they are limited in number.
    let isActivation (goal: IcsGoal) =
        match goal with
        | EnableGoal _ -> true
        | DisableGoal
        | RevokeGoal
        | ReleaseGoal
        | RepairGoal
        | EnforceGoal -> false

type IcsDecision =
    /// settled: the current state is the wanted one.
    | NoAction of reason: string * settled: bool
    | Enable of source: string * reason: string
    | Disable of goal: IcsGoal * reason: string

module IcsDecision =
    let describe (decision: IcsDecision) =
        match decision with
        | NoAction(reason, _) -> "None: " + reason
        | Enable(_, reason) -> "Enable: " + reason
        | Disable(goal, reason) -> sprintf "Disable (%s): %s" (IcsGoal.name goal) reason

    let isSettled (decision: IcsDecision) =
        match decision with
        | NoAction(_, settled) -> settled
        | Enable _
        | Disable _ -> false

type IcsInputs =
    { /// Home uplink that currently has a gateway; "" when there is none.
      Uplink: string
      /// How long that uplink has been stable; negative when there is none.
      UplinkSeconds: float
      PrivateUp: bool
      /// How long the private side has been in its current state.
      PrivateSeconds: float
      Ics: IcsState
      /// Some reason while ICS must stay off: a shutdown hold or a manual "ics off".
      Suspended: string option
      /// The Wi-Fi is up on an observed SSID that is not the home one.
      WifiForeign: bool
      /// Seconds since the link of the cable was last seen Up; 0 while it is Up.
      CableDownSeconds: float }

module Decide =
    /// The ICS rules, without side effects. DESIGN.md, section 6.3.
    let ics (settings: Settings) (inputs: IcsInputs) : IcsDecision =
        let ics = inputs.Ics
        let privateName = settings.PrivateAdapter

        if inputs.WifiForeign && List.contains settings.WifiAdapter ics.Public then
            // Sharing the second router's own Wi-Fi back to it would loop. Allowed during a suspension too.
            Disable(RevokeGoal, sprintf "public side %s is on a foreign Wi-Fi network" settings.WifiAdapter)
        else
            match inputs.Suspended with
            | Some reason ->
                if IcsState.isOn ics then
                    Disable(EnforceGoal, sprintf "ICS is on during %s" reason)
                else
                    NoAction(sprintf "ICS off, %s" reason, true)
            | None ->
                if inputs.PrivateUp then
                    if inputs.Uplink <> "" && IcsState.isExactly inputs.Uplink privateName ics then
                        NoAction(sprintf "in sync (%s -> %s)" inputs.Uplink privateName, true)
                    elif inputs.PrivateSeconds < settings.EnableDelaySeconds then
                        NoAction(sprintf "waiting: %s Up for less than %g s" privateName settings.EnableDelaySeconds, false)
                    elif inputs.Uplink = "" || inputs.UplinkSeconds < settings.EnableDelaySeconds then
                        NoAction(
                            sprintf "waiting: no uplink with gateway for %g s" settings.EnableDelaySeconds,
                            false
                        )
                    elif
                        inputs.Uplink <> settings.UsbAdapter
                        && inputs.CableDownSeconds < settings.UplinkSwitchDelaySeconds
                    then
                        // The cable drops in bursts of a few seconds: ICS goes to the reserve uplink
                        // only when the cable has really been away for a while, and it goes back to
                        // the cable as soon as the cable is stable.
                        NoAction(
                            sprintf
                                "waiting: %s down for less than %g s before sharing %s"
                                settings.UsbAdapter
                                settings.UplinkSwitchDelaySeconds
                                inputs.Uplink,
                            false
                        )
                    else
                        Enable(inputs.Uplink, sprintf "%s Up, uplink %s stable" privateName inputs.Uplink)
                elif not (IcsState.isOn ics) then
                    NoAction(sprintf "ICS off, %s down" privateName, true)
                elif inputs.PrivateSeconds < settings.DisableDelaySeconds then
                    NoAction(sprintf "waiting: %s down for less than %g s" privateName settings.DisableDelaySeconds, false)
                elif inputs.UplinkSeconds < settings.DisableUplinkDelaySeconds then
                    NoAction(sprintf "waiting: uplink not stable for %g s" settings.DisableUplinkDelaySeconds, false)
                else
                    Disable(
                        DisableGoal,
                        sprintf
                            "%s down for %g s, uplink stable for %g s"
                            privateName
                            settings.DisableDelaySeconds
                            settings.DisableUplinkDelaySeconds
                    )

/// What the probes say about one uplink (DESIGN.md, section 6.8).
type ProbeVerdict =
    /// Not enough probes yet.
    | NoVerdict
    | Passing
    | Failing

module ProbeVerdict =
    let text (verdict: ProbeVerdict) =
        match verdict with
        | NoVerdict -> "unknown"
        | Passing -> "passing"
        | Failing -> "failing"

module ProbeRules =
    /// The verdict after one more probe. run counts the outcomes in a row: passes when
    /// positive, failures when negative. One outcome alone changes nothing: a verdict needs
    /// ProbeFailCount failures or ProbeRecoverCount passes in a row. A probe that could not be
    /// sent is neither.
    let judge (settings: Settings) (verdict: ProbeVerdict, run: int) (outcome: ProbeOutcome) : ProbeVerdict * int =
        match outcome with
        | ProbePassed ->
            let passes = if run > 0 then run + 1 else 1
            (if passes >= settings.ProbeRecoverCount then Passing else verdict), passes
        | ProbeFailed ->
            let failures = if run < 0 then -run + 1 else 1
            (if failures >= settings.ProbeFailCount then Failing else verdict), -failures
        | ProbeNotSent _ -> verdict, run

/// Changes per goal within AttemptWindowSeconds, whether they worked or not. Activations stop at
/// MaxAttempts; for a switch-off the count only decides whether the private adapter is restarted.
module Attempts =
    type T = Map<string, float list>

    let empty: T = Map.empty

    let private recent (settings: Settings) (now: float) (goal: string) (attempts: T) : float list =
        attempts
        |> Map.tryFind goal
        |> Option.defaultValue []
        |> List.filter (fun at -> now - at < settings.AttemptWindowSeconds)

    let count (settings: Settings) (now: float) (goal: string) (attempts: T) : int =
        recent settings now goal attempts |> List.length

    let allowed (settings: Settings) (now: float) (goal: string) (attempts: T) : bool =
        count settings now goal attempts < settings.MaxAttempts

    let record (settings: Settings) (now: float) (goal: string) (attempts: T) : T =
        attempts |> Map.add goal (now :: recent settings now goal attempts)
