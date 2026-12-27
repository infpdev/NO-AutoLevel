<p align="center">
  <img src="AutoLevel.png" alt="AutoLevel Icon" width="256" height="256">
</p>

<h1 align="center">AutoLevel</h1>

A BepInEx plugin for **Nuclear Option** that automatically levels your aircraft (fixed-wing and helicopter) by gently correcting pitch and roll while you fly.

I know there are better autopilot mods out there, but I wanted something simpler for one specific job: flying low while attacking ships. I didn't need waypoints, altitude hold, or course following. I just wanted a wing-leveler I could toggle on while lining up on a target, so I can focus on the attack instead of constantly trimming the nose back to level. So I made this. It does one thing, and it does that one thing well.

---

<p align="center"><b>Video Tutorial</b></p>

<p align="center">
  <a href="https://youtu.be/wvwVR6SANao">
    <img src="https://img.youtube.com/vi/wvwVR6SANao/maxresdefault.jpg" width="70%" style="max-width: 800px;" alt="AutoLevel Video Tutorial">
  </a>
</p>

## What it does

When you engage AutoLevel, it levels your aircraft (flight path and wings) and holds it there while you fly.

- **Fixed-wing**: levels the plane smoothly and quickly, no stick chatter. On final approach (gear down, low altitude, near a runway) it switches to a gentle descent so the nose stays slightly up for the flare.
- **Helicopter**: levels the nose or the flight path depending on your speed. Above 150 km/h it levels the flight path; below that it levels the nose. That way it feels natural whether you're cruising or hovering.

It doesn't engage when on the ground (below 0.25 m radar altitude).

## Installation

### Method 1: BepInEx (manual)

