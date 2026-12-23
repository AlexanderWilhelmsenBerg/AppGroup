# Stable group and item identity

## File contract

AppGroup reads `appgroups.json` in its data directory. The current format has `"$schemaVersion": 2`. Numeric keys order groups. Use the group's `id` for every lookup, including selections, IPC, shortcuts, tray actions and Jump Lists. Both group and item IDs are nonzero, 36-character GUID strings in hyphenated D format. Comparison ignores case. The file must contain no duplicate IDs.

New groups and items get random GUIDs. An ordinary edit, a change of target, a missing file, a new sort mode or a drag leaves them intact. Duplicating a group allocates a fresh group ID and fresh item IDs. Deleting and recreating does the same.

Each group keeps its name, appearance and tray settings. Its ordered `items` array is authoritative. The fields on each item are `id`, `type` (normally `launch` or `subgroup`), `displayName`, `target`, `arguments`, `workingDirectory`, `icon`, `runAsAdministrator`, optional `appIdentity` (AUMID) and optional `subgroupId`. Launch behavior remains as before. Keeping metadata does not imply the current launcher implements every option. The compatibility `path` object can display only the first item for a target. Running an old writer against v2 risks losing data.

## Migration and recovery

An unversioned or v1 file uses a dictionary of paths. The first read assigns repeatable GUIDs derived from SHA-256 of the original group slot and name, then the parent ID, item ordinal, target, arguments and tooltip. These inputs are used only once. AppGroup preserves additional group and item properties, unknown root metadata and missing targets. Subsequent reads validate v2 without rewriting it.

Managed legacy links in `Groups/<name>/<name>.lnk` or `AppGroup/DragTemp` resolve only with one matching child. For local migration AppGroup can also inspect available copied links to its executable. Backups are migrated without opening those local links. A recognized but ambiguous or missing child stays unresolved. A deleted child retains its old ID.

An exclusive sibling lock serializes reads and mutations. Editors check the loaded group against the latest version. A stale edit or reorder must be retried after reopening the group. Changes are validated before a flushed temporary file replaces the original in the same directory. Migration first writes a byte-for-byte `appgroups.json.pre-schema2.bak`. If that file differs, a unique suffix preserves both copies. Interrupted temporary files are ignored. Unsupported schemas, malformed structures and invalid or repeated IDs stop the operation before replacement.

For recovery, close AppGroup, copy the data directory somewhere safe, inspect the reported file or field, and restore a known-good backup as `appgroups.json`. Restart AppGroup. A pre-ID backup will migrate again. Preserve the current file separately if it contains newer changes. Generated assets can remain after a failed save or deletion. This avoids deleting images referenced by other groups or old shortcuts.

## Activation and pins

```text
AppGroup.exe --group "01234567-89ab-4cde-8f01-23456789abcd"
AppGroup.exe EditGroupWindow --group "01234567-89ab-4cde-8f01-23456789abcd"
AppGroup.exe LaunchAll --group "01234567-89ab-4cde-8f01-23456789abcd"
```

An explicit ID must match that ID. A positional legacy name or `--groupName=` matches one display name, even when the name looks like a GUID. Numeric `--id=` and `--groupId=` Jump List entries consult the original `$legacySlots` map. This map is local to migration. A missing map or deleted group requires a fresh shortcut.

Use **Open File Location** or drag the icon to generate an ID-based shortcut in `Groups/<id>`. An editor save can update an older pin to the same executable when its old name uniquely identified the group. If a link is ambiguous or stale, unpin it, select the intended group in AppGroup, then pin the new shortcut. The editor receives the ID directly and ignores obsolete `lastEdit` files.

## Adding a subgroup

Save the child group first. Create or edit the parent, click **Add subgroup** beside the **+** button above the item list, select the child, click **Add**, then **Save** the parent. The picker shows each group's icon, position in the unfiltered main list and item count to distinguish matching names. It excludes the parent and groups that already contain it, even indirectly.

Open the parent from its shortcut and click the child to open the nested popup. The default label follows the child's name. A custom label stays as entered. If a child was deleted, remove the broken item and use **Add subgroup** to choose its replacement. A new group with the same name does not reconnect automatically.

## Backups and imports

Only import trusted configurations. Launch targets and arguments are user-supplied commands. AGZ export includes the full current JSON and referenced images under managed Groups and Icons directories. External and missing targets remain references. Archive shortcuts are ignored. AppGroup creates fresh links locally. Archive paths are lookup keys, and imported image names are derived from content under validated group directories. Limits are 10,000 entries, 16 MiB per entry and 256 MiB total uncompressed. Preview images are limited to 1 MiB.

| Input | Result |
| --- | --- |
| Same name and different IDs | Groups remain independent. |
| Identical ID and content | Skip the existing group. The legacy path projection is ignored. |
| Same group ID with changed content | Append a separate copy with deterministic replacement IDs. Repeat the same selection to skip identical copies. If a previous conflict copy was edited, import stops without overwriting it. |
| Item ID already used elsewhere | Remap the incoming item. |
| Selected parent and child | Propagate changed child IDs through selected parents, copying parents when needed. |
| Child omitted | Keep a reference to an identical local child or the absent ID. Detach a conflicting reference and retain the original in `unresolvedSubgroupId`. |
| Pre-ID AGZ | Migrate the full backup before selecting groups. Preserve local root settings and append only checked groups. |
| TaskbarGroups | Derive source IDs from the source folder and shortcut order and target. Use the same append, repeat and conflict rules. A moved source directory is a new source. |

## Manual Windows acceptance

Use an isolated Windows 11 test account or VM and the CI artifact. Record build, commit, monitor layout, scaling, taskbar position and autohide state.

1. With AppGroup stopped, place a copy of the legacy fixture in the test account's data directory. Launch twice. Compare the backup with the original and confirm that IDs stay the same.
2. Create two equal-name groups with different icons and tray entries. Add one executable twice with distinct arguments, plus a missing target. Edit a target, reorder a filtered list, restart, then check the ordered items and IDs.
3. Pin both shortcuts. Alternate cold and warm clicks. Exercise Edit and Launch All from tray and Jump List with harmless targets. Rename one group, then verify both pins. Try unique, ambiguous and GUID-shaped name commands.
4. Use **Add subgroup** to select the second of two same-name children with different contents. Save, reopen and click it. Verify the selected child opens after renaming both parent and child. Check that the parent cannot be added to the child. Delete and recreate the child. Confirm the old link requires repair, then remove it and add the replacement.
5. Export and import a subset, repeat the selection and then import a conflicting parent and child. Check the original groups, copied references and icons. Repeat with an older AGZ and a TaskbarGroups directory.
