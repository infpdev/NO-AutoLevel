// ============================================================================
// AutoThrottle.cs
// Sets the throttle for auto-landing, using the AoA indexer to find the
// approach speed. Called by PlaneFlightAssist, which does the flying.
//
// Notes:
//   - Before capture: slows into the yellow band. After 1 s of steady flight
//     there, locks one speed (read by LandingAssistGate as HeldSpeed).
//   - After capture: holds that speed. Instant idle only in solid red while
//     still faster than the held speed.
//   - Zones are judged on AoA corrected to 1 G, so pitch corrections don't
//     count as speed changes.
//   - The throttle is frozen during the flare.
//   - SetThrottle() holds a value briefly (used at touchdown); Enforce() must
//     be called every frame for it.
//   - Reset() when disengaging or leaving landing mode.
//   - Works with AoAIndexer or PhysicalAoAIndexer (e.g. COIN), preferring
//     AoAIndexer if the aircraft has both.
//
// Check these if a game update breaks something:
//   AoAIndexer (private): aircraft, targetAoA, AoARange
//   PhysicalAoAIndexer: targetAoA, aoaRange (private, note the spelling),
//             aircraft (inherited from PhysicalHUDApp)
//   Arrow thresholds in both classes' Refresh(), copied here as Yellow and
//             SolidRed
//   Aircraft: cockpit (rb, transform)
//   ControlInputs: throttle
//   PilotPlayerState: PlayerThrottleAxis1Controls() (patch target),
//             controlInputs, simulatedThrottle (private)
//   PlayerSettings.throttleUseNegative
//   Ours: Dbg
// ============================================================================

using System.Reflection;
using AutoLevel;
using HarmonyLib;
using UnityEngine;

// Slows until the AoA indexer is steady in the yellow band, locks one speed,
// then holds it smoothly. The throttle is frozen during the flare.
public static class AutoThrottle
{
    // --- Indexer zones (num = (aoa - target) / range) --------------------------
    private const float Yellow = 1f / 3f; // yellow only between -this and +this
    private const float SolidRed = -2f / 3f; // below this only the red arrow shows
    private const float AimNum = Yellow * 0.5f; // halfway from centre to green

    // --- Capture --------------------------------------------------------------
    private const float CaptureG = 0.08f; // only sample this close to 1 G
    private const float CaptureTime = 1f; // s of steady yellow, averaged

    // --- Throttle -------------------------------------------------------------
    private const float SpeedGain = 0.02f; // throttle per second, per m/s of error
    private const float AccelGain = 0.1f; // damping against speed changes
    private const float MaxRate = 0.25f; // throttle per second
    private const float ApproachThrottle = 0.25f; // spool here just before yellow
    private const float RedMargin = 3f; // m/s over the held speed before red means idle
    private const float TouchdownHold = 1.5f; // s the touchdown throttle is enforced

    // --- State ----------------------------------------------------------------
    private static Aircraft current;
    private static ControlInputs controlled;
    private static float? heldSpeed;
    public static float? HeldSpeed => heldSpeed; // null until captured
    private static float sampleSum;
    private static float sampleTime;
    private static float throttle;
    private static float prevSpeed;
    private static Vector3 prevVelocity;
    private static float accel;
    private static float pendingUntil;
    private static float lastUpdate = -1f;
    private static float nextLog;

    // One-off throttle request (touchdown)
    private static float? pending;
    private static ControlInputs pendingInputs;

    // --- AoA indexer ----------------------------------------------------------
    private static MonoBehaviour indexer;
    private static FieldInfo targetField;
    private static FieldInfo rangeField;
    private static float nextSearch;

