# Changelog

Quick tl;dr of changes across BoneForge releases.

## v1.1.9.6
- Fixed Customize+ live template reflection missing public propagation and child-scaling fields (`PropagateTranslation`, `PropagateRotation`, `PropagateScale`, `ChildScalingIndependent`), which caused parent bone scaling/rotation/translation not to propagate to child facial/body bones.
- Fixed root `DrawObject` scaling persistence between frames so full-body/root transforms match direct Customize+ profile application cleanly without post-render resets.
- Removed template/profile enumeration file limits on disk fallback.

## v1.1.9.5
- Fixed ImGui text corruption when toggling Customize+ Incognito Mode.
- Fixed Customize+ face/body skewing on NPCs and UI screens, and matched saved Customize+ templates directly (root scaling, child bones, and propagation) across all windows.
- Lowered **Others** (`untargetable`) priority beneath **Base** and **Player** groups.
- Enforced a single highest-priority Customize+ profile per character so named Customize+ profiles aren't doubled up or overridden.
- Added actor-type and form-scope filters to saved Glamourer NPC profiles.
- Moved **Reset Settings to Default** under **BoneForge Core & UI**, and updated Customize+ **Revert All** to temporarily unload profiles until **Apply Now**.
- Fixed periodic 1-second frame hitches caused by Customize+ sync checks.
- Fixed crashes during character redraws and cutscene transitions.
- Fixed Customize+ profiles failing to apply to NPCs with custom faces or model IDs (e.g., Sphene), duplicating in cutscenes, or differing between cutscenes and gameplay.
- Fixed Auto-Follow Live Target tracking displaying the wrong NPC instead of the active target.
- Disabled BoneForge Customize+ profile application on any model currently being edited in Customize+'s template editor so edits don't double up.

## v1.1.9.4
- Lowered BoneForge Customize+ group priority so native named Customize+ profiles take precedence, and respected paused/disabled Customize+ settings.
- Renamed untargetable fallback to **Others**, improved original pre-Glamourer gender detection, and added a toggle for it in Settings.
- Fixed pose pollution, jitter, and skewing on directly injected fallback models.

## v1.1.9.3
- Added **Incognito Mode** in the Customize+ tab to mask profile names with short IDs.

## v1.1.9.2
- Added Customize+ group assignments for PCs, NPCs, children, elderly, minions, mounts, fashion accessories, and others with live sync and Shift+Click pause/restore.
- Enabled Customize+ and NPC profiles on invalid-flagged actors, clean unloads when disabling integrations, and a confirmation popup on **Clear All Groups**.
- Fixed frame stutters and brightness flicker during injection sync.

## v1.1.7.0 – v1.1.8.0
- Added the **Settings** tab, reordered **Model Viewer**, and updated the window title to `Boneforge`.
- Added the **Datapath Race Swapper** and expanded diagnostics.

## v1.1.5.0 – v1.1.6.0
- Fixed skeleton hierarchy, demi-human `.sklb` loading, bone positioning, and 3D preview rendering.
- Improved character creation tracking and default bone application.

## v1.1.4.0
- Added **Mod & Animation Diagnostics**, fixed Penumbra mod detection, and improved facial and cutscene animation translation.

## v1.0.0.0 – v1.1.3.0
- Launched BoneForge with Penumbra/Glamourer NPC overrides, cutscene bone fixes, and repository packaging.
