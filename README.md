**Important update; due to recent file restructuring, the old repo path does not work anymore! Change to the new one listed below.**

# BoneForge

A Dalamud ImGui plugin (**API 15 / .NET 10**) for **Final Fantasy XIV** with a companion Web Studio.

---

## About

BoneForge lets you preview FFXIV bosses, Demi-Humans, and story NPCs in a live 3D viewer, swap Body Mods and Human race rigs via Penumbra and Glamourer IPC, save per-NPC appearance and race datapath overrides, keep Demi-Human or Human cutscene animations working cleanly, and scan Penumbra collections for skeleton or animation issues.

---

## Active Features

- **Model Viewer**
  - Browse live scene actors, bosses, Demi-Humans, and normal NPCs with search, category, and expansion (`ARR 2.x` – `Dawntrail 7.x`) filters.
  - Toggle individual model parts (`Body`, `Face`, `Hair`, `Head`, `Top`, `Gloves`, `Bottoms`, `Shoes`, `Accessories`) and preview Body Mods (`Bibo+`, `YAS`, `IVCS2`, `TBSE`, `Gen3`), smallclothes (`e0000`), and skin textures in real time.
  - Inspect native and injected bones (`Move`, `Rotate`, `Scale`, parent attachment, child sync) and convert Demi-Humans to playable Human bases (`c0101`–`c1801`).

- **NPC Profiles & Datapath Race Swapper**
  - Auto-populates saved designs from `pluginConfigs/Glamourer/designs/` and detects active Body Mod kits from Glamourer and Penumbra (`Bibo+` / `TBSE` defaults).
  - Applies saved designs across zones, GPose, and cutscenes—including Demi-Humans and NPCs missing from Glamourer's built-in list.
  - Simple **Demi-Human Animations** vs **Human Animations** toggle to translate native/cutscene motions onto Human rigs without skeleton skewing.
  - **Saved Profile View**: edit **Selectable Parent Bones** on saved bone rules via dropdown, and use the **Datapath Race Swapper** dropdown (e.g., Midlander Female, Elezen Male Child) to redirect skeleton/head datapaths cleanly through Penumbra.
  - Supports `.pmp`, `.ttmp2`, `.zip`, `.mdl`, `.tex`, `.sklb`, and `.json` custom file imports.

- **Customize+ Assignments**
  - Penumbra Collection Group Assignments-style 2-pane interface: select a Customize+ profile on the left to highlight all assigned groups in green on the right, or click/drag profiles onto any race, clan, gender, PC/NPC, Children (NPC), Elderly (NPC), Minion, Mount, Fashion Accessory, or Untargetable Model tile.
  - Assign individual Minions, Mounts, Fashion Accessories, or Untargetable scene objects to their own Race & Gender group or Customize+ profile, with direct Havok pose fallback when Customize+ IPC declines non-character rigs.

- **Mod & Animation Diagnostics**
  - Scans enabled mods in the active or selected Penumbra collection across `.pap`, `.sklb`, `.skp`, `.mdl`, `.phyb`, `.pbd`, `.tmb`, and mod manipulations to flag missing bones, corrupt Havok/MDL data, or cross-race conflicts.

- **Settings**
  - Configure general Boneforge behavior (auto-apply, animation/facial translation, target following, bone overlay, diagnostics auto-scan) alongside Glamourer, Penumbra, and Customize+ integration toggles and IPC tools.

---

## Installation & Updates

### Dalamud Plugin Repository (Recommended)
1. In-game, open `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Add this URL, click **+**, and **Save**:
   ```text
   https://raw.githubusercontent.com/realricherich/BoneForge/main/latest/repo.json
   ```
3. Open `/xlplugins` (**All Plugins**), search **BoneForge**, and click **Install**.
4. Type `/boneforge` in chat to open the window.

### Drop-In Update (Manual Zip)
Download [`latest.zip`](https://raw.githubusercontent.com/realricherich/BoneForge/main/latest/latest.zip) and extract its contents into `%appdata%\XIVLauncher\devPlugins\BoneForge\` (or `~/.xlcore/devPlugins/BoneForge/` on Linux), overwriting any existing files, then enable **Dev Plugins** in `/xlsettings` (or `/xldev`).
