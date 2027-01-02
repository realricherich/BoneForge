# Changelog

Quick summary of changes across BoneForge releases.

## v1.1.9.7
- Added **Dynamic Camera for Cutscenes** (with **Cinematic Camera**, **Dynamic Pan Time**, and **Pan Smooth Time**) in Settings.
- Added multi-profile Customize+ priority stacking.
- Fixed Customize+ disabled template handling, rig-fix scaling, and re-application after closing the Template Editor.
- Fixed NPC skeleton skewing when exiting cutscenes or sharing Penumbra collections.
- Fixed 3D Model Viewer errors, duplicate Glamourer import entries, and false invalid-skeleton diagnostics.

## v1.1.9.6
- Fixed Customize+ live template propagation and full-body root scaling.
- Removed template/profile file count limits on disk fallback.

## v1.1.9.5
- Fixed ImGui text corruption when toggling Customize+ **Incognito Mode**.
- Fixed face/body skewing, duplicate applications in cutscenes, and missing profiles on custom NPCs (e.g., Sphene).
- Enforced single highest-priority Customize+ profile matching per character, lowered **Others** priority beneath **Base**/**Player**, and paused overrides while editing in Customize+'s Template Editor.
- Added actor-type and form-scope filters to Glamourer NPC profiles, moved **Reset Settings to Default** under **BoneForge Core & UI**, and updated Customize+ **Revert All** to hold unloaded state until **Apply Now**.
- Fixed 1-second sync hitches, redraw/cutscene crashes, and **Auto-Follow** target mismatches.

## v1.1.9.4
- Lowered BoneForge Customize+ group priority below native named profiles and respected paused/disabled Customize+ states.
- Renamed untargetable fallback to **Others**, improved pre-Glamourer gender detection, and added a toggle for it in Settings.
- Fixed pose pollution, jitter, and skewing on directly injected models.

## v1.1.9.3
- Added **Incognito Mode** in the Customize+ tab to mask profile names with short IDs.

## v1.1.9.2
- Added Customize+ group assignments for PCs, NPCs, children, elderly, minions, mounts, fashion accessories, and others with live sync and `Shift+Click` pause/restore.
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
- Initial BoneForge release with Penumbra/Glamourer NPC overrides, cutscene bone fixes, and repository packaging.
