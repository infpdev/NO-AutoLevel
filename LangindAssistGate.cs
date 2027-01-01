// ============================================================================
// LandingAssistGate.cs
// Decides when auto-landing can engage and what sink rate to fly. Called by
// PlaneFlightAssist, which does the actual flying.
//
// Notes:
//   - Land runways: glide to the aim point, ease off from 10 m, then hold the
//     touchdown sink rate. Lands from either end.
//   - Carriers: glide to the deck with no flare, corrected for the ship's
//     movement.
//   - Engages with gear down inside a cone spreading out from the runway start.
//     If you're too high, it first descends steeply, then flies the normal glide.
//   - CarrierSink holds the sink rate for BOTH runway types (null = no landing).
//   - Logs why an approach was accepted or rejected, once a second.
//
// Check these if a game update breaks something:
//   Aircraft: gearDeployed, NetworkHQ, CockpitRB(), transform,
//             definition.spawnOffset, speed, radarAlt
//   FactionHQ: GetAirbases()
//   Airbase: runways, AttachedAirbase (true for carriers)
//   Airbase.Runway: airbase, Landing, Start, End
//   Ours: Dbg
// ============================================================================

using System.Collections.Generic;
using AutoLevel;
using HarmonyLib;
using UnityEngine;

public static class LandingAssistGate
{
    // --- Limits --------------------------------------------------------------
    private const float RelHeightMin = 0.25f;
    private const float RelHeightMax = 500f; // highest it can engage from
    private const float RunwayRangeMax = 5000f; // to the aim point

    // --- Land approach -------------------------------------------------------
    private const float FlareTargetHeight = 2f; // reach this at the runway start
    private const float TouchdownSink = -1f;
    private const float FlareLag = 0.7f; // s before the sink starts changing
    private const float FlareAccel = 1.3f; // m/s², how hard the flare pulls
    private const float FlareEarlyTime = 0f; // s, moves the whole flare earlier

    // --- Short strip ---------------------------------------------------------
    private const float ShortTouchdownSink = -4f;
    private const float MaxTouchdownFraction = 0.25f; // of the strip length
    private const float TouchdownTime = 3f; // s past the start at touchdown, from your log
    private const float ShortDecisionDist = 500f; // don't change mode closer than this
    private const float SinkEaseRate = 0.75f; // m/s per second, when short changes

    // --- Carrier approach ----------------------------------------------------
    private const float CarrierAimPastStart = -10f; // touchdown, metres past the deck start
    private const float CarrierMinSlopeDeg = 2f; // lowest slope that engages (both types)
    private const float CarrierMaxSlopeDeg = 6f; // above this, needs the steep descent
    private const float CarrierHoldMaxSlopeDeg = 14f; // drops out above this once engaged
    private const float CarrierFreezeDist = 80f; // keep the last sink rate this close in

    private static readonly AccessTools.FieldRef<ArrestorGear, Transform> restCenter =
        AccessTools.FieldRefAccess<ArrestorGear, Transform>("restCenter");
    private static ArrestorGear[] wires = [];
    private static string wireInfo = "";
    private static float nextWireScan;
    private const float LineGain = 0.5f; // extra m/s of sink per metre above the line
    private const float LengthFactor = 0.7f; // plane lengths to aim before wire 1

    // --- Entry cone from the runway start (both types) -----------------------
    private const float ConeAngleDeg = 5f; // each side of the centreline, to engage
    private const float HoldConeAngleDeg = 15f; // once engaged
    private const float ConeStartWidth = 20f; // metres each side, at the runway start
    private const float MaxStripAngleDeg = 30f; // track vs runway direction, to engage

    // --- Steep descent when too high (both types) ----------------------------
    private const float SteepSlopeDeg = 12f; // steepest it will dive
    private const float SteepGain = 4f; // higher = stays steep longer
    private const float SteepMinDist = 700f; // must be back on the glide by here

    private const float GlideSlopeDeg = 3.5f; // both types

    // --- State ---------------------------------------------------------------
    public static bool ShortStrip { get; private set; }
    public static bool Flaring { get; private set; }
    private static float touchdownSink; // value in use on the engaged runway

    // Sink rate to fly (m/s, negative) on any approach, otherwise null
    public static float? CarrierSink { get; private set; }
    private static bool flareStarted;
    private static float lastCarrierSink;
    private static float nextLog;
    private static Aircraft engagedAircraft;
    private static Airbase.Runway engagedRunway;

