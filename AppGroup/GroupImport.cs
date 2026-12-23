using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static AppGroup.AppGroupConfigSchema;
using static AppGroup.GroupStore;

namespace AppGroup;

internal sealed record ImportResult(List<string> Added, int Skipped, int Copies, int Unresolved);

internal static class GroupImport
{
    // Compute the entire mapping before adding anything. Copying a child can turn an
    // otherwise identical parent into a conflict, even through a cycle.
    internal static ImportResult Append(GroupStore store, JsonObject source, ISet<string> selected, string? dataPath = null)
    {
        var incoming = EnumerateGroups(ParseCurrent(source.ToJsonString()))
            .Select(pair => pair.Value).ToDictionary(Id, StringComparer.OrdinalIgnoreCase);
        var groups = incoming.Values.Where(g => selected.Contains(Id(g))).ToArray();
        if (groups.Length != selected.Count) throw new InvalidDataException("Selection no longer matches the backup.");
        var added = new List<string>();
        int copies = 0, unresolved = 0;
        store.Change(root =>
        {
            var existing = EnumerateGroups(root).Select(p => p.Value).ToDictionary(Id, StringComparer.OrdinalIgnoreCase);
            var taken = existing.Values.SelectMany(g => GetItems(g).OfType<JsonObject>().Append(g))
                .Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var map = groups.ToDictionary(Id, Id, StringComparer.OrdinalIgnoreCase);
            var owners = existing.Values.SelectMany(g => GetItems(g).OfType<JsonObject>()
                .Select(item => (Item: Id(item), Group: Id(g))))
                .ToDictionary(p => p.Item, p => p.Group, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                foreach (var item in GetItems(group).OfType<JsonObject>())
                {
                    // Normalize item-only collisions before comparing an earlier import.
                    if (taken.Contains(Id(item)) && (!owners.TryGetValue(Id(item), out string? owner) ||
                        !owner.Equals(Id(group), StringComparison.OrdinalIgnoreCase)))
                        item["id"] = CreateDeterministicLegacyId("import-item", Id(group), Id(item));
                    if (item["subgroupId"]?.GetValue<string>() is not string child || map.ContainsKey(child)) continue;
                    if (existing.TryGetValue(child, out var local) &&
                        (!incoming.TryGetValue(child, out var omitted) || !Equivalent(omitted, local)))
                    {
                        item["unresolvedSubgroupId"] = child;
                        item["subgroupId"] = null;
                        item["type"] = "subgroup";
                    }
                    if (item["subgroupId"] is null || !existing.ContainsKey(child)) unresolved++;
                }
            }

            // Deterministic copy IDs make repeating an identical selection a no-op.
            string seed = CreateDeterministicLegacyId("selection", groups.Select(g => g.ToJsonString()).ToArray());
            // A newly appended parent can already point at a previous conflict copy.
            // Start with those mappings, then propagate any new changes to its ancestors.
            foreach (var group in groups)
            {
                string id = Id(group);
                string copy = CreateDeterministicLegacyId("import-group", seed, id);
                if (existing.ContainsKey(copy) && existing.TryGetValue(id, out var prior) && !Equivalent(group, prior))
                    map[id] = copy;
            }
            bool changed;
            do
            {
                changed = false;
                foreach (var group in groups)
                {
                    string id = Id(group);
                    if (map[id] != id || !taken.Contains(id)) continue;
                    var candidate = group.DeepClone().AsObject();
                    RemapChildren(candidate, map);
                    if (existing.TryGetValue(id, out var local) && Equivalent(candidate, local)) continue;
                    map[id] = CreateDeterministicLegacyId("import-group", seed, id);
                    changed = true;
                }
            } while (changed);

            foreach (var group in groups)
            {
                string original = Id(group);
                string id = map[original];
                RemapChildren(group, map);
                group["id"] = id;
                foreach (var item in GetItems(group).OfType<JsonObject>())
                {
                    if (id != original)
                        item["id"] = CreateDeterministicLegacyId("import-item", id, Id(item));
                }
                if (id != original && dataPath != null) GroupAssets.CopyOwnedIcons(group, dataPath, id);
                RebuildCompatibilityPath(group);
                if (existing.TryGetValue(id, out var prior))
                {
                    if (Equivalent(group, prior)) continue;
                    throw new InvalidDataException("A previous imported copy has been edited. Export it first and resolve the conflict.");
                }
                AddGroup(root, group);
                added.Add(id);
                if (id != original) copies++;
            }
        });
        return new(added, groups.Length - added.Count, copies, unresolved);
    }

    private static void RemapChildren(JsonObject group, Dictionary<string, string> map)
    {
        foreach (var item in GetItems(group).OfType<JsonObject>())
            if (item["subgroupId"]?.GetValue<string>() is string child && map.TryGetValue(child, out var target))
                item["subgroupId"] = target;
    }

    private static bool Equivalent(JsonObject a, JsonObject b)
    {
        // The legacy path projection can be stale. Only canonical content participates.
        var left = a.DeepClone().AsObject();
        var right = b.DeepClone().AsObject();
        left.Remove("path");
        right.Remove("path");
        return JsonNode.DeepEquals(left, right);
    }

    internal static JsonObject FromTaskbarGroups(string directory, XElement category, string dataPath)
    {
        string name = category.Element("n")?.Value.Trim() ?? "";
        var group = CreateGroup(name.Length > 0 ? name : Path.GetFileName(directory));
        string groupId = CreateDeterministicLegacyId("tbg", Path.GetFullPath(directory).ToUpperInvariant());
        group["id"] = groupId;
        group["headerPosition"] = "Bottom";
        var items = GetItems(group);
        foreach (var entry in category.Element("ShortcutList")?.Elements("ProgramShortcut") ?? [])
        {
            string target = entry.Element("FilePath")?.Value.Trim() ??
                throw new InvalidDataException("TaskbarGroups shortcut missing FilePath.");
            string title = entry.Element("n")?.Value.Trim() ?? "";
            var item = CreateItem(target, title, entry.Element("Arguments")?.Value);
            item["id"] = CreateDeterministicLegacyId("tbg-item", groupId, items.Count.ToString(), target);
            if (title.Length > 0 && title.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && title is not "." and not "..")
            {
                string path = Path.Combine(directory, "Icons", title + ".png");
                if (File.Exists(path)) item["icon"] = GroupAssets.Copy(dataPath, groupId, path);
            }
            items.Add(item);
        }
        int width = int.TryParse(category.Element("Width")?.Value, out int value) ? value : 3;
        group["groupCol"] = Math.Clamp(width, 1, Math.Max(1, items.Count));
        foreach (var file in new[] { "GroupIcon.ico", "GroupImage.png" })
        {
            string path = Path.Combine(directory, file);
            if (!File.Exists(path)) continue;
            group["groupIcon"] = GroupAssets.Copy(dataPath, groupId, path);
            break;
        }
        RebuildCompatibilityPath(group);
        return group;
    }
}
