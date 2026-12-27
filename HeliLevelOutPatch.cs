// ============================================================================
// HeliLevelOutPatch.cs
// ----------------------------------------------------------------------------
// Helicopter auto-leveling controller. Handles pitch (path or nose depending
// on speed) and roll for helicopters only, using additive PID correction on
// top of the player's stick input.
//
// Entry point:
//   public static void Prefix(Aircraft __instance)
//   Called by PlayerFlightAssistPatch.Prefix when the aircraft IS a heli.
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   Aircraft
//     - Aircraft.GetControlsFilter()   <- public method, type check for heli
//     - Aircraft.controlInputs         <- private field, read via AccessTools
//     - Aircraft.CockpitRB()           <- public method, returns Rigidbody
//     - Aircraft.speed                 <- public field
//     - Aircraft.transform             <- Unity Transform
//
//   HeloControlsFilter  (subclass of ControlsFilter)
//     - heloFlyByWire                  <- private field (Traverse reflection)
//         .gLimit                      <- private field (Traverse, DIAGNOSTIC ONLY)
//         .maxAngularVel               <- private Vector3 field (Traverse,
//                                         DIAGNOSTIC ONLY)
//     - autoHover                      <- protected field on ControlsFilter
//         base (Traverse resolves it via the subclass instance)
//         .attitudePIDFactors          <- PIDFactors field (Traverse)
//         .sensitivity                 <- float field (Traverse)
//         .correctionStrength          <- float field (Traverse)
//
//   PIDFactors / PID / TargetCalc       <- game utility types used for our
//                                          per-axis PID instances and angle
//                                          measurement (same call shape as
//                                          the game's AutoHover code)
//
//   GameManager
//     - GameManager.IsLocalAircraft(Aircraft) <- public static method
//
//   ControlInputs  (class, reference type)
//     - .pitch                       <- float field we read and add to
//     - .roll                        <- float field we read and add to
//
//   FlightAssistPatch (our class)
//     - FlightAssistHeld()           <- latch OR manual-hold check
//
//   Plugin (our class)
//     - Latched                      <- bool latch state, cleared on disengage
//
//   HudTextFeedback (our class)
//     - SetActive(bool)              <- on-screen indicator toggle
//
//   Dbg (our class)
//     - Info(string) / Warn(string)  <- log helpers
//
// ----------------------------------------------------------------------------
// WHY THIS IS SEPARATE FROM PLANE LOGIC:
//
//   HeloControlsFilter overrides Filter() and uses its own HeloFlyByWire
//   (a 3-axis rate-command PID with ~0.3s effective lag). The fixed-wing
//   FlyByWire fields do not exist on helicopters, so reading them returns
//   null/zero and the plane controller produces the ~1 Hz limit cycle seen
//   in testing.
//
//   Helicopters need:
//     - Additive PID on top of the player's stick (not overwriting stick,
//       unlike the plane controller which sets pitch/roll directly)
//     - PID gains borrowed from the per-heli AutoHover.attitudePIDFactors
//       so each airframe feels consistent with its own hover tuning
//     - Mode switching: path leveling above ~150 km/h, nose leveling below
//     - No brake/overshoot prediction (the inner loop's lag dominates)
//
// ----------------------------------------------------------------------------
// CONTROL LAW SUMMARY:
//
//   if speed > PathModeSpeedThreshold (~150 km/h):
//     pitchErrorDeg = gamma (asin(velocity.y / speed)) * rad2deg
//     mode = "PATH"
//   else:
//     pitchErrorDeg = angle between plane.up and world up around plane.right
//     mode = "NOSE"
//
//   rollErrorDeg = angle between plane.up and world up around -plane.forward
//
//   pitchOut = pitchPID.GetOutput(pitchErrorDeg * sensitivity, 1, dt, factors)
//   rollOut  = rollPID.GetOutput(rollErrorDeg * sensitivity, 1, dt, factors)
//
//   pitchOut = clamp(pitchOut, -correctionStrength, +correctionStrength)
//   rollOut  = clamp(rollOut,  -correctionStrength, +correctionStrength)
//
//   inputs.pitch = clamp(inputs.pitch + pitchOut, -1, 1)
//   inputs.roll  = clamp(inputs.roll  + rollOut,  -1, 1)
//
//   SIGN: additive on top of the existing stick, so no sign flip needed
//   here - the PID's sign is determined by the error convention used by
//   TargetCalc.GetAngleOnAxis (matches AutoHover's convention).
//
// ----------------------------------------------------------------------------
// PER-HELI CACHING:
//
//   EnsureCached(aircraft) runs once per aircraft instance on success
//   (cachedFor). It sets `cached = false; heloOk = false` at the top, and
//   only flips both to true after all reads succeed - so on failure (null
//   fbw, null autoHover, etc.) it retries every frame until the prefab is
//   fully resolved. That's intentional for the case where the controls
//   filter isn't ready on the first frame after spawn.
//
//   It reads:
//     - heloFlyByWire.gLimit / maxAngularVel   (diagnostic only - logged
//       in the cache line but never used in the control law)
//     - autoHover.attitudePIDFactors / sensitivity / correctionStrength
//       (these are the actual control-law gains)
//   then builds fresh pitchPID / rollPID instances.
//
//   Fallbacks:
//     - heloFlyByWire missing            -> heloOk = false, controller disabled,
//                                           retries next frame
//     - autoHover missing                -> warns, controller disabled, retries
//     - attitudePIDFactors missing/null  -> PIDFactors(0.5, 0.05, 0.1)
//     - sensitivity <= 0.001             -> warns, uses 0.5
//     - correctionStrength <= 0.001      -> warns, uses 0.5
//
//   If sensitivity is 0 in the prefab and left unguarded, angle*0 = 0 and
//   the PID would output nothing - hence the fallback.
//
//   NOTE: gLimit / maxAngVel are cached and logged but NOT used in the
//   control law. They were used by an earlier rate-command version (kHelo /
//   authority normalization) that has since been replaced by the additive
//   PID. Kept for the diagnostic cache line only. If the Traverse reads fail
//   (field renamed), gLimit becomes 0 / maxAngVel becomes Vector3.zero -
//   harmless, only affects the log.
//
// ----------------------------------------------------------------------------
// ENGAGE / DISENGAGE:
//
//   Disengaged when:
//     - FlightAssistHeld() is false, OR
//     - aircraft.speed < MinSpeed (10 km/h), OR
//     - CockpitRB() is null, OR
//     - heloOk is false (cache build failed)
//
//   On disengage:
//     - Plugin.Latched is cleared
//     - pitchPID.Reseti() / rollPID.Reseti()  (clean restart next engage)
//     - HudTextFeedback.SetActive(false)
//
// ----------------------------------------------------------------------------
// TUNING:
//
//   The effective gains come from the game's own AutoHover tuning per heli
//   (attitudePIDFactors, sensitivity, correctionStrength). There is no
//   hand-tuned kHelo constant in this version (an earlier rate-command
//   version had one; it was replaced by the additive PID) - if the heli
//   oscillates, inspect the cached log line for attP/attI/attD/sens/
//   corrStrength and compare against the airframe's prefab values.
//
//   PathModeSpeedThreshold = 41.67 m/s (~150 km/h). Raise to ~200 km/h if
//   transitional helicopters wobble in the path/nose blend zone.
//
//   MinSpeed = 10 km/h - below this the assist disengages entirely (hover
//   is the game's AutoHover's job, not this controller's).
// ============================================================================