    public static void Update(Aircraft aircraft, ControlInputs inputs, bool flaring)
    {
        if (aircraft == null || aircraft.cockpit == null || inputs == null)
            return;

        if (current != aircraft)
        {
            Reset();
            current = aircraft;
            indexer = null;
            nextSearch = 0f;
            pending = null;
        }

        if (indexer == null && !FindIndexer(aircraft))
            return;

        float range = (float)rangeField.GetValue(indexer);
        if (range <= 0f)
            return;

        // Measurements
        float dt = Time.fixedDeltaTime;
        Transform cockpit = aircraft.cockpit.transform;
        Vector3 velocity = aircraft.cockpit.rb.linearVelocity;
        float speed = velocity.magnitude;
        Vector3 local = cockpit.InverseTransformDirection(velocity);
        float aoa = -Mathf.Atan2(local.y, local.z) * Mathf.Rad2Deg;
        float target = (float)targetField.GetValue(indexer);

        // First frame, or first after a gap: start from what we have now
        bool fresh = lastUpdate < 0f || Time.fixedTime - lastUpdate > 0.1f;
        if (fresh)
        {
            heldSpeed = null;
            sampleSum = 0f;
            sampleTime = 0f;
            throttle = inputs.throttle;
            prevSpeed = speed;
            prevVelocity = velocity;
            accel = 0f;
        }
        lastUpdate = Time.fixedTime;

        Vector3 acceleration = (velocity - prevVelocity) / dt;
        float g = Vector3.Dot(acceleration + Vector3.up * 9.81f, cockpit.up) / 9.81f;
        accel = Mathf.Lerp(accel, (speed - prevSpeed) / dt, dt / (0.3f + dt));
        prevVelocity = velocity;
        prevSpeed = speed;

        // AoA as it would be at 1 G, so a pitch correction doesn't count as speed
        float levelAoa = aoa / Mathf.Clamp(g, 0.7f, 1.5f);
        float num = (levelAoa - target) / range;

        string mode = "FLARE"; // throttle stays where it is
        if (!flaring)
        {
            if (!heldSpeed.HasValue)
            {
                bool steadyYellow =
                    !fresh && Mathf.Abs(g - 1f) < CaptureG && Mathf.Abs(num) < Yellow;
                Capture(steadyYellow, speed, levelAoa, target + AimNum * range, dt);
            }
            mode = heldSpeed.HasValue ? Hold(speed, num, dt) : Approach(num, dt);
        }

        controlled = inputs;
        inputs.throttle = throttle;

        if (Time.time >= nextLog)
        {
            nextLog = Time.time + 0.5f;
            Dbg.Info(
                $"[AutoThrottle] mode={mode}, aoa={aoa:F1}, num={(aoa - target) / range:F2}, levelNum={num:F2}, g={g:F2}, "
                    + $"speed={speed:F1}, held={(heldSpeed.HasValue ? heldSpeed.Value.ToString("F1") : "-")}, "
                    + $"accel={accel:F2}, set={throttle:F3}"
            );
        }
    }

    // Average a steady second in yellow, then lock that speed for the approach
    private static void Capture(bool steady, float speed, float aoa, float aimAoa, float dt)
    {
        if (!steady)
        {
            sampleSum = 0f;
            sampleTime = 0f;
            return;
        }

        sampleSum += speed * Mathf.Sqrt(Mathf.Max(aoa, 1f) / Mathf.Max(aimAoa, 1f)) * dt;
        sampleTime += dt;
        if (sampleTime >= CaptureTime)
        {
            heldSpeed = sampleSum / sampleTime;
            Dbg.Info($"[AutoThrottle] captured {heldSpeed.Value:F1} at {speed:F1}");
        }
    }

    // After capture: chase the locked speed
    private static string Hold(float speed, float num, float dt)
    {
        float error = speed - heldSpeed.Value; // positive = too fast
        if (num < SolidRed && error > RedMargin)
        {
            throttle = 0f;
            return "RED";
        }

        Adjust(-SpeedGain * error - AccelGain * accel, dt);
        return "HOLD";
    }

