using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using static AppGroup.AppGroupConfigSchema;

namespace AppGroup;

public sealed record SubgroupChoice(string Id, string Name, string Icon, string Detail)
{
    // Walk incoming links once. Adding the parent or any of its ancestors would create a cycle.
    internal static HashSet<string> EligibleIds(JsonObject root, string parentId)
    {
        var groups = EnumerateGroups(root).Select(pair => pair.Value).ToList();
        var eligible = groups.Select(GroupStore.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parents = (from candidate in groups
                       from item in GetItems(candidate).OfType<JsonObject>()
                       let child = item["subgroupId"]?.GetValue<string>()
                       where child != null
                       select (Child: child, Parent: GroupStore.Id(candidate)))
            .ToLookup(edge => edge.Child, edge => edge.Parent, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(parentId);
        while (pending.TryDequeue(out var current))
        {
            if (!eligible.Remove(current)) continue;
            foreach (var parent in parents[current]) pending.Enqueue(parent);
        }
        return eligible;
    }

    internal static IReadOnlyList<SubgroupChoice> ForParent(JsonObject root, string parentId)
    {
        var eligible = EligibleIds(root, parentId);
        var choices = new List<SubgroupChoice>();
        int position = 0;
        foreach (var (_, group) in EnumerateGroups(root).OrderBy(pair => int.Parse(pair.Key)))
        {
            position++;
            string id = GroupStore.Id(group);
            if (!eligible.Contains(id)) continue;
            int count = GetItems(group).Count;
            string detail = $"Group {position}  ·  {count} {(count == 1 ? "item" : "items")}";
            choices.Add(new(id, group["groupName"]!.GetValue<string>(),
                group["groupIcon"]?.GetValue<string>() ?? "", detail));
        }
        return choices;
    }
}
