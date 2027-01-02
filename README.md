**Important update:** Due to recent file restructuring, the old repo path no longer works. Please update your custom repository URL to the new one listed below.

# BoneForge

A Dalamud ImGui plugin (**API 15 / .NET 10**) for **Final Fantasy XIV** with a companion Web Studio.

Type `/boneforge` in-game to open the main window (**Boneforge**).

---

## What BoneForge Does

BoneForge connects **Penumbra**, **Glamourer**, and **Customize+** to give you automatic NPC overrides, group-based Customize+ stacking across characters and non-character objects, Demi-Human to Human skeleton/animation conversion, a live 3D Model Viewer, Penumbra animation diagnostics, and optional dynamic cutscene camera framing.

---

## Active Features by Tab

### 1. NPC Profiles
- **Glamourer Design Integration**: Automatically loads saved designs from `pluginConfigs/Glamourer/designs/`, detects active Body Mod kits (`Bibo+`, `YAS`, `IVCS2`, `TBSE`, `Gen3`, `Vanilla`), and keeps linked NPC profiles synced live.
- **Per-NPC Auto-Apply**: Applies saved appearances, gear, skeletons, and custom files automatically across zones, GPose, and cutscenes—including Demi-Humans and NPCs missing from Glamourer's default list.
- **Granular Filters**: Filter each profile by actor type (`Event NPCs`, `Battle NPCs`, `Cutscene Actors`, `Players`) and form scope (`All Forms`, `Humanoid Only`, `Non-Humanoid Only`), with toggles for applying gear, appearance, and native motion translation.
- **Datapath Race Swapper & Parent Bones**: Redirect skeleton/head datapaths via the **Datapath Race Swapper** dropdown (e.g., Midlander Female, Elezen Male Child) through Penumbra and remap **Selectable Parent Bones** cleanly without skeleton skewing.
- **Custom Mod Imports**: Import `.pmp`, `.ttmp2`, `.zip`, `.mdl`, `.tex`, `.sklb`, and `.json` files directly into profiles.

### 2. Customize+ Assignments
- **2-Pane Group Grid**: Select a Customize+ profile on the left to highlight its assigned groups in green on the right, or click/drag profiles onto **Race**, **Clan**, **Gender**, **PC / NPC**, **Children (NPC)**, **Elderly (NPC)**, **Minions**, **Mounts**, **Fashion Accessories**, and **Others** (untargetable objects).
- **Multi-Profile Priority Stacking**: Layer multiple matching Customize+ group rules together in priority order (applying only templates that are actually enabled on each profile), while yielding cleanly to active native profiles and the Customize+ Template Editor.
- **Live Controls**: Toggle **Apply Now** / **Revert All** without losing assignments, `Shift+Click` group tiles to temporarily pause or restore them, mask profile names with short IDs via **Incognito Mode**, and optionally preserve original pre-Glamourer gender when matching groups.
- **Direct Pose Fallback**: Applies saved Customize+ bone transforms directly during rendering for Minions, Mounts, Fashion Accessories, and other non-character rigs.

### 3. Model Viewer
- **Scene & Catalog Browser**: Browse live scene actors, bosses, Demi-Humans, and Normal NPCs across `ARR 2.x` – `Dawntrail 7.x` with search and category filters, plus **Follow Target** to track your in-game or GPose target automatically.
- **Live 3D Preview**: Toggle individual slots (`Body`, `Face`, `Hair`, `Head`, `Top`, `Gloves`, `Bottoms`, `Shoes`, `Accessories`) and preview Body Mods, smallclothes (`e0000`), and skin textures in real time.
- **Skeleton & Bone Tools**: Inspect native and injected bones, adjust transforms (`Move`, `Rotate`, `Scale`, parent attachment, child sync), and convert Demi-Human rigs onto playable Human bases (`c0101`–`c1801`).

### 4. Mod & Anim Diagnostics
- **Collection Scanner**: Scans enabled mods and Penumbra manipulations (`Est`, `Atch`, `Rsp`, `Imc`, `Eqp`, `Eqdp`, `Gmp`) in the active or target collection across `.pap`, `.sklb`, `.skp`, `.mdl`, `.phyb`, `.kdb`, `.pbd`, `.bnmb`, `.tmb`, `.eid`, `.avfx`, `.mtrl`, `.tex`, `.shpk`, and `.scd` files.
- **Issue Reporting**: Flags missing bones, corrupt Havok/MDL/physics files, cross-race conflicts, and Penumbra plugin notices with severity filters (`Errors`, `Warnings`, `Info`) and search.

### 5. Settings & Miscellaneous Fixes
- **Dynamic Camera for Cutscenes** *(Miscellaneous Fixes)*:
  - Automatically pans stationary cutscene shots to fit the active speaker's (or closest stationary subject's) full top half—head, face, chest, and waist—accounting for Penumbra height mods (`0–255`), Customize+, and BoneForge scaling, while skipping Demi-Humans/Monsters and yielding when the camera moves.
  - **Cinematic Camera**: Continuously tracks the main subject's motion and frames as many visible humanoid subjects together as possible without cutting off top halves.
  - **Dynamic Pan Time** & **Pan Smooth Time (`0.00–10.00 s`)**: Scale pan speed automatically by dialogue length or set a manual smooth pan duration.
- **Core & Integration Toggles**: Dedicated settings sections for **BoneForge Core & UI**, **Glamourer**, **Penumbra**, and **Customize+** (auto-apply, live sync, Bone-Safe / Cutscene-Safe modes, temp mod cleanup, one-click IPC refresh, and separate reset controls for settings vs. Customize+ groups).

---

## Installation & Updates

### Dalamud Plugin Repository (Recommended)
1. In-game, open `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Add this URL, click **+**, and **Save**:
   ```text
   https://raw.githubusercontent.com/realricherich/BoneForge/main/latest/repo.json
   ```
3. Open `/xlplugins` (**All Plugins**), search **BoneForge**, and click **Install**.
4. Type `/boneforge` in chat to open the plugin window.

### Manual Drop-In Install
Download [`latest.zip`](https://raw.githubusercontent.com/realricherich/BoneForge/main/latest/latest.zip) and extract its contents into `%appdata%\XIVLauncher\devPlugins\BoneForge\` (or `~/.xlcore/devPlugins/BoneForge/` on Linux), overwriting any existing files, then enable **Dev Plugins** in `/xlsettings` (or `/xldev`).