1. Install **BepInEx 5** for Nuclear Option.
2. Download `AutoLevel.dll` from the [latest release](https://github.com/infpdev/NO-AutoLevel/releases/latest/download/AutoLevel.dll).
3. Drop it into: `<Nuclear Option>\BepInEx\plugins\`
4. Launch the game.

### Method 2: NOMM (Nuclear Option Mod Manager)

1. Open **NOMM**.
2. Search for **Auto Level** and click **Install**.
3. NOMM handles placement and updates automatically.

AutoLevel will be listed in the NOMNOM registry soon, so you can install it directly from there once it's available.

## Usage

AutoLevel adds two rebindable actions to the game's native controls menu:

| Action | Default key | Behaviour |
|---|---|---|
| **AutoLevel Hold** | `2` | Hold to engage while pressed |
| **AutoLevel Toggle** | `Alt + 2` | Press to latch on/off |

Both appear in **Settings → Control Bindings → Flight Controls** and can be rebound like any other game action.

### Engaging

- **Hold mode**: hold `2` and the assist runs as long as you hold it. Release to disengage.
- **Toggle mode**: press `Alt + 2` to latch on. Press again to latch off.

While active, an **AUTOPILOT** label appears on your HUD.

### Auto-disengage

The assist disengages and clears the latch when any of these are true:

- Speed below **150 km/h** (planes) or **10 km/h** (helicopter)
- Radar altitude below **0.25 m** (planes only)

## Helicopter modes

Helicopters automatically switch between two leveling modes based on airspeed:

| Speed | Mode | What it levels |
|---|---|---|
| **> 150 km/h** | **PATH** | Flight-path angle |
| **< 150 km/h** | **NOSE** | Nose pitch angle |

This makes the assist feel natural across the whole speed range - path leveling at cruise, nose leveling when hovering or transitioning.

## Fixed-wing modes

Planes have two leveling modes, switched automatically:

| Situation | Mode | What it targets |
|---|---|---|
| Cruise / normal flight | **LEVEL** | Flight-path angle → 0 |
| Landing approach | **LANDING** | Vertical speed → -1 m/s |

**When does landing mode trigger?**

The assist looks for four conditions every frame:

- Landing gear is down
- Radar altitude between 0.25 and 150 m
- Near an airbase
- Within 2500 m of a landing runway

When all four are true, the pitch target shifts from "keep the flight path level" to "descend at 1 m/s". The nose ends up slightly up because of natural angle of attack at that descent attitude.

Landing mode is a heuristic. It does not use the game's own "cleared for landing" flag, which requires you to stay inside a straight-in glideslope cone and flips off if you deviate. This means it works for both planes and VTOLs, and doesn't punish you for skipping the textbook approach. The trade-off: a low pass over an airbase with gear down will trigger landing mode even if you aren't actually landing.

## Troubleshooting

**Assist doesn't engage**
Make sure your speed is above the minimum (150 km/h fixed-wing, 10 km/h heli).

**Landing mode doesn't trigger**
Make sure gear is down, you're below 150 m radar altitude, and you're within 2500 m of a runway. Check the log for `[LandingAssistGate] landing approach: ...` or `[LandingAssistGate] landing rejected: <reason>` to see which condition is failing.

**Debug logging**
Press **F10** to toggle debug logging on/off. Useful when reporting an issue - include the `[AutoLevel]` lines from `BepInEx\LogOutput.log`.


## Architecture

```text
AutoLevel/
│
├── AutoLevel.csproj                  # Project file, references game DLLs + BepInEx, copies built DLL to plugins/
├── AutoLevel.png                     # Mod icon (used by NOMM)
├── infpdev.autolevel.json            # NOMNOM manifest (mod id, description, artifact hashes)
├── buildAutoLevel.ps1                # Runs dotnet build then prints the DLL's SHA-256
├── README.md                         # This file
│
├── Plugin.cs                         # BepInEx entry point, Harmony bootstrap, key handling, F10 debug toggle
├── KeyActionPatch.cs                 # Registers AutoLevel Hold/Toggle as Rewired actions in the native controls menu
├── FlightAssistPatch.cs              # Harmony patch on Aircraft.FilterInputs; routes to plane or heli controller
├── PlaneLevelOutPatch.cs             # Fixed-wing pitch + roll controller (with landing mode)
├── HeliLevelOutPatch.cs              # Helicopter pitch + roll controller (PATH above 150 km/h, NOSE below)
├── LandingAssistGate.cs              # Detects "aircraft on landing approach" (gear down, low alt, near a runway)
├── HudText.cs                        # On-screen AUTOPILOT label, cloned from the game's Bearing readout
└── Debug.cs                          # Debug log toggle + Info/Warn/Error wrappers
```

## Contributing

The game updates, and when it does, mods break. Every source file in this repo carries a documentation header that lists the exact game classes, fields, and methods that file depends on, plus what happens if any of them are renamed or removed (usually a graceful fallback, sometimes a hard compile error that needs a re-patch).

If an update breaks something, here's the workflow:

1. Open the file that's misbehaving (for example `PlaneLevelOutPatch.cs` if fixed-wing leveling stops working).
2. Read its header. Find the "GAME CLASSES THIS FILE DEPENDS ON" section. It points to the specific class, field, or method that file reads.
3. Decompile `Assembly-CSharp.dll` with **ILSpy** (or any other .NET decompiler) and check whether those members still exist, still have the same names, and still have compatible types.
4. If something moved, renamed, or was removed, update the dependency list in that file's header and patch the code to match.
5. Rebuild. If the header is now accurate to the new game version, future breakages will be easier to diagnose.

The "WHY THESE DEPENDENCIES EXIST" sections in each header also explain what happens if each dependency is missing, so you can tell at a glance whether a failure is graceful or a hard crash. If you fix something, please update the header too so the next person has the same map you did.

## Credits

### AH-16N Little Owl - Rewired action registration pattern

The approach for registering custom Rewired actions in `KeyActionPatch.cs` (reflecting on `InputAction` private fields, using `AddAction` and a pre-init `ActionElementMap` with `elementIdentifierId = -1`) was adapted from the **AH-16N Little Owl** mod by the Talon One Fighter Squadron.

- **Repository:** https://github.com/Talon-One-Fighter-Squadron/AH-16N-Little-Owl
- **License:** No explicit license file was found in the repository at the time of writing. This credit is given as a courtesy and to avoid any ambiguity about the origin of the pattern.
- **What was used:** Only the Rewired action registration logic. No assets, models, or other code from AH-16N Little Owl are included in AutoLevel.