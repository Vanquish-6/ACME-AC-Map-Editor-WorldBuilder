# ACME WorldBuilder DAT audit

14 December 2026 • End of Retail (EOR) and Dark Majesty (DM)

## What was verified

I used the installed four-file EOR set, the working two-file DM set and, for the legacy codec checks, a DM disc set. All writes went to disposable copies. The [user guide](USER_GUIDE.md) explains where to find each tool.

**An unchanged project produced byte-identical DAT files in both working sets.** For a second export I toggled one road bit at vertex 40 of landblock `8080`, held the archive iteration constant, then reopened the output. The native reader and a separate sector-chain reader checked the archive keys and payloads. They agreed on all 1,463,761 records. The comparison allowed only the specified bit to change. Container allocation, transaction state and catalog locations can change after an actual edit.

| Set | Archive | Records checked | Unexpected differences |
| --- | --- | ---: | ---: |
| EOR | client_cell_1.dat | 805,348 | 0 |
| EOR | client_portal.dat | 79,694 | 0 |
| EOR | client_highres.dat | 2,295 | 0 |
| EOR | client_local_English.dat | 118 | 0 |
| DM | cell.dat | 525,049 | 0 |
| DM | portal.dat | 51,257 | 0 |

The comparison covers every payload for this edit. It does not exercise every possible change to every record type. An asset that reopens in the editor still needs a client playtest for appearance, movement and collision.

## Findings and changes

| Area | Problem found | Change and evidence |
| --- | --- | --- |
| Export | Visiting an area could rewrite it. Closing a saved document could omit the edit. | Compare unedited projections, include saved documents and preserve terrain bits outside the editable fields. ACME reopened each era's exported copy of dungeon `01D9` at `1001` with 30 cells and 33 statics. Portal counts matched and the reopened layouts passed structural validation. |
| DAT directory | Traversing unused pointers could inflate an archive. Some raw write overloads called themselves. | Walk only active entries, validate block chains and use explicit archive routing. Same-numbered records in different archives require an explicit destination for ambiguous updates. |
| Publication | A failed write could leave an incomplete export. | ACME stages the complete set beside the destination and verifies it before replacing files. A forced publication failure restored the previous files and kept unrelated content. Instance callbacks run after publication. File rollback cannot undo a separate world-database change. |
| DM growth | Fixed-size replacements prevented new interiors and larger models. | Modern DM portal and cell catalogs accept new and resized records. The archive tests exercise sector chains, directory growth, shrinking, empty records and damaged links. Earlier directory layouts have tighter limits. |
| Catalog metadata | Overlay writes could assign the archive-wide revision to individual records. | Retain the row's version, iteration, flags and date when copying a template. Tests cover splits, typed writes and a real portal overlay. |
| Terrain and UI images | One texture can serve several terrain names. Packed channels vary across the clients. | Round-tripped pixels for 33 terrain entries per era, covering 29 unique EOR and 30 unique DM targets. The importer reports shared targets. Real archive trials covered a terrain replacement and a new transparent 64 × 64 dungeon surface. |
| String tables | A retail text row could be misread as a huge array and abort the editor. | Bounded reads reproduced all 15 EOR string tables byte-for-byte, including 6,899 rows and 7,050 strings. Both previously aborting local UI repair cases passed. |

**Large catalog edits can be slow.** Removing a retail portal entry rewrites the retained catalog. A single-entry removal test took 5 minutes 12 seconds on this machine. Allow working space for the staged archives and the rebuilt catalog. This timing applies to a full removal and rebuild.

## World and dungeon building

