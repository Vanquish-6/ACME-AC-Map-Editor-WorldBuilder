# ACME WorldBuilder — User Guide

This guide explains how to install the app, create a project, move between tools, and export safely.

---

## What this application is

ACME WorldBuilder is a desktop editor for **Asheron's Call** client data. It supports two DAT modes:

- **Retail DAT projects**: full editor workflow with export to updated `client_*.dat` files.
- **Legacy pre-ToD DAT projects**: viewing, supported edits, and export to `cell.dat` / `portal.dat`. Monster Builder can add new models to supported Dark Majesty client archives.

Some tools also talk to a **MySQL world database** (weenies, creatures, export helpers).

---

## Requirements

- **Windows 10 or 11** is the primary supported platform (installers and updater). `WorldBuilder.Mac` and `WorldBuilder.Linux` exist for developers building from source.
- **.NET 8.0** runtime (the installer can prompt to install it).
- A **copy of the game's DAT folder** you are allowed to modify (always work on a copy).
- For **Weenie Editor**, **Monster Creator**, and some **export** options: a reachable **MySQL** server with your world's data, configured in **Settings**.

---

## First launch

The first startup can take noticeably longer than later runs. The app builds **caches** (textures, thumbnails, terrain-related data) that are stored on disk and reused afterward.

---

## Projects: what gets stored where

### Base DAT directory

When you **create** a project, you choose:

1. **Project name** and **folder** — this is where the `.wbproj` file lives (default parent folder is `Documents/ACME WorldBuilder/Projects` unless you changed it in Settings).
2. **Base DAT directory** — either:
   - a retail client folder with `client_cell_1.dat`, `client_portal.dat`, `client_highres.dat`, and `client_local_English.dat`, or
   - a legacy pre-ToD folder with `cell.dat` and `portal.dat`

The app detects the DAT mode automatically when you create the project.

The project file points at that DAT path and stores **SQLite** project data (terrain/dungeon edits, layers, history metadata, custom texture entries, and similar). It does **not** replace your DATs until you explicitly **export**.

### Opening a project

From the splash screen, pick a **recent** project or browse to a `.wbproj`. The app reloads the linked DATs and project database.

If the project points at a **legacy pre-ToD** DAT set, the app shows a legacy-mode banner. File → Export DATs writes `cell.dat` and `portal.dat`; tools that require retail data remain restricted.

---

## Main window overview

After a project loads you see the **main editor window**.

| Area | Purpose |
|------|--------|
| **Menu bar** | File operations, global Edit commands, navigation, **Landscape** tools (only when the landscape editor is active), and **Editors** (switch tools). |
| **Central area** | The active editor (landscape, dungeon, spell, etc.). |
| **Docking / tool windows** | Landscape and dungeon editors use dockable panels. Use **Windows** on the menu to show or hide panels. |

Most editors are switched from **Editors** in the menu. Landscape is the default when a project opens.

---

## When to use which editor

| Goal | Editor |
|------|--------|
| Terrain height, textures, roads, outdoor objects, landblocks | **Landscape Editor** |
| Indoor dungeon layout, room connections, surfaces, statics | **Dungeon Editor** |
| Spell definitions, icons, components | **Spell Editor** |
| Equipment spell sets | **Spell Set Editor** |
| Skill definitions and formulas | **Skill Editor** |
| Level / XP tables | **Experience Table Editor** |
| Health / stamina / mana formulas | **Vital Table Editor** |
| Character creation / heritage / starting areas | **Character Creation Editor** |
| Client UI layout tree (`LayoutDesc`) | **UI Layout Viewer** |
| Inspect or export a single **Setup** / **GfxObj** mesh | **Object Debug** |
| Edit **weenie** scalar properties in MySQL | **Weenie Editor** |
| Retexture creatures, mix-and-match parts, generate SQL | **Monster Creator** |

---

## Settings (important before DB-backed tools)

Open **File → Settings**.

- **Paths** — projects directory, defaults for new projects.
- **World database / MySQL** — host, port, database name, user, and password used by **Weenie Editor** and **Monster Creator** to list and save weenies. Use **Test Connection** where offered.
- **Graphics / landscape** — draw distance, overlays, camera, input.

If MySQL is not configured, database-backed editors will show a status message instead of data.

---

## Generate a landscape and towns

1. Open **Landscape Editor → Generate…**. Choose an area on the map. Try a small selection first. Enter a seed and keep it with the settings to reproduce a preview on the same DAT set.
2. Choose **Temperate**, **Desert**, **Wetlands**, **Alpine** or **Volcanic**. Expand **Customize terrain by height and moisture** to set the nine terrain choices. For a coastal marsh, start with Wetlands, adjust the low, wet terrain and lower the biome scale for smaller patches. To keep the nine terrain choices, moisture and scale, enter a name and click **Save as new biome**. Reuse it from **Starting palette** in this project, even with another seed or area.
3. Choose the number of settlements, size and minimum spacing in landblocks. Set spacing to 0 for automatic spacing. Enable buildings and roads as needed.
4. Select **Preview**. Gold markers show actual sites and pale lines show roads. If fewer sites fit, try closer spacing or a flatter, drier area. Check building counts before you apply.
5. **Apply** replaces base terrain within the selection and preserves the outer seam, terrain layers and dungeons. Existing objects are kept by default. The replacement checkbox applies only to blocks receiving town objects. Inspect the height of existing objects after changing the ground.

