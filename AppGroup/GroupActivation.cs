using System;
using System.Text.Json.Nodes;
using static AppGroup.AppGroupConfigSchema;

namespace AppGroup;

internal enum GroupAction { Open, Edit, LaunchAll }

internal sealed record GroupActivation(GroupAction Action, string Id)
{
    public static string Arguments(string id, GroupAction action = GroupAction.Open)
    {
        if (!ValidId(id)) throw new ArgumentException("Invalid group ID.");
        string prefix = action switch
        {
            GroupAction.Edit => "EditGroupWindow ",
            GroupAction.LaunchAll => "LaunchAll ",
            _ => ""
        };
        return $"{prefix}--group \"{id}\"";
    }

    public static GroupActivation Parse(JsonObject root, params string[] args)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var action = args.Length > 1 && args[0].Equals("EditGroupWindow", comparison) ? GroupAction.Edit
            : args.Length > 1 && args[0].Equals("LaunchAll", comparison) ? GroupAction.LaunchAll : GroupAction.Open;
        var selectors = action == GroupAction.Open ? args : args[1..];
        string? id = null;
        string? name = null;
        if (selectors.Length == 2 && selectors[0].Equals("--group", comparison))
            id = selectors[1];
        else if (selectors.Length == 1)
        {
            string arg = selectors[0];
            if (arg.StartsWith("--group=", comparison)) id = arg[8..];
            else if (arg.StartsWith("--groupName=", comparison)) name = arg[12..];
            else if ((action == GroupAction.Edit && arg.StartsWith("--id=", comparison)) ||
                     (action == GroupAction.LaunchAll && arg.StartsWith("--groupId=", comparison)))
            {
                // A current ordering slot may have been reused. Only trust the original migration map.
                string slot = arg[(arg.IndexOf('=') + 1)..];
                if (root["$legacySlots"] is JsonObject map) id = map[slot]?.GetValue<string>();
            }
            else if (action == GroupAction.Open && !arg.StartsWith("--", comparison)) name = arg;
        }

        var match = name is not null ? ResolveGroup(root, name, byName: true)
            : ResolveGroup(root, id ?? "");
        if (match.Group is null)
        {
            string reason = match.Status == GroupResolutionStatus.Ambiguous
                ? $"More than one group is named '{name}'."
                : "The group is missing or the shortcut is invalid or outdated.";
            throw new InvalidOperationException(reason + " Open AppGroup, select the intended group and re-pin its shortcut.");
        }
        return new(action, match.Group.StableId);
    }

    // Windows Script Host returns the raw arguments, including the quotes on old names.
    internal static string? TypedShortcutId(string arguments)
    {
        string raw = arguments.Trim();
        if (!raw.StartsWith("--group ", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("--group=", StringComparison.OrdinalIgnoreCase)) return null;
        string id = raw[8..].Trim().Trim('"');
        return ValidId(id) ? id : null;
    }

    internal static bool MatchesPin(string arguments, string id, string? uniqueLegacyName)
    {
        string raw = arguments.Trim();
        if (raw.StartsWith("--", StringComparison.Ordinal))
            return string.Equals(TypedShortcutId(raw), id, StringComparison.OrdinalIgnoreCase);
        return uniqueLegacyName != null && raw.Trim('"').Equals(uniqueLegacyName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ShortcutId(JsonObject root, string arguments)
    {
        string raw = arguments.Trim();
        if (raw.StartsWith("--", StringComparison.Ordinal)) return TypedShortcutId(raw);
        return ResolveGroup(root, raw.Trim('"'), byName: true).Group?.StableId;
    }
}