- **Landscape → Generate** now previews terrain, roads, buildings and decorations before applying. The seed and settings reproduce a plan on the same source. Start with one of five palettes or save a named biome in the project. Select smaller spacing or more dry land if the requested towns do not fit.
- The boundary, existing terrain layers and unrelated dungeons stay intact. Replacing outdoor objects is limited to the blocks that receive new town objects. Building IDs can refer to a standalone mesh or a Setup. The building and decoration catalogs follow the loaded DATs.
- With seed `936872` and a 20 × 20 selection beginning at (100, 100), both working sets generated five towns, 110 buildings and 181 decorations. I wrote the generated objects for one populated block (`7070`) to each archive copy. Both reopened with four buildings and five decorations. All 39 EOR and 30 DM interior cells in that block decoded successfully.
- **Dungeon → Build** supports blueprint search, floor plans, optional static objects, reusable selections and seeded generation. A one-cell texture edit on the reference layout changed one byte in each era.
- The environment scan covered 3,168 EOR and 2,806 DM cell structures. Cell boundaries, physics, portal references and all present drawing trees were readable. Three structures per set intentionally lack a drawing tree. The retail encoder changed 395 DM environment payloads on repacking. ACME blocks unsupported writes to those source structures. Using an existing room in a new layout remains supported.

## UI layout conversion

All 101 EOR layout records re-encoded identically without edits and passed local geometry edit checks. The two legacy layout specifications now resolve their base layouts and can patch character creation and in-game panels. The checks cover binary records and expected field values. Client rendering of those panels still needs a visual check.

## Models and animation

| Check | EOR | Working DM |
| --- | ---: | ---: |
| Mesh records decoded | 15,318 | 10,252 |
| Drawable meshes that passed OBJ conversion checks | 15,200 | 10,148 |
| Records with no drawable geometry | 118 | 104 |
| Triangles covered by conversion checks | 1,005,534 | 586,296 |

- The mesh checks established that geometry could be converted. OBJ cannot retain AC-specific collision trees, rigging or every donor material detail. The import dialog provides axis, texture orientation, fallback material and collision options. A large DM mesh with 21,030 triangles was split into six parts under one Setup with no triangle loss.
- The typed DM writer preserved 9,494 disc and 15,483 working-set records spanning meshes, Setups, animations and motion tables. It preserves the original bytes of malformed donor mesh `010016D3` when unchanged and rejects invalid edits. EOR checks included 5,935 Setups, 2,066 animations and all 436 motion tables. Preserving map order eliminated byte drift in motion tables.
- Real donor rigs passed headless Blender 5.2 export and reimport using both sets of DATs. Changing clip length retimes hooks and ranges. Sampled pose JSON uses one translation and quaternion per rigid Setup part. Arbitrary skinned animation still requires rig preparation.
- Direct image replacement preserves supported target encodings. DXT and indexed targets that cannot be safely rewritten need a new surface. Use PNG for lossless source images and check shared IDs before changing an existing image.

## Build and regression checks

The Windows Release build completed with 180 warnings and no errors. The larger core and conversion run passed 397 cases. Separate runs passed the two full-archive comparisons and all 69 editor cases. Across the conversion runs, all 88 named conversion tests recorded a pass. The fixture-backed repair checks verified that restoring a login image leaves an edited world mesh intact and that a missing high-resolution world texture stays excluded. An earlier assertion counted textures shared with character creation as world-only. The corrected test checks both groups separately and passed on rerun. These runs overlap with targeted checks, so their results are reported separately.

## Repeat the checks

Run in PowerShell from the repository root with .NET 8 and the bundled native library. Use a complete folder for each source, with enough temporary disk space for several archive copies. The fixture tests are optional when their environment variables are unset. The two disc archive checks can use ACME_DM_DISC_DAT for an original Dark Majesty installation. Some older conversion tests also reference local seed paths and return early if those files are absent.

```powershell
$env:ACME_EOR_DAT = 'D:\fixtures\eor'
$env:ACME_DM_DAT = 'D:\fixtures\dm'
$env:ACME_CLIENT_VALIDATION_DAT_DIR = $env:ACME_DM_DAT
dotnet test WorldBuilder.Tests --filter 'FullyQualifiedName~ClientDatRoundTripTests' --logger 'console;verbosity=detailed'
dotnet test WorldBuilder.Tests --filter 'FullyQualifiedName!~ClientDatRoundTripTests'
dotnet test WorldBuilder.App.Tests
dotnet build WorldBuilder.Windows -c Release
```

For an in-client acceptance check, use a separate test installation. Walk through the new doors in both directions, inspect buildings and ground seams from several angles, and play a complete animation cycle. Check texture orientation, alpha, frame timing and collision. No live realm or installed client was updated.