## Build a dungeon

Click **New** to start with an empty landblock. Pick a piece on the left to place the first room, then select a doorway and add another piece. **Show pieces** reopens the panel and clears search, Favorites and Fits. You can also select **Blueprints** or **Generate** directly from the empty dungeon.

On the first visit, the editor prepares a short list of starter rooms while it scans the project for reusable layouts and matching doorways. You can browse named blueprints and place starters during the scan. **Generate** waits for the connections to finish loading. If a search or an open doorway has no matches, choose **Show all pieces**. The catalog is cached separately for each DAT source.

1. Open **Dungeon Editor → Build → Browse blueprints…**. Search by name or hexadecimal landblock, such as `01D9`. Check the floor plan, decide whether to include static objects and choose an empty destination.
2. For a generated dungeon choose **Build → Generate…**. **Automatic** can select a matching blueprint, **New layout** joins room pieces and **Blueprint only** requires a matching source layout. Review the seed, floor plan and open doors. **Try another seed** changes the preview.
3. To reuse part of a dungeon, select connected rooms and choose **Build → Save selected rooms as a piece**. Use **Rebuild room catalog** after changing the source catalog.
4. Check any unconnected doors. **Cap all open doorways** can add dead ends. Run **Validate** and **Compute visibility** before exporting. A copied layout does not create a server-side entrance or populate encounters.

Use **File → Export DATs** to create the edited client files. See [the DAT audit](DAT_AUDIT.md) for verified examples and limitations.

---

## Object Debug

Use this when you need a **focused 3D look** at one asset, not full world editing.

1. Switch to **Editors → Object Debug**.
2. Enter a **Setup** (`0x02…`) or **GfxObj** (`0x01…`) ID (hex like `0x02000001`) and click **Load**, or pick from the filtered lists.
3. Use **Export .obj** or **Import .obj**. Choose the up axis, check **Convert V** if the texture needs a vertical flip and choose whether the object needs collision. ACME stages new records in the project.
4. When moving between eras, enter a valid `0x08…` **Fallback Surface DID** from the destination and enable **Use fallback for missing surfaces**. Matching materials are retained. Review the result for substitutions.
5. Large static imports can be divided into mesh parts under a single Setup. Use the resulting Setup ID for placement. This does not add an animation rig. For an animated creature, use Monster Builder.

---

## Weenie Editor

Connects to your **world database**.

1. Configure MySQL in **Settings**.
2. **Editors → Weenie Editor**.
3. **Search** for an existing weenie, or use **Create new** with optional **JSON templates** (built-in and user template folders).
4. Edit **scalar** property rows (int, bool, float, string, DID, IID, int64). Add or remove properties from the dropdowns per tab.
5. **Save scalars** (existing row) or **Create in DB** (new weenie).

There is a **3D setup preview** and **icon** preview when the weenie references those assets in the DATs.

> Complex weenie features (generators, nested spell structures, etc.) may still require SQL outside this editor. This editor targets **scalar property tables** clearly.

---

## Monster Creator

For **creature appearance**: which surface texture IDs each body part uses, optional **donor** creature parts, and **SQL** you can apply to your world database.

1. Configure MySQL in **Settings**.
2. **Editors → Monster Creator**.
3. **Search** and select a **base creature**. The editor loads parts from DATs and shows thumbnails.
4. Assign **replacement** surface texture IDs, remove parts, or **apply** a donor part's GfxObj where supported.
5. Use **SQL output** to capture changes for your shard workflow.

### Replacing a RenderSurface by ID

Use **Replace RenderSurface** to change the bitmap at an existing ID. ACME resizes to the target dimensions and converts the pixels for the destination format. Supported uncompressed EOR targets include A8R8G8B8, X8R8G8B8, R8G8B8, R5G6B5 and A8. JPEG replacements are lossy. DM uses its own pixel layout.

Check for shared terrain textures. Several names can refer to the same image, so one replacement can affect all of them. For a compressed DXT or indexed target that rejects direct replacement, import a new supported surface and reassign it.

---

## Monster Builder

Use **Monster Builder** to adapt an OBJ model to a creature's existing moving parts. Choose a donor with a similar body shape. For example, Carenzi (`0x02000A95`) has a suitable rig for a dog-shaped model.

1. Open Monster Builder, enter a donor Setup ID, and **Load** it.
2. Keep the OBJ, its MTL file and color textures together. Choose the source model's up axis and select **Import OBJ as whole monster**. To change just one part, select it on the left and choose **Replace selected part from OBJ**.
3. Check the assembled shape, texture placement, dimensions and part assignments.
4. Choose **Review Publish**, resolve any export errors, then **Confirm Publish** to save the model in the project.
5. Use **File → Export DATs**. A supported DM project writes the native model and textures to the exported `portal.dat`.

