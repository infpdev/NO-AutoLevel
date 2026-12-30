// ============================================================================
// HeloFlightAssist.cs
// Helicopter auto-level. Adds a PID correction on top of your stick.
// Called from FlightAssistPatch.Prefix for helicopters.
//
// Extra features:
//   - Above 150 km/h it levels the flight path; below that it levels the nose.
//   - Uses each helicopter's own AutoHover gains, so there are none to set here.
//   - Disengages (and unlatches) when released or nearly stopped.
//
// Check these if a game update breaks something:
//   Aircraft: GetControlsFilter(), controlInputs (private), CockpitRB(), speed
//   HeloControlsFilter: heloFlyByWire (gLimit, maxAngularVel: log only),
//             autoHover (attitudePIDFactors, sensitivity, correctionStrength)
//   PIDFactors, PID, TargetCalc.GetAngleOnAxis()
//   GameManager.IsLocalAircraft()
//   Ours: FlightAssistPatch, Plugin.Latched, HudTextFeedback, Dbg
// ============================================================================

using AutoLevel;
using HarmonyLib;
using UnityEngine;

public static class HeloFlightAssist
{
    // --- Speed thresholds ----------------------------------------------------
    private const float PathModeSpeedThreshold = 41.67f; // above (150 km/h): level flight path, else nose
    private const float MinSpeed = 2.8f; // disengages below (10 km/h)

    // --- State ---------------------------------------------------------------
    private static float nextLogTime;

    // --- Read from the helicopter (do not tune) ------------------------------
    private static bool cached;
    private static Aircraft cachedFor;
    private static bool heloOk;
    private static float gLimit = 3f;
    private static Vector3 maxAngVel = new Vector3(1f, 2f, 2f);
    private static PIDFactors attitudePIDFactors;
    private static float sensitivity;
    private static float correctionStrength;
    private static PID pitchPID;
    private static PID rollPID;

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
