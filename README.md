# BoneForge — Dalamud Model Viewer, Body Mod & Glamourer NPC Injector

BoneForge is a C# Dalamud ImGui plugin (targeting **Dalamud API Level 15 / .NET 10**) for **Final Fantasy XIV** with a companion Web Studio. It combines a 3D Model Viewer, an expansion-filtered directory of bosses, Demi-Humans, and normal story NPCs, live Body Mod smallclothes & skin texture injection, and auto-populated per-NPC **Glamourer** profile overrides with native animation datapath preservation, human animation support, and read-only **CustomizePlus** status reporting.

## Dalamud Third-Party Plugin Repository

Add the following third-party plugin repository URL in Dalamud to install and update **BoneForge** directly in-game:

```text
https://raw.githubusercontent.com/realricherich/BoneForge/main/public/repo.json
```

1. Open `/xlsettings` in-game and switch to the **Experimental** tab.
2. Scroll to **Custom Plugin Repositories**, paste the repository URL above, click **+**, and click **Save**.
3. Open `/xlplugins` (**All Plugins**), search for **BoneForge**, and install it.
4. Run `/boneforge` in chat to open the plugin window.

## Direct Drop-In Installation (Prebuilt DevPlugin)

A compiled drop-in plugin folder is also available in `BoneForge/devPlugin/BoneForge/` (and `public/devPlugin/BoneForge/`):
- `BoneForge.dll`
- `BoneForge.deps.json`
- `BoneForge.json`

1. Copy the **`BoneForge/`** folder into your XIVLauncher dev plugins directory:
   ```
   %appdata%\XIVLauncher\devPlugins\BoneForge\
   ```
   *(On Linux / XIVLauncher.Core: `~/.xlcore/devPlugins/BoneForge/`)*
2. In-game, open `/xlsettings` → **Experimental** → ensure **Enable Dev Plugins** is enabled, or open `/xldev` → **Dev Plugins** and enable **BoneForge**.
3. Run `/boneforge` in chat to open the plugin window.

## Current Features

- **Model Viewer & Unified NPC Directory (Main Tab)**:
  - Opens directly on the **Model Viewer** tab with an embedded searchable NPC browser alongside the 3D viewport.
  - Filters by **FFXIV Expansion** (`All Expansions`, `A Realm Reborn 2.x`, `Heavensward 3.x`, `Stormblood 4.x`, `Shadowbringers 5.x`, `Endwalker 6.x`, `Dawntrail 7.x`) and category (`Live Scene`, `Bosses`, `Demi-Humans`, `Normal NPCs`).
  - Populates normal human NPCs, story characters, Demi-Humans (e.g., Meteion, Gaia, Pixies, Feo Ul, Ananta, Loporrit), and bosses, merging duplicate entries that share the same name.
  - Per-part visibility toggles (`Body`, `Face`, `Hair`, `Head`, `Top`, `Gloves`, `Bottoms`, `Shoes`, `Accessories`) and click-to-select 3D inspection.
- **Body Mods, Smallclothes Gear & Human Skeleton Conversion**:
  - One-click Body Mod kits (**Bibo+**, **YAS**, **IVCS2**, **TBSE**, **Gen3**) plus archive/file import for `.pmp`, `.ttmp2`, `.mdl`, `.tex`, `.sklb`, and CustomizePlus `.json`.
  - Automatically injects **body textures and smallclothes gear** (`b0001` body anatomy sections + `e0000` smallclothes gear) onto NPC and Demi-Human models whenever Body Mods or Human bones are applied, fitted cohesively onto all 26 playable adult and child race bases (`c0101`–`c1801`, including `c0104`, `c0204`, `c0504`, `c0604`, `c0704`, `c0804`, `c1304`, `c1404`).
  - Optional live Penumbra skeleton/file swap and Glamourer `ModelId = 0` conversion via IPC.
- **Auto-Populated Glamourer NPC Profiles (Native Datapaths & Human Animations)**:
  - Automatically scans your saved Glamourer designs folder (`pluginConfigs/Glamourer/designs/`) so you can pick and choose saved designs directly without manual copy/pasting.
  - Supports savable overwriting per-NPC profiles that target any NPC or Demi-Human (including characters omitted from Glamourer's native NPC list) across live zones, GPose, and cutscenes.
  - Preserves each converted NPC's native `.pap`/`.tmb` animation datapaths (`chara/demihuman/dXXXX/...` and `chara/monster/mXXXX/...`) while simultaneously supporting human emotes, poses, dances, and human-only animation fallbacks.
  - Remaps Havok `hkaAnimationBinding` track-to-bone indices by bone name onto the live Human skeleton so both native NPC animations and custom human animations play cleanly without twisted limbs or corrupted bones.
  - Reflects active Glamourer design gear slots, stains, customization, and attached Penumbra/Body Mods live inside the **Model Viewer**.
- **Read-Only CustomizePlus Reporting**:
  - Observes whichever active profile **CustomizePlus** reports for the live target without pushing, creating, or overwriting CustomizePlus profiles.
