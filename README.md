# BoneForge

A Dalamud ImGui plugin (**API 15 / .NET 10**) for **Final Fantasy XIV** with a companion Web Studio. Combines a 3D Model Viewer, expansion-filtered NPC & Demi-Human browser, Body Mod smallclothes/skin injection, and per-NPC **Glamourer** overrides with cutscene-safe animation preservation.

---

## Installation & Updates

### Dalamud Plugin Repository (Recommended)
1. In-game, open `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Add this URL, click **+**, and **Save**:
   ```text
   https://raw.githubusercontent.com/realricherich/BoneForge/main/public/repo.json
   ```
3. Open `/xlplugins` (**All Plugins**), search **BoneForge**, and click **Install**.
4. Type `/boneforge` in chat to open the window.

### Drop-In Update (Manual Zip)
If you prefer a manual install or drop-in update, download [`BoneForge.zip`](https://raw.githubusercontent.com/realricherich/BoneForge/main/BoneForge/devPlugin/BoneForge.zip) (or use **Download Drop-In Plugin (.zip)** in the Web Studio) and extract the `BoneForge/` folder into `%appdata%\XIVLauncher\devPlugins\` (or `~/.xlcore/devPlugins/` on Linux), overwriting any existing files, then enable **Dev Plugins** in `/xlsettings` (or `/xldev`).

---

## Features

- **3D Model Viewer & NPC Browser (Main Tab)**
  - Expansion filter (`ARR 2.x` – `Dawntrail 7.x`) and category filter (`Live Scene`, `Bosses`, `Demi-Humans`, `Normal NPCs`).
  - Per-part visibility toggles (`Body`, `Face`, `Hair`, `Head`, `Top`, `Gloves`, `Bottoms`, `Shoes`, `Accessories`).
  - Live preview of applied Body Mods, smallclothes, and Glamourer designs right inside the viewport.

- **Body Mods, Smallclothes & Human Conversion**
  - One-click **Bibo+**, **YAS**, **IVCS2**, **TBSE**, and **Gen3** kits, plus `.pmp`, `.ttmp2`, `.mdl`, `.tex`, `.sklb`, and `.json` import.
  - Injects body textures (`b0001`) and smallclothes gear (`e0000`) onto NPCs and Demi-Humans across all 26 playable adult and child race bases (`c0101`–`c1801`).
  - Optional live Penumbra skeleton/file swaps and Glamourer `ModelId = 0` conversion via IPC.

- **Glamourer NPC Profiles & Cutscene Animation Fix**
  - Auto-populates saved designs from `pluginConfigs/Glamourer/designs/` so you can pick and apply them without manual copying.
  - Saves per-NPC profiles targeting any NPC or Demi-Human (including characters missing from Glamourer's built-in list) across zones, GPose, and cutscenes.
  - Keeps native `.pap`/`.tmb` animation datapaths (`chara/demihuman/dXXXX/...`, `chara/monster/mXXXX/...`) while also supporting human emotes, poses, and dances.
  - Prevents skeleton skewing during custom cutscene animations by remapping Havok bone bindings by name, respecting active Havok skeleton mappers, and stabilizing bone translations, scales, and rest-pose orientations.

- **Read-Only CustomizePlus Reporting**
  - Displays whichever active profile **CustomizePlus** reports for the current target without modifying or overwriting CustomizePlus profiles.
