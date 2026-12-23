using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static AppGroup.AppGroupConfigSchema;

namespace AppGroup;

internal static class GroupAssets
{
    internal const int MaxBytes = 16 * 1024 * 1024;

    internal static string DirectoryFor(string dataPath, string id)
    {
        if (!ValidId(id)) throw new InvalidDataException("Invalid asset owner.");
        string groups = Path.Combine(dataPath, "Groups");
        string directory = Path.Combine(groups, id);
        CheckDirectory(groups);
        CheckDirectory(directory);
        return directory;
    }

    private static void CheckDirectory(string path)
    {
        if (new DirectoryInfo(path).LinkTarget != null) throw new InvalidDataException("Refusing redirected asset folder.");
    }

    internal static string AssetFolder(string dataPath, string id)
    {
        string folder = Path.Combine(DirectoryFor(dataPath, id), "Assets");
        CheckDirectory(folder);
        return folder;
    }

    internal static bool Owned(string dataPath, string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Supported(Path.GetExtension(path))) return false;
        string relative = Path.GetRelativePath(dataPath, path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Length < 2 || !(segments[0].Equals("Groups", StringComparison.OrdinalIgnoreCase) ||
            segments[0].Equals("Icons", StringComparison.OrdinalIgnoreCase))) return false;
        string current = dataPath;
        foreach (string part in segments)
        {
            if (part is "" or "." or ".." || part.Contains(':')) return false;
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current)) return false;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Refusing redirected icon path.");
        }
        return File.Exists(path);
    }

    internal static void CopyOwnedIcons(JsonObject group, string dataPath, string newId)
    {
        foreach (var (node, key) in GroupArchive.Icons(group))
            if (node[key]?.GetValue<string>() is string path && Owned(dataPath, path))
                node[key] = Copy(dataPath, newId, path);
    }

    internal static bool Supported(string extension) =>
        extension.ToLowerInvariant() is ".ico" or ".png" or ".jpg" or ".jpeg";

    internal static string Copy(string dataPath, string id, string source)
    {
        if (new FileInfo(source).LinkTarget != null) throw new InvalidDataException("Refusing redirected icon.");
        CheckDirectory(Path.GetDirectoryName(source) ?? ".");
        using var input = File.OpenRead(source);
        return Save(dataPath, id, source, ReadBounded(input, MaxBytes));
    }

    internal static byte[] ReadBounded(Stream stream, int limit)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int count;
        while ((count = stream.Read(chunk)) > 0)
        {
            if (buffer.Length + count > limit) throw new InvalidDataException("Backup entry too large.");
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    internal static string Save(string dataPath, string id, string original, byte[] bytes)
    {
        string extension = Path.GetExtension(original).ToLowerInvariant();
        if (!Supported(extension)) throw new InvalidDataException("Unsupported icon format.");
        string folder = AssetFolder(dataPath, id);
        Directory.CreateDirectory(folder);
        string style = original.Contains("grid3") ? "_grid3" : original.Contains("grid") ? "_grid" : "_regular";
        string path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(bytes)) + style + extension);
        if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Refusing redirected icon.");
        if (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new IOException("Icon collision.");
        }
        else
        {
            string temp = path + "." + NewStableId();
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
        return path;
    }
}

internal sealed class GroupArchive : IDisposable
{
    private readonly ZipArchive archive;
    private readonly Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    internal JsonObject Root { get; }

    internal static IEnumerable<(JsonObject Node, string Key)> Icons(JsonObject group)
    {
        yield return (group, "groupIcon");
        foreach (var item in GetItems(group).OfType<JsonObject>()) yield return (item, "icon");
    }

    internal static void Export(GroupStore store, string destination, string dataPath)
    {
        var root = store.Read();
        string temp = destination + "." + NewStableId();
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (_, group) in EnumerateGroups(root))
                {
                    foreach (var (node, key) in Icons(group))
                    {
                        if (node[key]?.GetValue<string>() is not string path || !GroupAssets.Owned(dataPath, path)) continue;
                        string relative = Path.GetRelativePath(dataPath, path).Replace('\\', '/');
                        if (!names.Add(relative)) continue;
                        if (new FileInfo(path).Length > GroupAssets.MaxBytes) throw new InvalidDataException("Icon too large.");
                        zip.CreateEntryFromFile(path, relative);
                    }
                }
                string json = root.ToJsonString();
                if (Encoding.UTF8.GetByteCount(json) > GroupAssets.MaxBytes)
                    throw new InvalidDataException("Configuration too large for backup.");
                using var writer = new StreamWriter(zip.CreateEntry("appgroups.json").Open());
                writer.Write(json);
            }
            using (var check = new GroupArchive(temp)) { }
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    internal GroupArchive(string file)
    {
        archive = ZipFile.OpenRead(file);
        try
        {
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(p => p is ".." or ".") ||
                    !entries.TryAdd(name, entry) || entries.Count > 10000 || entry.Length > GroupAssets.MaxBytes ||
                    (total += entry.Length) > 256L * 1024 * 1024)
                    throw new InvalidDataException("Unsafe, duplicate or excessive archive entry.");
            }
            if (!entries.TryGetValue("appgroups.json", out var config))
                throw new InvalidDataException("Backup has no appgroups.json.");
            using var stream = config.Open();
            byte[] bytes = GroupAssets.ReadBounded(stream, GroupAssets.MaxBytes);
            Root = ParseCurrent(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
        }
        catch { Dispose(); throw; }
    }

    private ZipArchiveEntry? FindIcon(string? path)
    {
        if (path == null || !GroupAssets.Supported(Path.GetExtension(path))) return null;
        string normalized = "/" + path.Replace('\\', '/');
        foreach (string prefix in new[] { "/Groups/", "/Icons/" })
        {
            int offset = normalized.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            while (offset >= 0)
            {
                if (entries.TryGetValue(normalized[(offset + 1)..], out var entry)) return entry;
                offset = normalized.IndexOf(prefix, offset + 1, StringComparison.OrdinalIgnoreCase);
            }
        }
        return null;
    }

    internal byte[]? Preview(string? path)
    {
        var entry = FindIcon(path);
        if (entry == null || entry.Length > 1024 * 1024) return null;
        using var stream = entry.Open();
        return GroupAssets.ReadBounded(stream, 1024 * 1024);
    }

    // Archive names are lookup keys only. Output paths are generated locally.
    internal ImportResult Import(GroupStore store, ISet<string> selected, string dataPath)
    {
        var source = Root.DeepClone().AsObject();
        foreach (var (_, group) in EnumerateGroups(source))
        {
            string id = GroupStore.Id(group);
            if (!selected.Contains(id)) continue;
            foreach (var (node, key) in Icons(group))
            {
                string? path = node[key]?.GetValue<string>();
                var entry = FindIcon(path);
                if (entry == null) continue;
                using var stream = entry.Open();
                byte[] bytes = GroupAssets.ReadBounded(stream, GroupAssets.MaxBytes);
                string local = Path.GetFullPath(Path.Combine(dataPath, entry.FullName));
                if (string.Equals(local, path, StringComparison.OrdinalIgnoreCase) && GroupAssets.Owned(dataPath, local) &&
                    new FileInfo(local).Length == bytes.Length && File.ReadAllBytes(local).SequenceEqual(bytes)) continue;
                node[key] = GroupAssets.Save(dataPath, id, entry.Name, bytes);
            }
            RebuildCompatibilityPath(group);
        }
        return GroupImport.Append(store, source, selected, dataPath);
    }

    public void Dispose() => archive.Dispose();
}
