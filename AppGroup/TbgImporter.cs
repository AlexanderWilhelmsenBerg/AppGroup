using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Storage;

namespace AppGroup {
    public class TbgGroupPreview {
        public required string GroupFolder { get; init; }
        public required string GroupName { get; set; }
        public int ShortcutCount { get; set; }
        public int GroupCol { get; set; }
        public List<string> PathIcons { get; set; } = new List<string>();
        public int AdditionalIconsCount { get; set; }
        public string AdditionalIconsText => AdditionalIconsCount > 0 ? $"+{AdditionalIconsCount}" : string.Empty;
        public string? GroupIconPath { get; set; }

    }

    public static class TbgImporter {
        public static async Task<List<TbgGroupPreview>> ScanGroupsAsync(string configPath) {
            var result = new List<TbgGroupPreview>();

            foreach (string groupPath in Directory.GetDirectories(configPath)) {
                string xmlPath = Path.Combine(groupPath, "ObjectData.xml");
                if (!File.Exists(xmlPath)) continue;

                XDocument doc = XDocument.Load(xmlPath);
                XElement cat = doc.Root ?? throw new InvalidDataException("Missing group data.");

                string? groupName = cat.Element("n")?.Value?.Trim();
                if (string.IsNullOrEmpty(groupName))
                    groupName = Path.GetFileName(groupPath);

                int groupCol = 3;
                if (int.TryParse(cat.Element("Width")?.Value?.Trim(), out int parsedWidth))
                    groupCol = parsedWidth;

                var shortcuts = cat.Element("ShortcutList")?.Elements("ProgramShortcut").ToList()
                                ?? new List<XElement>();

                var iconPaths = new List<string>();
                foreach (XElement sc in shortcuts) {
                    string? filePath = sc.Element("FilePath")?.Value?.Trim();
                    string? shortcutName = sc.Element("n")?.Value?.Trim();
                    if (string.IsNullOrEmpty(filePath)) continue;

                    string? tbgIconPath = null;
                    if (!string.IsNullOrEmpty(shortcutName) && shortcutName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) {
                        string candidate = Path.Combine(groupPath, "Icons", shortcutName + ".png");
                        if (File.Exists(candidate)) tbgIconPath = candidate;
                    }

                    if (tbgIconPath != null) {
                        iconPaths.Add(tbgIconPath);
                    }
                    else {
                        try {
                            string? cached = Path.GetExtension(filePath).Equals(".url", StringComparison.OrdinalIgnoreCase)
                                ? await IconHelper.GetUrlFileIconAsync(filePath)
                                : await IconCache.GetIconPathAsync(filePath);
                            if (!string.IsNullOrEmpty(cached) && File.Exists(cached))
                                iconPaths.Add(cached);
                        }
                        catch { }
                    }
                }

                string? groupIconPath = Path.Combine(groupPath, "GroupImage.png");
                if (!File.Exists(groupIconPath)) groupIconPath = null;

                // Wrap path in StorageFolder only for GroupFolder (needed by ImportSelectedAsync)
                int maxIcons = 7;
                result.Add(new TbgGroupPreview {
                    GroupFolder = groupPath,
                    GroupName = groupName,
                    ShortcutCount = shortcuts.Count,
                    GroupCol = groupCol,
                    PathIcons = iconPaths.Take(maxIcons).ToList(),
                    AdditionalIconsCount = Math.Max(0, iconPaths.Count - maxIcons),
                    GroupIconPath = groupIconPath
                });
            }

            return result;
        }

        internal static async Task<ImportResult> ImportSelectedAsync(List<TbgGroupPreview> selected) {
            var result = await Task.Run(() => {
                var source = AppGroupConfigSchema.CreateEmpty();
                var ids = new HashSet<string>();
                foreach (var preview in selected) {
                    string xml = Path.Combine(preview.GroupFolder, "ObjectData.xml");
                    var group = GroupImport.FromTaskbarGroups(preview.GroupFolder, XElement.Load(xml), AppPaths.BaseDataPath);
                    ids.Add(AppGroupConfigSchema.AddGroup(source, group));
                }
                return GroupImport.Append(JsonConfigHelper.Store, source, ids, AppPaths.BaseDataPath);
            });
            foreach (string id in result.Added) JsonConfigHelper.EnsureShortcut(id);
            return result;
        }

        public static Task<string> ResolveConfigFolderAsync(StorageFolder rootFolder) {
            var root = new DirectoryInfo(rootFolder.Path);

            // Variant 1: root/config
            DirectoryInfo? config = root.GetDirectories("config", SearchOption.TopDirectoryOnly)
                                       .FirstOrDefault();

            // Variant 2: root/*/config (any single subdirectory)
            if (config == null) {
                config = root.GetDirectories("*", SearchOption.TopDirectoryOnly)
                             .Select(d => d.GetDirectories("config", SearchOption.TopDirectoryOnly)
                                           .FirstOrDefault())
                             .FirstOrDefault(d => d != null);
            }

            if (config == null)
                throw new DirectoryNotFoundException(
                    $"Could not find 'config' folder inside '{rootFolder.Path}'.");

            return Task.FromResult(config.FullName);
        }
    }
}