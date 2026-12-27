// ============================================================================
// HudText.cs
// ----------------------------------------------------------------------------
// Displays "AUTOPILOT" text on the aircraft HUD when auto-level is active.
// Clones the existing Bearing readout label (TextMeshProUGUI) from
// HUDAppManager's Bearing app to get correct font, color, canvas parent, and
// theme - then widens it and repositions it above the bearing readout.
//
// Works on BOTH planes and helicopters. AoADisplay was tried first but it
// only exists on fixed-wing aircraft with AoA readouts - helicopters crash
// if you try to clone from it.
//
// Entry points:
//   public static void EnsureInit(Aircraft aircraft)  called every frame by
//                                                    the orchestrator
//   public static void SetActive(bool on)             called from assist code
//
// ----------------------------------------------------------------------------
// GAME CLASSES THIS FILE DEPENDS ON (re-check on game updates):
//
//   HUDAppManager                      <- via SceneSingleton<HUDAppManager>.i
//     - GetComponentsInChildren<HUDApp>(true) <- enumerate all HUD apps
//
//   Bearing  (subclass of HUDApp)      <- source label for the clone
//     - bearing                        <- private TextMeshProUGUI field
//                                         (reflection, AccessTools.Field)
//     - activeInHierarchy              <- prefer the active Bearing app;
//                                         fall back to an inactive one with
//                                         a warning (Physical3D HUD mode)
//
//   TextMeshProUGUI  (TMPro namespace) <- HUD text component type
//   TextOverflowModes / TextAlignmentOptions <- TMPro enums for layout
//   RectTransform                      <- Unity transform for positioning
//
//   SceneSingleton<T>                  <- game singleton accessor
//
//   Aircraft                           <- parameter for EnsureInit; used as
//                                         the "current aircraft" key
//
//   Dbg (our class)
//     - Info(string) / Warn(string)    <- log helpers
//
// Required assembly references in .csproj:
//   Unity.TextMeshPro.dll              <- TMPro namespace
//   UnityEngine.UI.dll                 <- MaskableGraphic base class
//
// ----------------------------------------------------------------------------
// HOW IT WORKS:
//
//   1. EnsureInit(aircraft):
//        a. If aircraft changed since last call -> destroy old clone, reset.
//        b. If already initialized -> return.
//        c. Get SceneSingleton<HUDAppManager>.i; if null, log throttled
//           warning and return (retry next frame).
//        d. Enumerate HUDApp children (including inactive). Find first
//           active Bearing; if none, use the first inactive Bearing with
//           a warning.
//        e. Reflect Bearing.bearing (TextMeshProUGUI). If null, warn and
//           return (retry next frame).
//        f. Dump diagnostic info: bearing/TMP active flags, ancestor chain
//           (up to 10 levels), canvas state.
//        g. Instantiate a clone under the bearing text's parent.
//        h. Rename to "AutoLevel_AutopilotText".
//        i. Set text "AUTOPILOT", enabled = false.
//        j. overflowMode = Overflow, alignment = Center.
//        k. sizeDelta.x = max(source.x * 2, 150) to fit one line.
//        l. localPosition = (0, 100, 0) - positioned above parent origin.
//        m. If the clone ended up inactive in hierarchy, try reparenting to
//           the nearest active ancestor.
//        n. Mark initialized, log final parent/pos/active state.
//
//   2. SetActive(bool):
//        Toggle autopilotText.enabled. No-op if EnsureInit hasn't succeeded.
//        Logs on every state change (can be noisy if called every frame
//        with alternating values - only logs when state actually changes).
//
// ----------------------------------------------------------------------------
// FRAGILITY NOTES:
//
//   - Bearing.bearing is private [SerializeField] - reflection is required.
//     If renamed, EnsureInit logs "Bearing.bearing is null" and retries
//     every frame.
//
//   - The HUD hierarchy is searched via
//     HUDAppManager.GetComponentsInChildren<HUDApp>(true). If HUDAppManager
//     moves or Bearing is no longer a HUDApp subclass, the search fails and
//     the feature never initializes (logs throttled warnings).
//
//   - Physical3D HUD mode: the active Bearing may be absent; the code falls
//     back to the first inactive Bearing. The clone may inherit the
//     inactive parent and be invisible - the reparenting step (m) tries to
//     fix this by walking up to the nearest active ancestor.
//
//   - localPosition = (0, 100, 0) is calibrated against the bearing
//     display's parent. Earlier versions used anchoredPosition + (0, -40)
//     (below heading) and then (0, -40) local; the current value puts it
//     ~100 px above the parent origin. If it overlaps another element,
//     tune Y or set X.
//
//   - AoADisplay was previously used but it's plane-only. If you switch
//     back to AoA for fixed-wing-only HUD feedback, note that helicopters
//     will crash unless you add a null check.
//
//   - If the game changes TextMeshProUGUI to plain TextMeshPro (3D text),
//     the clone still works (both inherit TMP_Text), but font sizing may
//     differ and world-space vs screen-space positioning will be wrong.
//
// ----------------------------------------------------------------------------
// AIRCRAFT CHANGE HANDLING:
//
//   The clone is destroyed and recreated when the aircraft changes (respawn,
//   vehicle switch). Tracked via `lastAircraft`:
//     if (lastAircraft != aircraft) { DestroyClone(); lastAircraft = aircraft; }
//   DestroyClone() destroys the clone GameObject, nulls autopilotText,
//   resets `initialized = false` and `lastActiveState = false`.
//
//   EnsureInit is called from the orchestrator every frame; when
//   `initialized` is true it returns early (so the per-frame call is cheap).
//
// ----------------------------------------------------------------------------
// RETRY ON FAILURE:
//
//   EnsureInit is called every frame by the orchestrator. If
//   HUDAppManager isn't ready, or no Bearing is found, or Bearing.bearing
//   is null, it returns and tries again next frame. Failure logs are
//   throttled to once per second via `lastFailureLog`.
//
//   The old `initAttempted` flag that permanently disabled init after one
//   failure was removed - it caused the feature to never initialize if the
//   first call happened before the HUD spawned.
//
// ----------------------------------------------------------------------------
// TOGGLE BEHAVIOR:
//
//   Called from PlaneFlightAssist.Prefix and HeloFlightAssist.Prefix with
//   HudTextFeedback.SetActive(<assist engaged>). Both controllers can call
//   SetActive - last write wins, but they compute consistent states:
//
//     Plane: engaged = FlightAssistHeld() && !stalling && speed >= MinSpeed
//     Helo:  engaged = FlightAssistHeld() && !stalling && speed >= MinSpeed
//
//   EnsureInit is called from the orchestrator (PlayerFlightAssistPatch)
//   every frame, before either controller, so the label exists before any
//   SetActive call.
// ============================================================================

