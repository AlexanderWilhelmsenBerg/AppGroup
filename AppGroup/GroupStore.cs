using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using static AppGroup.AppGroupConfigSchema;

namespace AppGroup;

// The lock covers the entire read/compare/write transaction, including first migration.
// Never hold it while awaiting UI or shell work.
internal sealed class GroupStore(string filePath, Func<string, string?>? localShortcut = null)
{
    private readonly string path = Path.GetFullPath(filePath);

    private FileStream Lock()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        for (int attempt = 0; ; attempt++)
        {
            try { return File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); }
        }
    }

    public JsonObject Read()
    {
        using var lease = Lock();
        return ReadLocked();
    }

    private JsonObject ReadLocked()
    {
        string original;
        try { original = File.ReadAllText(path, new UTF8Encoding(false, true)); }
        catch (FileNotFoundException)
        {
            var empty = CreateEmpty();
            AtomicWrite(path, empty.ToJsonString(), replace: false);
            return empty;
        }
        var migration = Migrate(original, localShortcut);
        if (migration.Changed)
        {
            string backup = path + ".pre-schema2.bak";
            if (File.Exists(backup) && !File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(backup)))
                backup += "." + NewStableId();
            if (!File.Exists(backup))
            {
                using var source = File.OpenRead(path);
                using var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source.CopyTo(copy);
                copy.Flush(true);
            }
            AtomicWrite(path, migration.Json);
        }
        return JsonNode.Parse(migration.Json)!.AsObject();
    }

    internal static void AtomicWrite(string destination, string content, bool replace = true)
    {
        string temp = destination + "." + NewStableId() + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(content));
                stream.Flush(true);
            }
            File.Move(temp, destination, overwrite: replace);
        }
        finally { File.Delete(temp); }
    }

    internal void Change(Action<JsonObject> edit)
    {
        using var lease = Lock();
        JsonObject root = ReadLocked();
        string before = root.ToJsonString();
        edit(root);
        string after = root.ToJsonString();
        if (before != after) AtomicWrite(path, Migrate(after).Json);
    }

    private static InvalidOperationException Stale() =>
        new("Groups changed in another window. Reopen the group and retry your changes.");

    internal static JsonObject RequireGroup(JsonObject root, string id)
    {
        GroupReference group = FindGroupByStableId(root, id) ?? throw Stale();
        return root[group.Slot]!.AsObject();
    }

    public string? Save(string id, JsonObject? expected, JsonObject edited, IEnumerable<PersistedGroupItem> items)
    {
        string? uniqueLegacyName = null;
        Change(root =>
        {
            var reference = FindGroupByStableId(root, id);
            var group = reference is null ? null : root[reference.Slot]!.AsObject();
            if (!JsonNode.DeepEquals(group, expected)) throw Stale();
            if (reference != null && ResolveGroup(root, reference.DisplayName, byName: true).Group?.StableId == id)
                uniqueLegacyName = reference.DisplayName;
            group ??= CreateGroup(edited["groupName"]!.GetValue<string>());
            group["id"] = id;
            foreach (var (key, value) in edited)
            {
                if (key is "id" or "items" or "path") continue;
                group[key] = value?.DeepClone();
            }

            var originals = GetItems(group).OfType<JsonObject>().ToDictionary(Id);
            HashSet<string>? eligible = null;
            var ordered = new JsonArray();
            foreach (var entry in items)
            {
                var item = originals.TryGetValue(entry.Id, out var prior)
                    ? prior.DeepClone().AsObject() : new JsonObject();
                // Recheck new links under the write lock. An existing broken link must remain editable.
                if (entry.SubgroupId is string child &&
                    !string.Equals(child, prior?["subgroupId"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase))
                {
                    eligible ??= SubgroupChoice.EligibleIds(root, id);
                    if (!eligible.Contains(child))
                        throw new InvalidOperationException("The subgroup was deleted or would create a loop. Remove the item and choose another subgroup.");
                }
                item["id"] = entry.Id;
                item["target"] = entry.Target;
                item["displayName"] = entry.DisplayName;
                item["arguments"] = entry.Arguments;
                item["icon"] = entry.Icon;
                item["workingDirectory"] = entry.WorkingDirectory;
                item["runAsAdministrator"] = entry.RunAsAdministrator;
                item["type"] = entry.Type;
                item["subgroupId"] = entry.SubgroupId;
                item["appIdentity"] = entry.AppIdentity;
                if (item.ContainsKey("tooltip")) item["tooltip"] = entry.DisplayName;
                if (item.ContainsKey("args")) item["args"] = entry.Arguments;
                ordered.Add(item);
            }
            group["items"] = ordered;
            RebuildCompatibilityPath(group);
            if (reference is null) AddGroup(root, group);
        });
        return uniqueLegacyName;
    }

    internal static string Id(JsonObject node) => node["id"]!.GetValue<string>();

    public void Delete(string id, JsonObject expected) => Change(root =>
    {
        if (!JsonNode.DeepEquals(RequireGroup(root, id), expected)) throw Stale();
        DeleteGroup(root, id);
    });

    public string Duplicate(string id)
    {
        string newId = NewStableId();
        Change(root =>
        {
            JsonObject copy = RequireGroup(root, id).DeepClone().AsObject();
            copy["groupName"] = copy["groupName"]!.GetValue<string>() + " - Copy";
            copy["id"] = newId;
            GroupAssets.CopyOwnedIcons(copy, Path.GetDirectoryName(path) ?? ".", newId);
            foreach (var item in GetItems(copy).OfType<JsonObject>()) item["id"] = NewStableId();
            RebuildCompatibilityPath(copy);
            AddGroup(root, copy);
        });
        return newId;
    }

    // A filtered drag permutes only the slots occupied by visible groups.
    public void ReorderGroups(string[] before, string[] after) => Change(root =>
    {
        var groups = EnumerateGroups(root).OrderBy(p => int.Parse(p.Key))
            .Where(p => before.Contains(Id(p.Value))).ToArray();
        if (!before.SequenceEqual(groups.Select(p => Id(p.Value))) ||
            !before.Order().SequenceEqual(after.Order())) throw Stale();
        var byId = groups.ToDictionary(p => Id(p.Value), p => p.Value);
        for (int i = 0; i < after.Length; i++)
            root[groups[i].Key] = byId[after[i]].DeepClone();
    });

    public void ReorderItems(string id, JsonObject expected, string[] order, string? newIcon) => Change(root =>
    {
        var group = RequireGroup(root, id);
        if (!JsonNode.DeepEquals(group, expected)) throw Stale();
        var items = GetItems(group).OfType<JsonObject>().ToDictionary(Id);
        if (!items.Keys.Order().SequenceEqual(order.Order())) throw Stale();
        group["items"] = new JsonArray(order.Select(key => items[key].DeepClone()).ToArray());
        if (newIcon is not null) group["groupIcon"] = newIcon;
        RebuildCompatibilityPath(group);
    });
}
