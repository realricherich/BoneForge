# Changelog

Quick overview of changes across BoneForge commits and releases.

## v1.1.9.5
- **Customize+ Incognito ImGui Stack Fix**: Fixed toggling **Incognito Mode** in the Customize+ tab underflowing ImGui's global style color stack and corrupting Dalamud text until game restart.
- **Invalid/Face Parity & Customize+ UI Windows**: Fixed Customize+ Euler `(X, Y, Z)` rotation axes, stopped forcing RigFix scale clamping on vanilla profiles, matched `MainRootBone` (`n_root`) transforms, switched subtree propagation to exact Customize+ model-space matrix transforms (stopping NPC face/eye skewing), removed cross-partial body-to-face propagation, strictly gated `ChildScaling`, and preserved disk fork/rig-fix extensions (`RigFixes`, `Constraints`, `PropagationFalloff`) while following Customize+ settings across Character Select, Try-On, Character Window, Inspect, and Cards.
- **Untargetable Fallback Priority**: Moved the **Others** (`untargetable`) group strictly below **Base** and **Player** groups so broader or player-specific assignments always take precedence over untargetables.
- **Single Highest-Priority Profile Enforcement**: Fixed named NPC/cutscene target matching and UI fallback checks so base Customize+ profiles (including named characters) strictly override and block duplicate BoneForge temporary profiles or Direct Havok hooks.
- **Glamourer Actor-Type & Form-Scope Filters**: Added toggles on saved NPC profiles to restrict application by actor type (**Event NPC**, **Battle NPC**, **Cutscene**, **Player**) and **Form Scope** (**All Forms**, **Humanoid Only**, **Non-Humanoid Only**).
- **Settings & Customize+ Revert All**: Moved **Reset Settings to Default** under **BoneForge Core & UI** with a hover warning and confirmation modal, and made **Revert All** in Customize+ temporarily unload all active profiles until **Apply Now**.
- **Customize+ Sync Hitch Fix**: Cached disk templates, profile fork extensions, and raw IPC payloads per watcher revision and short-circuited unchanged live-sync checks to eliminate periodic 1-second frame hitches.

## v1.1.9.4
- **Customize+ Priority & Own Settings**: Applied BoneForge Customize+ group profiles at lower priority (`-10000`), followed Customize+'s own settings so named character profiles are never overwritten, and respected paused/disabled Customize+ profiles and plugin state.
- **Others Fallback & Original Gender Detection**: Renamed the untargetable group to **Others**, lowered its priority beneath matching race/gender groups, fixed original pre-Glamourer gender/race detection across GPose/cutscenes and cached characters, and added a **Preserve Original Pre-Glamourer Gender** toggle in Settings.
- **Exact ModelPose Parity & Animation Stability**: Bracketed direct fallback transforms with pre/post `RenderManager.Render` restoration so native Havok poses are never polluted between frames, fixed Customize+ Euler `(Y, X, Z)` axis order, removed sheared matrix decomposition in propagation, and synced cross-skeleton head/hair/accessory attachments without twitching or skewing.

## v1.1.9.3
- **Customize+ Incognito Mode**: Added an **Incognito Mode** toggle button in the Customize+ tab to rename profiles to their short IDs.

## v1.1.9.2
- **Customize+ Group Assignments**: Added a Penumbra-style two-pane tab to assign Customize+ profiles to PCs, NPCs, children, elderly, minions, mounts, fashion accessories, and untargetable models directly via groups, with live profile sync and Shift+Click pause/restore.
- **Direct Injection & Cleanup**: Enabled Customize+ and NPC profiles to apply even on actors flagged as invalid, unloaded affected models back to default when toggling off any plugin integration, and added a hover warning + confirmation popup to **Clear All Groups**.
- **Performance & Structure**: Split the plugin into modular assemblies (`Models`, `Externals`, `GameData`, `Api`, `Runtime`, `Windows`, `BoneForge`), throttled Customize+ IPC polling, and fixed redraw/Havok sync loops causing frame stutters and HDR brightness flicker.

## v1.1.7.0 – v1.1.8.0
- **Settings & UI Cleanup**: Added the **Settings** tab for BoneForge, Glamourer, Penumbra, and Customize+ toggles, moved **Model Viewer** next to Diagnostics, and simplified the window title to `Boneforge`.
- **Workflow & Versioning**: Removed redundant guardrails/redirections, added the **Datapath Race Swapper** selector and expanded diagnostics, updated `README.md`, and refined the 4-part version bumping and zip packaging scripts.

## v1.1.5.0 – v1.1.6.0
- **Skeleton & Preview Fixes**: Fixed skeleton bone hierarchy, native demi-human `.sklb` loading, bone positioning, and 3D preview rendering.
- **IPC Stability**: Improved character creation state tracking and default bone application for IPC-injected actors.

## v1.1.4.0
- **Diagnostics & Animations**: Added the **Mod & Animation Diagnostics** tab, fixed Penumbra mod detection, merged the race swapper into Model Viewer, and improved facial and cutscene animation translation.

## v1.0.0.0 – v1.1.3.0
- **Initial Release & Packaging**: Launched the BoneForge Dalamud plugin and companion app with Penumbra/Glamourer NPC overrides, cutscene bone fixes, plugin icon, and Dalamud custom repository update/zip packaging fixes.