    // Before capture: get into yellow and stop the speed changing there
    private static string Approach(float num, float dt)
    {
        if (num < SolidRed)
        {
            throttle = 0f;
            return "RED";
        }
        if (num < -Yellow)
        {
            // Keep slowing; only spool early if about to enter yellow quickly
            bool nearlyThere = num > -0.45f && accel < -1.5f;
            float goal = nearlyThere ? ApproachThrottle : 0f;
            throttle = Mathf.MoveTowards(throttle, goal, MaxRate * dt);
            return "SLOW";
        }

        float push = num > Yellow ? 0.1f : 0f; // extra power while green
        Adjust(push - AccelGain * accel, dt);
        return "SETTLE";
    }

    private static void Adjust(float rate, float dt)
    {
        throttle = Mathf.Clamp01(throttle + Mathf.Clamp(rate, -MaxRate, MaxRate) * dt);
    }

    // Call when the assist disengages. Leaves a pending touchdown request alone.
    public static void Reset()
    {
        controlled = null;
        heldSpeed = null;
        accel = 0f;
        lastUpdate = -1f;
    }

    // Holds this throttle for a short time, then hands it back to you
    public static void SetThrottle(ControlInputs inputs, float value)
    {
        pending = Mathf.Clamp01(value);
        pendingInputs = inputs;
        pendingUntil = Time.time + TouchdownHold;
        inputs.throttle = pending.Value;
    }

    // Call every frame from FilterInputs, so the request can't be overwritten
    public static void Enforce(ControlInputs inputs)
    {
        if (pending.HasValue && Time.time >= pendingUntil)
            pending = null;
        if (pending.HasValue && inputs == pendingInputs)
            inputs.throttle = pending.Value;
    }

    // Called right after the game's throttle code
    public static void Apply(PilotPlayerState state, ControlInputs inputs)
    {
        if (pending.HasValue && Time.time < pendingUntil && inputs == pendingInputs)
            Write(state, inputs, pending.Value);
        else if (inputs == controlled && Time.fixedTime - lastUpdate < 0.1f)
            Write(state, inputs, throttle);
    }

    private static void Write(PilotPlayerState state, ControlInputs inputs, float value)
    {
        inputs.throttle = value;

        // Undo the game's conversion, so its stored value matches
        float stored = PlayerSettings.throttleUseNegative ? value * 2f - 1f : value;
        Traverse.Create(state).Field("simulatedThrottle").SetValue(stored);
    }

    private static bool FindIndexer(Aircraft aircraft)
    {
        if (Time.time < nextSearch)
            return false;
        nextSearch = Time.time + 1f;

        foreach (var c in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
        {
            var type = c.GetType();
            bool hud = type.Name == "AoAIndexer";
            if (!hud && type.Name != "PhysicalAoAIndexer")
                continue;
            if (AccessTools.Field(type, "aircraft")?.GetValue(c) as Aircraft != aircraft)
                continue;

            var target = AccessTools.Field(type, "targetAoA");
            var range = AccessTools.Field(type, hud ? "AoARange" : "aoaRange");
            if (target?.FieldType != typeof(float) || range?.FieldType != typeof(float))
            {
                foreach (var f in AccessTools.GetDeclaredFields(type))
                    Dbg.Info($"[AoAFields] {type.Name}: {f.FieldType.Name} {f.Name}");
                continue;
            }

            indexer = c;
            targetField = target;
            rangeField = range;
            if (hud)
                break;
        }

        if (indexer != null)
            Dbg.Info($"[AutoThrottle] using {indexer.GetType().Name} on {aircraft.name}");
        else
            Dbg.Info($"[AutoThrottle] no usable indexer for {aircraft.name}");
        return indexer != null;
    }
}

[HarmonyPatch(typeof(PilotPlayerState), "PlayerThrottleAxis1Controls")]
internal static class AutoThrottlePatch
{
    private static void Postfix(PilotPlayerState __instance)
    {
        var inputs = Traverse.Create(__instance).Field("controlInputs").GetValue<ControlInputs>();
        if (inputs != null)
            AutoThrottle.Apply(__instance, inputs);
    }
}
