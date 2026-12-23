# Changelog

Quick overview of changes across BoneForge commits and releases.

## v1.1.9.3
- **Customize+ Incognito Mode**: Added an **Incognito Mode** toggle button in the Customize+ tab to display profiles by their assigned group names instead of their given names.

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
