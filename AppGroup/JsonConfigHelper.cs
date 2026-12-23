using IWshRuntimeLibrary;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using File = System.IO.File;

namespace AppGroup
{
    public class JsonConfigHelper
    {
        internal static GroupStore Store => new(GetDefaultConfigPath(), LocalShortcutArguments);

        public static string GetDefaultConfigPath(string fileName = "appgroups.json")
        {
            string appDataPath = AppPaths.BaseDataPath;
            Directory.CreateDirectory(appDataPath);
            return Path.Combine(appDataPath, fileName);
        }

        public static JsonObject ReadCurrentRoot() => Store.Read();

        public static string BuildGroupActivationArguments(string id) => GroupActivation.Arguments(id);
        public static string BuildEditActivationArguments(string id) => GroupActivation.Arguments(id, GroupAction.Edit);
        public static string BuildLaunchAllArguments(string id) => GroupActivation.Arguments(id, GroupAction.LaunchAll);

        public static string GetGroupFolderPath(string stableGroupId)
        {
            if (!AppGroupConfigSchema.ValidId(stableGroupId)) throw new ArgumentException("Invalid group ID.");
            return GroupAssets.DirectoryFor(AppPaths.BaseDataPath, stableGroupId);
        }

        public static string GetGroupShortcutPath(string stableGroupId) =>
            Path.Combine(GetGroupFolderPath(stableGroupId), $"AppGroup-{stableGroupId}.lnk");

        public static string EnsureShortcut(string id)
        {
            var group = GroupStore.RequireGroup(ReadCurrentRoot(), id);
            CreateOrUpdateGroupShortcut(id, group["groupName"]!.GetValue<string>(),
                group["groupIcon"]?.GetValue<string>() ?? "");
            return GetGroupShortcutPath(id);
        }

        internal static (string Type, string? Id) ClassifyTarget(string path)
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return ("launch", null);
            var root = ReadCurrentRoot();
            foreach (var (_, group) in AppGroupConfigSchema.EnumerateGroups(root))
            {
                string id = GroupStore.Id(group);
                if (path.Equals(GetGroupShortcutPath(id), StringComparison.OrdinalIgnoreCase))
                    return ("subgroup", id);
            }
            if (AppGroupConfigSchema.TryGetLegacySubgroupName(path) is string name)
                return ("subgroup", AppGroupConfigSchema.ResolveGroup(root, name, byName: true).Group?.StableId);
            return LocalShortcutArguments(path) is string args
                ? ("subgroup", GroupActivation.ShortcutId(root, args)) : ("launch", null);
        }

        internal static string? LocalShortcutArguments(string path)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
                !path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return null;
            try
            {
                var link = (IWshShortcut)new WshShell().CreateShortcut(path);
                if (string.Equals(link.TargetPath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                    return link.Arguments;
            }
            catch (System.Runtime.InteropServices.COMException ex) { Debug.WriteLine(ex.Message); }
            return null;
        }

        public static void CreateOrUpdateGroupShortcut(string stableGroupId, string groupName, string iconPath)
        {
            WriteShortcut(GetGroupShortcutPath(stableGroupId), stableGroupId, groupName, iconPath);
        }

        internal static void WriteShortcut(string shortcutPath, string stableGroupId, string groupName, string iconPath)
        {
            string? directory = Path.GetDirectoryName(shortcutPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string targetPath = Process.GetCurrentProcess().MainModule?.FileName
                ?? Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "AppGroup.exe");

            if (new FileInfo(shortcutPath).LinkTarget is not null) throw new IOException("Redirected shortcut path.");
            WshShell shell = new();
            IWshShortcut shortcut = (IWshShortcut)shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.Arguments = BuildGroupActivationArguments(stableGroupId);
            shortcut.Description = $"{groupName} - AppGroup Shortcut";
            shortcut.IconLocation = File.Exists(iconPath) ? iconPath : targetPath;
            shortcut.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? AppContext.BaseDirectory;
            shortcut.Save();
        }

        public static async Task LaunchAll(string groupSelector)
        {
            try
            {
                JsonObject root = ReadCurrentRoot();
                JsonObject group = GroupStore.RequireGroup(root, groupSelector);
                JsonArray items = AppGroupConfigSchema.GetItems(group);
                List<Task> launches = new();
                foreach (JsonObject item in items.OfType<JsonObject>())
                {
                    if (item["subgroupId"] is not null || string.Equals(item["type"]?.GetValue<string>(), "subgroup", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string target = item["target"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(target))
                    {
                        continue;
                    }
                    string arguments = item["arguments"]?.GetValue<string>() ?? string.Empty;
                    launches.Add(Task.Run(() => LaunchLegacyCompatible(target, arguments)));
                }
                await Task.WhenAll(launches);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error launching all paths under group '{groupSelector}': {ex.Message}");
            }
        }

        private static void LaunchLegacyCompatible(string target, string arguments)
        {
            try
            {
                ProcessStartInfo startInfo = new()
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c start \"\" \"{target}\" {arguments}",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(startInfo)?.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to launch {target}: {ex.Message}");
            }
        }
    }
}
