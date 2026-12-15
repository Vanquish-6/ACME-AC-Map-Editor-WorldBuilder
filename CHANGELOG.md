## ACME WorldBuilder 0.2.2

### Character creation and custom DAT exports

- Open **Character → Review starts** to find missing locations by town and see which heritages use them. Replace broken rows with a verified cell and coordinates, or remove them when a valid start remains. Review the changes, apply them to the editor, then Save.
- Coordinate edits now persist with the cell ID. Untouched positions retain their precision and facing. ACME protects referenced towns and keeps later heritage links aligned when an unused area is deleted.
- Ordinary retail exports compare the portal index location with your project's original DAT. A custom index that stays in place no longer triggers the stock EOR warning. Strict overlay checks still use the reference seed.

## ACME WorldBuilder 0.2.1

### DAT export hotfix

- Terrain and other retail edits can now export when the original world already lacked both records for the same dungeon starts and the character creation table is unchanged.
- The export dialog warns about missing starts. Check the affected cell IDs in `worldbuilder_export_manifest.txt` before deploying. Characters using those starts may still fail to enter the world.
- Export still stops if it drops a required starting landblock, dungeon LandBlockInfo or an existing starting EnvCell. Standalone validation and conversion checks remain strict.

## ACME WorldBuilder 0.2.0

### Dungeon building

- Start a blank dungeon and place a room while the full catalog loads. Show pieces restores the panel and clears old searches, Favorites and Fits filters.
- Browse blueprints from the active DATs, preview a floor plan and choose whether to copy static objects.
- Save connected rooms as reusable pieces. Preview generated layouts and try another seed before creating a dungeon.
- Load the room catalog faster and reuse it when reopening the same DATs.

### Landscapes and towns

- Start with Temperate, Desert, Wetlands, Alpine or Volcanic terrain. Customize the terrain choices and save your own biomes.
- Preview towns, buildings, decorations and roads. Set town size, spacing and a repeatable seed.
- Keep existing objects by default and preserve terrain at the edge of your selection.

### Models, textures and animations

- Choose OBJ orientation, UV and material options. Split large meshes into parts under one Setup.
- Preview texture changes, preserve supported alpha formats and check which terrain entries share an image.
- Choose motion clips, edit them in Blender and import sampled poses. Animation imports use rigid parts in Setup order.

### DAT editing and export

- Preserve unchanged records, include edits from saved documents and check staged files before replacing an export.
- Add and resize supported Dark Majesty records. Improve retail UI layout, text and motion table handling.
- Fix crashes when reading certain retail string tables.

Back up existing projects before exporting. Some legacy structures and compressed or indexed images still require a different target. Check new assets in a test client before distributing them.