using AutoLevel;
using HarmonyLib;
using TMPro;
using UnityEngine;

public static class HudTextFeedback
{
    private static TextMeshProUGUI autopilotText;
    private static bool initialized;
    private static Aircraft lastAircraft;
    private static float lastFailureLog;

    public static void EnsureInit(Aircraft aircraft)
    {
        if (aircraft == null)
            return;

        if (lastAircraft != aircraft)
        {
            DestroyClone();
            lastAircraft = aircraft;
        }

        if (initialized)
            return;

        bool canLog = Time.time - lastFailureLog > 1f;

        var manager = SceneSingleton<HUDAppManager>.i;
        if (manager == null)
        {
            if (canLog)
            {
                lastFailureLog = Time.time;
                Dbg.Info("[HudTextFeedback] HUDAppManager not found yet");
            }
            return;
        }

        Bearing bearing = null;
        Bearing inactiveBearing = null;
        var apps = manager.GetComponentsInChildren<HUDApp>(true);
        foreach (var app in apps)
        {
            if (app is Bearing b)
            {
                if (b.gameObject.activeInHierarchy)
                {
                    bearing = b;
                    break;
                }
                else if (inactiveBearing == null)
                    inactiveBearing = b;
            }
        }

        // Physical3D HUD mode has no active Bearing; fall back to inactive one.
        if (bearing == null)
        {
            if (inactiveBearing != null)
            {
                if (canLog)
                {
                    lastFailureLog = Time.time;
                    Dbg.Warn(
                        "[HudTextFeedback] Only INACTIVE Bearing found "
                            + "(likely Physical3D HUD mode). Using it anyway."
                    );
                }
                bearing = inactiveBearing;
            }
            else
            {
                if (canLog)
                {
                    lastFailureLog = Time.time;
                    Dbg.Warn($"[HudTextFeedback] Bearing not found. Total HUDApps: {apps.Length}");
                }
                return;
            }
        }

        var field = AccessTools.Field(typeof(Bearing), "bearing");
        var sourceText = field?.GetValue(bearing) as TextMeshProUGUI;
        if (sourceText == null)
        {
            if (canLog)
            {
                lastFailureLog = Time.time;
                Dbg.Warn("[HudTextFeedback] Bearing.bearing is null");
            }
            return;
        }

        Dbg.Info(
            $"[HudTextFeedback] Source: bearingActiveHierarchy={bearing.gameObject.activeInHierarchy} "
                + $"bearingActiveSelf={bearing.gameObject.activeSelf} "
                + $"tmpActiveHierarchy={sourceText.gameObject.activeInHierarchy} "
                + $"tmpActiveSelf={sourceText.gameObject.activeSelf} "
                + $"tmpEnabled={sourceText.enabled}"
        );

        var anc = sourceText.transform;
        int depth = 0;
        while (anc != null && depth < 10)
        {
            Dbg.Info(
                $"[HudTextFeedback] Anc[{depth}]: name={anc.name} "
                    + $"activeSelf={anc.gameObject.activeSelf} "
                    + $"activeInHierarchy={anc.gameObject.activeInHierarchy}"
            );
            anc = anc.parent;
            depth++;
        }

        var canvas = sourceText.canvas;
        if (canvas != null)
        {
            Dbg.Info(
                $"[HudTextFeedback] Canvas: name={canvas.name} "
                    + $"enabled={canvas.enabled} renderMode={canvas.renderMode} "
                    + $"sortingOrder={canvas.sortingOrder} "
                    + $"canvasActive={canvas.gameObject.activeInHierarchy}"
            );
        }

        var clone = Object.Instantiate(sourceText.gameObject, sourceText.transform.parent);
        clone.name = "AutoLevel_AutopilotText";

        autopilotText = clone.GetComponent<TextMeshProUGUI>();
        if (autopilotText == null)
        {
            Dbg.Warn("[HudTextFeedback] Clone missing TextMeshProUGUI");
            Object.Destroy(clone);
            return;
        }

        autopilotText.text = "AUTOPILOT";
        autopilotText.enabled = false;
        autopilotText.enableAutoSizing = false;
        autopilotText.fontSize = sourceText.fontSize * 0.65f;

        // "AUTOPILOT" is ~2x longer prevent wrapping.
        autopilotText.overflowMode = TextOverflowModes.Overflow;
        autopilotText.alignment = TextAlignmentOptions.Center;

        // Same parent and position on every aircraft
        var rect = clone.GetComponent<RectTransform>();
        clone.transform.SetParent(canvas.transform, false);

        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.sizeDelta = new Vector2(
            Mathf.Max(sourceText.rectTransform.sizeDelta.x * 2f, 150f),
            sourceText.rectTransform.sizeDelta.y
        );
        rect.anchoredPosition = new Vector2(0f, 100f); // above screen center
        rect.localScale = Vector3.one;
        rect.localRotation = Quaternion.identity;

        Dbg.Info(
            $"[HudTextFeedback] worldPos={rect.position} alpha={autopilotText.color.a} "
                + $"fontSize={autopilotText.fontSize}"
        );

        initialized = true;
        Dbg.Info(
            $"[HudTextFeedback] Initialized. parent={clone.transform.parent?.name} "
                + $"pos={rect?.localPosition} activeInHierarchy={clone.gameObject.activeInHierarchy}"
        );
    }

    private static void DestroyClone()
    {
        if (autopilotText != null)
        {
            Object.Destroy(autopilotText.gameObject);
            autopilotText = null;
        }
        initialized = false;
    }

    public static void SetActive(bool on)
    {
        if (!initialized || autopilotText == null)
            return;
        if (autopilotText.enabled == on)
        {
            return;
        }
        autopilotText.enabled = on;
        Dbg.Info(
            $"[HudTextFeedback] SetActive: {on} "
                + $"enabled={autopilotText.enabled} "
                + $"activeInHierarchy={autopilotText.gameObject.activeInHierarchy} "
                + $"activeSelf={autopilotText.gameObject.activeSelf}"
        );
    }
}