    // --- Carrier deck tracking -----------------------------------------------
    private struct DeckTrack
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public float Time;
        public bool Valid;
    }

    private static readonly Dictionary<Airbase.Runway, DeckTrack> decks =
        new Dictionary<Airbase.Runway, DeckTrack>();

    public static bool IsLandingApproach(Aircraft aircraft, out float relHeight)
    {
        relHeight = 0f;
        CarrierSink = null;
        Flaring = false;
        if (aircraft == null)
            return false;

        if (!aircraft.gearDeployed)
            return Reject("gear not deployed", aircraft);

        if (aircraft.NetworkHQ == null)
            return Reject("NetworkHQ null", aircraft);

        var rb = aircraft.CockpitRB();
        if (rb == null)
            return Reject("no rigidbody", aircraft);

        Vector3 position = aircraft.transform.position;
        Vector3 flatVelocity = Vector3.ProjectOnPlane(rb.linearVelocity, Vector3.up);
        float groundSpeed = flatVelocity.magnitude;
        if (groundSpeed < 1f)
            return Reject("not moving", aircraft);

        bool wasEngaged = engagedAircraft == aircraft && engagedRunway != null;
        if (!wasEngaged)
        {
            lastCarrierSink = 0f;
            flareStarted = false;
            ShortStrip = false;
        }

        // Details of the closest candidate, for the log
        float bestMiss = float.MaxValue;
        string bestInfo = "no landing runway in range";

        foreach (Airbase airbase in aircraft.NetworkHQ.GetAirbases())
        {
            if (airbase == null || airbase.runways == null)
                continue;

            foreach (var runway in airbase.runways)
            {
                if (runway == null || !runway.Landing || runway.Start == null || runway.End == null)
                    continue;

                bool carrier = runway.airbase != null && runway.airbase.AttachedAirbase;
                bool held = wasEngaged && runway == engagedRunway;
                if (
                    TryGlide(
                        aircraft,
                        runway,
                        rb.linearVelocity,
                        carrier,
                        held,
                        out float height,
                        out float sink,
                        out float miss,
                        out string info
                    )
                )
                {
                    engagedAircraft = aircraft;
                    engagedRunway = runway;
                    relHeight = height;
                    CarrierSink = sink;
                    Log($"{(carrier ? "carrier" : "landing")} approach: {info}", aircraft);
                    return true;
                }

                if (miss < bestMiss)
                {
                    bestMiss = miss;
                    bestInfo = info;
                }
            }
        }

        return Reject(bestInfo, aircraft);
    }

    private static bool TryGlide(
        Aircraft aircraft,
        Airbase.Runway runway,
        Vector3 velocity,
        bool carrier,
        bool held,
        out float height,
        out float sink,
        out float miss,
        out string info
    )
    {
        height = 0f;
        sink = 0f;
        miss = float.MaxValue;
        info = "no landing runway in range";

        Vector3 start = runway.Start.position;
        Vector3 end = runway.End.position;

        // Measure how fast the ship is moving
        Vector3 shipVelocity = Vector3.zero;
        if (carrier)
        {
            float now = Time.fixedTime;
            decks.TryGetValue(runway, out DeckTrack deck);
            float dt = now - deck.Time;
            if (dt > 0f)
            {
                Vector3 v = (start - deck.Position) / dt;
                // A gap or a jump means the old sample is useless
                bool usable = dt < 0.5f && v.magnitude < 40f;
                if (usable)
                {
                    deck.Velocity = deck.Valid ? Vector3.Lerp(deck.Velocity, v, 0.1f) : v;
                    deck.Valid = true;
                }
                else if (dt >= 0.5f)
                    deck.Valid = false; // old data; a single jump is just ignored
                deck.Position = start;
                deck.Time = now;
                decks[runway] = deck;
            }

            if (!deck.Valid)
                return false;
            shipVelocity = deck.Velocity;
        }
        else if (Vector3.Dot(velocity, end - start) < 0f)
        {
            // Land from whichever end we are flying away from
            (start, end) = (end, start);
        }

        Vector3 strip = Vector3.ProjectOnPlane(end - start, Vector3.up);
        float length = strip.magnitude;
        if (length < 1f)
            return false;
        Vector3 dir = strip / length;

        Vector3 relative = Vector3.ProjectOnPlane(velocity - shipVelocity, Vector3.up);
        float closing = Vector3.Dot(relative, dir);
        if (closing < 10f)
            return false;

        // Distance from the strip start to touchdown with the normal flare
        float? approachSpeed = AutoThrottle.HeldSpeed;
        float toStart = Vector3
            .ProjectOnPlane(start - aircraft.transform.position, Vector3.up)
            .magnitude;

        bool isShort = false;
        if (!carrier)
        {
            if (held && (flareStarted || toStart < ShortDecisionDist))
                isShort = ShortStrip; // locked for the final part
            else
                isShort =
                    !approachSpeed.HasValue
                    || Mathf.Max(approachSpeed.Value, closing) * TouchdownTime
                        > length * MaxTouchdownFraction;
        }

        float finalSink = isShort ? ShortTouchdownSink : TouchdownSink;
        if (held && !carrier)
            finalSink = Mathf.MoveTowards(
                touchdownSink,
                finalSink,
                SinkEaseRate * Time.fixedDeltaTime
            );

        float glideTan = Mathf.Tan(GlideSlopeDeg * Mathf.Deg2Rad);
        float aimOffset = CarrierAimPastStart;
        if (carrier)
        {
            Unit ship = runway.Start.GetComponentInParent<Unit>();
            float? wire = ship != null ? FirstWireDistance(ship, start, dir, length) : null;
            if (wire.HasValue)
                aimOffset = wire.Value - aircraft.definition.length * LengthFactor;
        }

        if (!carrier)
        {
            // Put the glide line where the flare has to begin
            float s = closing * glideTan;
            float td = -finalSink;
            float flareHeight =
                FlareTargetHeight
                + s * FlareLag
                + Mathf.Max(s * s - td * td, 0f) / (2f * FlareAccel);
            float flareTime = FlareLag + Mathf.Max(s - td, 0f) / FlareAccel;
            aimOffset = flareHeight / glideTan - closing * (flareTime + FlareEarlyTime);
        }

        Vector3 aim = start + (end - start).normalized * aimOffset;
        Vector3 position = aircraft.transform.position;
        Vector3 toAim = Vector3.ProjectOnPlane(aim - position, Vector3.up);
        float dist = Vector3.Dot(toAim, dir); // positive = still ahead
        float minDist = carrier ? (held ? -300f : -20f) : (held ? -800f : -300f);
        if (dist > RunwayRangeMax || dist < minDist)
            return false;

        height = position.y - aircraft.definition.spawnOffset.y - aim.y;
        float minHeight = held ? -3f : RelHeightMin;
        if (height < minHeight || height > RelHeightMax)
            return false;

        // How far we are from the centreline right now
        float offCentre = Vector3.ProjectOnPlane(toAim, dir).magnitude;

        float slope = Mathf.Atan2(height, Mathf.Max(dist, 1f)) * Mathf.Rad2Deg;

        bool flaring = false;
        float flareSink = 0f;
        if (held && !carrier)
        {
            // Height we'll have once the plane starts responding
            float ahead = height - Mathf.Max(-velocity.y, 0f) * FlareLag - FlareTargetHeight;
            flareSink = -Mathf.Sqrt(finalSink * finalSink + 2f * FlareAccel * Mathf.Max(ahead, 0f));
            float entrySink = closing * glideTan;
            // Extra 15% once started, so it doesn't flicker
            flaring = flareSink > -entrySink * (flareStarted ? 1.15f : 1f);

            // Still high and well down the strip: go around
            float pastStart = aimOffset - dist;
            if (height > 10f && pastStart > length * 0.3f)
            {
                miss = 1f;
                info = $"overshot: {pastStart:F0} m past start at {height:F1} m";
                return false;
            }
        }
        bool closeIn = held && carrier && dist < CarrierFreezeDist;

        miss = 0f;
        if (!flaring && !closeIn)
        {
            float minSlope = held ? 0f : CarrierMinSlopeDeg;
            float coneAngle = held ? HoldConeAngleDeg : ConeAngleDeg;
            float maxOff =
                ConeStartWidth + Mathf.Max(dist, 0f) * Mathf.Tan(coneAngle * Mathf.Deg2Rad);
            // Degrees are weighted so they compare with metres
            miss = Mathf.Max(minSlope - slope, 0f) * 100f + Mathf.Max(offCentre - maxOff, 0f);

            if (held)
                miss += Mathf.Max(slope - CarrierHoldMaxSlopeDeg, 0f) * 100f;
            else
            {
                miss += Mathf.Max(Vector3.Angle(relative, dir) - MaxStripAngleDeg, 0f) * 100f;

                // Too high for a normal glide: is there room to dive first?
                if (slope > CarrierMaxSlopeDeg)
                {
                    float highest =
                        SteepMinDist * Mathf.Tan(CarrierMaxSlopeDeg * Mathf.Deg2Rad)
                        + (dist - SteepMinDist) * Mathf.Tan(SteepSlopeDeg * Mathf.Deg2Rad);
                    if (dist < SteepMinDist)
                        miss += (slope - CarrierMaxSlopeDeg) * 100f;
                    else
                        miss += Mathf.Max(height - highest, 0f);
                }
            }
        }

        // Straight glide to the aim point; steeper only while above the normal range
        float descent = slope;
        bool steep = dist > SteepMinDist && slope > GlideSlopeDeg;
        if (steep)
            descent = Mathf.Min(SteepSlopeDeg, GlideSlopeDeg + (slope - GlideSlopeDeg) * SteepGain);

        if (flaring)
        {
            // Never ask for a steeper sink again once flaring
            sink = Mathf.Max(flareSink, lastCarrierSink);
        }
        else if (carrier && !steep)
        {
            // Positive = above the glide line
            float lineError = height - dist * glideTan;
            sink = -(closing * glideTan + LineGain * lineError);
            sink = Mathf.Clamp(sink, -closing * Mathf.Tan(CarrierMaxSlopeDeg * Mathf.Deg2Rad), 0f);
        }
        else
        {
            sink = -closing * Mathf.Tan(descent * Mathf.Deg2Rad);
        }

        info =
            $"dist={dist:F0} m, slope={slope:F1} deg, offCentre={offCentre:F0} m, "
            + $"sink={sink:F1} m/s, closing={closing:F0} m/s, "
            + $"shipSpeed={shipVelocity.magnitude:F0} m/s, relHeight={height:F1} m, "
            + $"flaring={flaring}, steep={steep}, held={held}, "
            + $"short={isShort}, length={length:F0} m"
            + (
                carrier
                    ? $", {wireInfo}, aimOffset={aimOffset:F1}, lengthReduced={aircraft.definition.length * LengthFactor:F1}"
                    : ""
            );

        if (miss > 0f)
            return false;

        touchdownSink = finalSink;
        lastCarrierSink = sink;
        flareStarted = flaring;
        Flaring = flaring;
        ShortStrip = isShort;

        bool high = steep && slope > GlideSlopeDeg + 0.5f;
        bool low = carrier && dist > 0f && slope < GlideSlopeDeg - 0.5f;
        HudTextFeedback.SetCorrecting(high || low);
        return true;
    }

    // Metres from the strip start to this carrier's first wire, or null if none
    private static float? FirstWireDistance(Unit carrier, Vector3 start, Vector3 dir, float length)
    {
        if (Time.time >= nextWireScan)
        {
            wires = Object.FindObjectsByType<ArrestorGear>(FindObjectsSortMode.None);
            nextWireScan = Time.time + 2f;
        }

        float first = float.MaxValue;
        foreach (var wire in wires)
        {
            if (wire == null || wire.GetComponentInParent<Unit>() != carrier)
                continue;

            Vector3 rel = Vector3.ProjectOnPlane(restCenter(wire).position - start, Vector3.up);
            float along = Vector3.Dot(rel, dir);
            if (along >= 0f && along <= length && along < first)
                first = along;
        }

        wireInfo =
            first < float.MaxValue
                ? $"wireDist={first:F1}"
                : $"no wire matched (ship={carrier.name}, wires={wires.Length})";
        return first < float.MaxValue ? first : null;
    }

    public static void Reset()
    {
        engagedAircraft = null;
        engagedRunway = null;
        flareStarted = false;
        Flaring = false;
        CarrierSink = null;
        ShortStrip = false;
        lastCarrierSink = 0f;
        HudTextFeedback.SetCorrecting(false);
    }

    private static bool Reject(string reason, Aircraft aircraft)
    {
        engagedRunway = null;
        flareStarted = false;
        Flaring = false;
        ShortStrip = false;
        lastCarrierSink = 0f;
        HudTextFeedback.SetCorrecting(false);
        Log($"landing rejected: {reason}", aircraft);
        return false;
    }

    private static void Log(string message, Aircraft aircraft)
    {
        if (Time.time < nextLog)
            return;
        nextLog = Time.time + 1f;
        Dbg.Info(
            $"[LandingAssistGate] {message} "
                + $"(aircraft={aircraft.name}, speed={aircraft.speed:F1}, radarAlt={aircraft.radarAlt:F1})"
        );
    }
}