using AutoLevel;
using HarmonyLib;
using UnityEngine;

public static class HeloFlightAssist
{
    private static float nextLogTime;

    private const float PathModeSpeedThreshold = 41.67f; // 150 km/h
    private const float MinSpeed = 2.8f; // 10 km/h

    private static bool cached;
    private static float gLimit = 3f;
    private static Vector3 maxAngVel = new Vector3(1f, 2f, 2f);

    private static PIDFactors attitudePIDFactors;
    private static float sensitivity;
    private static float correctionStrength;

    private static PID pitchPID;
    private static PID rollPID;

    private static bool heloOk;
    private static Aircraft cachedFor;

    private static void EnsureCached(Aircraft aircraft)
    {
        if (cached && cachedFor == aircraft)
            return;
        cached = false;
        cachedFor = aircraft;
        heloOk = false;

        if (!(aircraft.GetControlsFilter() is HeloControlsFilter hcf))
            return;

        var hcfTraverse = Traverse.Create(hcf);

        object fbw = hcfTraverse.Field("heloFlyByWire").GetValue();
        if (fbw == null)
            return;
        var fbwTraverse = Traverse.Create(fbw);
        gLimit = fbwTraverse.Field("gLimit").GetValue<float>();
        maxAngVel = fbwTraverse.Field("maxAngularVel").GetValue<Vector3>();

        // autoHover is protected on ControlsFilter base - Traverse resolves it on the subclass instance.
        object autoHover = hcfTraverse.Field("autoHover").GetValue();
        if (autoHover == null)
        {
            Dbg.Warn("[HeloFlightAssist] autoHover field not found");
            return;
        }
        var ahTraverse = Traverse.Create(autoHover);

        var factorsField = ahTraverse.Field("attitudePIDFactors");
        if (factorsField == null || factorsField.GetValue() == null)
        {
            Dbg.Warn("[HeloFlightAssist] attitudePIDFactors not found - using fallback");
            attitudePIDFactors = new PIDFactors(0.5f, 0.05f, 0.1f);
        }
        else
        {
            attitudePIDFactors = factorsField.GetValue() as PIDFactors;
        }

        sensitivity = ahTraverse.Field("sensitivity").GetValue<float>();
        correctionStrength = ahTraverse.Field("correctionStrength").GetValue<float>();

        // If sensitivity is 0 (unset in prefab), angle * 0 = 0 and the PID outputs nothing.
        if (sensitivity <= 0.001f)
        {
            Dbg.Warn(
                $"[HeloFlightAssist] sensitivity={sensitivity} (0 = unset in prefab). Using 0.5 fallback."
            );
            sensitivity = 0.5f;
        }
        if (correctionStrength <= 0.001f)
        {
            Dbg.Warn(
                $"[HeloFlightAssist] correctionStrength={correctionStrength}. Using 0.5 fallback."
            );
            correctionStrength = 0.5f;
        }

        pitchPID = new PID(attitudePIDFactors);
        rollPID = new PID(attitudePIDFactors);

        heloOk = true;
        cached = true;

        Dbg.Info(
            $"[HeloFlightAssist] Cached: gLimit={gLimit} maxAngVel={maxAngVel} "
                + $"attP={attitudePIDFactors.P} attI={attitudePIDFactors.I} attD={attitudePIDFactors.D} "
                + $"sens={sensitivity} corrStrength={correctionStrength}"
        );
    }