To save the edited creature for another modeling program, use **Export assembled OBJ**, or **Export part OBJ** for the selected part. ACME writes the OBJ, a companion MTL and PNGs for the materials it uses. Keep those files together. Existing companion files are preserved by choosing new names when necessary. ACME recognizes standard OBJ texture coordinates on reimport and converts the texture orientation once. For older geometry-only exports, recover any missing material files or textures from the original project.

### Animate an existing creature rig in Blender

After loading the donor Setup, open the animation section and enter the MotionTable ID. Choose **Find clips in this table**, select the donor clip and choose **Export animation package for Blender**. The package contains the real rigid body-part meshes, materials, native animation frames, root motion, hook metadata, and two Blender scripts. In Blender's Scripting workspace run `acme_blender_import.py`, edit/keyframe the `AC_PART_##` objects, then run `acme_blender_export.py`. Keep every `AC_PART_##` directly parented to `AC_ROOT_MOTION`, do not rename/delete parts, and do not animate scale; native AC Animation records store translation and quaternion rotation for one transform per Setup part. You may change the timeline length.

Back in Monster Builder choose free new `0x03...` and `0x09...` IDs and import `acme_animation_out.json`. The first import creates a **new Animation** and a **cloned MotionTable** whose references to the donor clip point at the new Animation, so the retail/donor records are not overwritten. ACME also points the working Setup at that custom MotionTable. For later clips, keep the custom `0x09...` as both the source and destination MotionTable; ACME safely updates project-only tables in place while continuing to reject source-DAT IDs. An explicit creature/weenie MotionTable DID must also point at the custom table when one is authored. Changing the frame count retimes animation hooks and referenced clip ranges proportionally. Blender timeline markers are informational. MotionTable playback rates, velocity and omega also remain donor-authored unless edited separately.

**Fit sampled poses to donor timing** accepts JSON from another program. Provide one transform per part in the donor Setup order, with XYZ translation and XYZW quaternion rotation. This example shows one frame of a one-part pose.

```json
{"frames":[{"parts":[{"origin":[0,0,0],"orientation":[0,0,0,1]}]}]}
```

The importer fits the samples to the donor clip and retains the donor timing and root motion. Convert skinned rigs to rigid part transforms first.

The preview shows the resting pose. Review automatic part assignments and check walking, attacks and collision in the game with the donor's animations.

---

## Data tables (Spell, Skill, Vital, Experience, Spell Set, CharGen, Layout)

These editors read and write structures inside the **DAT** files (and related tables). They are powerful but still treated as **early / beta** in places.

**Good practice:** export to a **test client folder** first, keep backups of original DATs, and verify in-game or with your team's pipeline before shipping to players.

---

## Exporting DAT files

Export is available for retail and legacy pre-ToD projects. Legacy export writes `cell.dat` and `portal.dat`. Supported DM directories accept new and resized cells and model records. Earlier layouts have additional restrictions. Keep the output separate from the project base. ACME stages the output, checks the written data and rolls back file replacements if publication fails.

1. **File → Export Dats…**
2. Choose an **export directory** (often a staging copy of your client `dat` folder).
3. Set **Portal iteration** as required by your workflow.
4. Enable **Overwrite** only if you intend to replace files that are already there.

### Optional: world database helpers on export

The export dialog includes MySQL fields used for several post-export steps:

- **Reposition DB instances after export** — optionally **tests** the connection, then adjusts world **instance** positions to match exported geometry (threshold and “apply directly” options on the dialog). Results and optional SQL paths are summarized when the export finishes.
- **`dungeon_instances.sql`** — written when any **dungeon** document has stored **instance placements** (generators, items, portals). Batch insert SQL targets the database name you entered.
- **`landblock_instances.sql`** — written when the **landscape** editor has **outdoor** instance placements in the project.

If **Apply changes directly to database** is enabled, the app may run the generated SQL immediately (see success dialog text). Turn that off if you prefer to review files first.

These features assume you know how your shard applies SQL and how instances are keyed in the world database.

---

## File menu utilities

- **Analyze Dungeon Rooms…** — batch analysis utility for dungeon room data (use when directed by tooling or docs for your content pipeline).

---

## Custom textures (summary)

- **Terrain** — replace a terrain type's appearance with a custom image where supported.
- **Dungeon** — add or replace wall/floor **RenderSurface** entries used by dungeon cells.
- **Creatures** — use **Monster Creator** for texture maps / SQL; use **Replace RenderSurface** when you must target a specific existing RenderSurface ID.

Invalid formats (for example **DXT** where an uncompressed surface is required) should **fail with a clear message** and not write a broken DAT.

---

## Getting help and reporting issues

- **Keyboard shortcuts:** **File → Keyboard Shortcuts…**
- **Updates:** desktop builds can check for published updates.
- **Bugs:** note your OS, project type, and whether the issue happens on **export** or only in-editor; attach minimal steps if possible.

---

## Backups

Keep backups of:

- Original **DAT** files.
- Your **`.wbproj`** project folder (includes SQLite and links to base DATs).

Treat beta features as **experimental** until you have verified them in your environment.