    public static void Prefix(Aircraft __instance)
    {
        if (__instance == null || !GameManager.IsLocalAircraft(__instance))
            return;
        if (!FlightAssistPatch.FlightAssistHeld() || __instance.speed < MinSpeed)
        {
            Plugin.Latched = false;
            if (pitchPID != null)
                pitchPID.Reseti();
            if (rollPID != null)
                rollPID.Reseti();
            HudTextFeedback.SetActive(false);
            return;
        }

        var rb = __instance.CockpitRB();
        if (rb == null)
            return;

        EnsureCached(__instance);
        if (!heloOk)
            return;

        HudTextFeedback.SetActive(true);

        var inputs = (ControlInputs)
            AccessTools.Field(typeof(Aircraft), "controlInputs").GetValue(__instance);
        Transform plane = __instance.transform;

        Vector3 velocity = rb.linearVelocity;
        float speed = Mathf.Max(velocity.magnitude, 1f);

        // Path mode above threshold, nose mode below.
        float pitchErrorDeg;
        string mode;
        if (speed > PathModeSpeedThreshold)
        {
            pitchErrorDeg = Mathf.Asin(Mathf.Clamp(velocity.y / speed, -1f, 1f)) * Mathf.Rad2Deg;
            mode = "PATH";
        }
        else
        {
            pitchErrorDeg = TargetCalc.GetAngleOnAxis(plane.up, Vector3.up, plane.right);
            mode = "NOSE";
        }

        float rollErrorDeg = TargetCalc.GetAngleOnAxis(plane.up, Vector3.up, -plane.forward);

        // Same call shape as AutoHover: (error*sens, iThreshold=1, dt, gains).
        float pitchOut = pitchPID.GetOutput(
            pitchErrorDeg * sensitivity,
            1f,
            Time.fixedDeltaTime,
            new Vector3(attitudePIDFactors.P, attitudePIDFactors.I, attitudePIDFactors.D)
        );
        float rollOut = rollPID.GetOutput(
            rollErrorDeg * sensitivity,
            1f,
            Time.fixedDeltaTime,
            new Vector3(attitudePIDFactors.P, attitudePIDFactors.I, attitudePIDFactors.D)
        );

        pitchOut = Mathf.Clamp(pitchOut, -correctionStrength, correctionStrength);
        rollOut = Mathf.Clamp(rollOut, -correctionStrength, correctionStrength);

        // Additive - planes overwrite, helis nudge.
        inputs.pitch = Mathf.Clamp(inputs.pitch + pitchOut, -1f, 1f);
        inputs.roll = Mathf.Clamp(inputs.roll + rollOut, -1f, 1f);

        if (Time.time >= nextLogTime)
        {
            nextLogTime = Time.time + 0.1f;
            Dbg.Info(
                $"[AutoLevel-Helo] Speed={speed:F0} ({speed * 3.6f:F0} km/h) | Mode={mode} | "
                    + $"PitchErr={pitchErrorDeg:F2}° | RollErr={rollErrorDeg:F2}° | "
                    + $"OutP={pitchOut:F3} OutR={rollOut:F3} | "
                    + $"Stick P={inputs.pitch:F3} R={inputs.roll:F3}"
            );
        }
    }
}
