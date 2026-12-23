using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using IWshRuntimeLibrary;
using static AppGroup.AppGroupConfigSchema;
using static AppGroup.GroupStore;
using Xunit;

namespace AppGroup.Tests;

public sealed class GroupImportTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("AppGroup-");
    private string Archive => Path.Combine(folder.FullName, "backup.agz");
    private GroupStore Destination => new(Path.Combine(folder.FullName, "target.json"));
    public void Dispose() => folder.Delete(true);

    private static HashSet<string> All(JsonObject root) => EnumerateGroups(root).Select(g => Id(g.Value)).ToHashSet();

    private void Zip(string json, params (string Name, string Data)[] entries)
    {
        using var zip = ZipFile.Open(Archive, ZipArchiveMode.Create);
        foreach (var (name, data) in entries.Append(("appgroups.json", json)))
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(data);
        }
    }

    [Fact]
    public void AgzPreservesOrderedTargetsAppearanceAndUnknownFieldsAcrossRoots()
    {
        string sourcePath = Path.Combine(folder.FullName, "source");
        var store = new GroupStore(Path.Combine(sourcePath, "appgroups.json"));
        var group = CreateGroup("Work");
        string id = Id(group);
        string icon = GroupAssets.Save(sourcePath, id, "picture.ico", [1, 2, 3]);
        group["groupIcon"] = icon;
        group["extra"] = "preserved";
        group["showLabels"] = true;
        string first = AddItem(group, CreateItem("missing", "One", "a", "wd", icon, true, appIdentity: "identity"));
        string second = AddItem(group, CreateItem("missing", "Two", "b"));
        store.Change(root => AddGroup(root, group));
        GroupArchive.Export(store, Archive, sourcePath);
        using var backup = new GroupArchive(Archive);
        Assert.Equal(1, backup.Import(store, All(backup.Root), sourcePath).Skipped);
        var result = backup.Import(Destination, All(backup.Root), folder.FullName);
        Assert.Equal(id, Assert.Single(result.Added));
        var restored = RequireGroup(Destination.Read(), id);
        Assert.True(restored["showLabels"]!.GetValue<bool>());
        Assert.Equal("preserved", restored["extra"]!.GetValue<string>());
        Assert.Equal([first, second], GetItems(restored).OfType<JsonObject>().Select(Id).ToArray());
        Assert.Equal("identity", restored["items"]![0]!["appIdentity"]!.GetValue<string>());
        string file = restored["groupIcon"]!.GetValue<string>();
        Assert.NotEqual(icon, file);
        Assert.Equal(File.ReadAllBytes(icon), File.ReadAllBytes(file));
        Assert.Equal(1, backup.Import(Destination, All(backup.Root), folder.FullName).Skipped);
    }

    [Fact]
    public void LegacyBackupImportsOnlyCheckedIdsAndSkipsMissingTargetChecks()
    {
        string fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-v1-appgroups.json"));
        Zip(fixture, ("Groups/Work/Work/Work_regular.ico", "icon"), ("Groups/Work/Work.lnk", "ignored"));
        using var backup = new GroupArchive(Archive);
        string id = Id(backup.Root["1"]!.AsObject());
        var ids = new HashSet<string> { id };
        Destination.Change(root => AddGroup(root, CreateGroup("Work")));
        Assert.Equal(id, Assert.Single(backup.Import(Destination, ids, folder.FullName).Added));
        Assert.Equal(2, All(Destination.Read()).Count);
        var work = RequireGroup(Destination.Read(), id);
        Assert.Equal(2, GetItems(work).Count);
        Assert.Equal("icon", File.ReadAllText(work["groupIcon"]!.GetValue<string>()));
        Assert.Empty(folder.GetFiles("*.lnk", SearchOption.AllDirectories));
        Assert.Equal(1, backup.Import(Destination, ids, folder.FullName).Skipped);
    }

    [Fact]
    public void ConflictingChildCopiesParentAndRemapsReferencesWithoutOverwritingOriginals()
    {
        var root = CreateEmpty();
        var child = CreateGroup("Same");
        string item = AddItem(child, CreateItem("gone"));
        string childId = AddGroup(root, child);
        var parent = CreateGroup("Same");
        AddItem(parent, CreateItem("", subgroupId: childId));
        string parentId = AddGroup(root, parent);
        var selected = All(root);
        GroupImport.Append(Destination, root, selected);
        RenameGroup(root, childId, "Incoming");
        Zip(root.ToJsonString());
        using var backup = new GroupArchive(Archive);
        var result = backup.Import(Destination, selected, folder.FullName);
        Assert.Equal(2, result.Copies);
        var merged = Destination.Read();
        Assert.Equal(4, All(merged).Count);
        var newChild = RequireGroup(merged, result.Added[0]);
        var newParent = RequireGroup(merged, result.Added[1]);
        Assert.NotEqual(item, Id(newChild["items"]![0]!.AsObject()));
        Assert.Equal(Id(newChild), newParent["items"]![0]!["subgroupId"]!.GetValue<string>());
        Assert.Equal(childId, RequireGroup(merged, parentId)["items"]![0]!["subgroupId"]!.GetValue<string>());
        Assert.Equal("Same", RequireGroup(merged, childId)["groupName"]!.GetValue<string>());
        Assert.Equal(2, backup.Import(Destination, selected, folder.FullName).Skipped);
    }

    [Fact]
    public void NewParentOfConflictingChildAlsoSkipsOnRepeat()
    {
        var root = CreateEmpty();
        string child = AddGroup(root, CreateGroup("Child"));
        GroupImport.Append(Destination, root, All(root));
        RenameGroup(root, child, "Incoming");
        var parent = CreateGroup("Parent");
        AddItem(parent, CreateItem("", subgroupId: child));
        AddGroup(root, parent);
        Assert.Equal(2, GroupImport.Append(Destination, root, All(root)).Added.Count);
        Assert.Equal(2, GroupImport.Append(Destination, root, All(root)).Skipped);
    }

    [Fact]
    public void SubsetCannotBindAnOmittedConflictingChild()
    {
        var root = CreateEmpty();
        string child = AddGroup(root, CreateGroup("Other"));
        var parent = CreateGroup("Parent");
        AddItem(parent, CreateItem("", subgroupId: child));
        string id = AddGroup(root, parent);
        GroupImport.Append(Destination, root, new HashSet<string> { child });
        RenameGroup(root, child, "Changed");
        var result = GroupImport.Append(Destination, root, new HashSet<string> { id });
        Assert.Equal(1, result.Unresolved);
        var item = RequireGroup(Destination.Read(), id)["items"]![0]!;
        Assert.Null(item["subgroupId"]);
        Assert.Equal(child, item["unresolvedSubgroupId"]!.GetValue<string>());
    }

    [Fact]
    public void CollidingItemInUnrelatedGroupGetsItsOwnRepeatableIdentity()
    {
        var first = CreateGroup("Same");
        string item = AddItem(first, CreateItem("a"));
        Destination.Change(root => AddGroup(root, first));
        var second = first.DeepClone().AsObject();
        second["id"] = NewStableId();
        var root = CreateEmpty();
        string id = AddGroup(root, second);
        GroupImport.Append(Destination, root, All(root));
        Assert.NotEqual(item, Id(RequireGroup(Destination.Read(), id)["items"]![0]!.AsObject()));
        Assert.Equal(1, GroupImport.Append(Destination, root, All(root)).Skipped);
    }

    [Fact]
    public void TbgPreservesDuplicateMissingTargetsAndIndependentIcons()
    {
        var category = XElement.Parse("""
            <Category><n>../name</n><Width>7</Width><ShortcutList>
            <ProgramShortcut><FilePath>missing</FilePath><n>Icon</n><Arguments>one</Arguments></ProgramShortcut>
            <ProgramShortcut><FilePath>missing</FilePath><n>../escape</n><Arguments>two</Arguments></ProgramShortcut>
            </ShortcutList></Category>
            """);
        var root = CreateEmpty();
        foreach (string name in new[] { "first", "second" })
        {
            string dir = folder.CreateSubdirectory(name).FullName;
            File.WriteAllText(Path.Combine(dir, "GroupIcon.ico"), name);
            var group = GroupImport.FromTaskbarGroups(dir, category, folder.FullName);
            string id = AddGroup(root, group);
            string path = group["groupIcon"]!.GetValue<string>();
            Assert.StartsWith(GroupAssets.DirectoryFor(folder.FullName, id), path);
            Assert.Equal(name, File.ReadAllText(path));
            Assert.Equal(2, GetItems(group).Count);
            Assert.Equal("two", group["items"]![1]!["arguments"]!.GetValue<string>());
            Assert.Equal("", group["items"]![1]!["icon"]!.GetValue<string>());
        }
        Assert.Equal(2, GroupImport.Append(Destination, root, All(root)).Added.Count);
        Assert.Equal(2, GroupImport.Append(Destination, root, All(root)).Skipped);
    }

    [Theory]
    [InlineData("Groups/../escape.ico")]
    [InlineData(@"Groups\..\escape.png")]
    [InlineData("C:/outside.ico")]
    [InlineData("APPGROUPS.JSON")]
    [InlineData("/outside")]
    public void UnsafeEntriesAreRejectedBeforeImport(string name)
    {
        Zip("{}", (name, "ignored"));
        Assert.Throws<InvalidDataException>(() => new GroupArchive(Archive));
        Assert.Single(folder.GetFiles());
    }

    [Fact]
    public void LocalMigrationReadsCopiedAppGroupLinksOnlyOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        string linkPath = Path.Combine(folder.FullName, "renamed.lnk");
        var shortcut = (IWshShortcut)new WshShell().CreateShortcut(linkPath);
        shortcut.TargetPath = Environment.ProcessPath!;
        shortcut.Arguments = "\"Child\"";
        shortcut.Save();
        string path = Path.Combine(folder.FullName, "appgroups.json");
        File.WriteAllText(path, new JsonObject {
            ["1"] = new JsonObject { ["groupName"] = "Parent", ["path"] = new JsonObject { [linkPath] = new JsonObject() } },
            ["2"] = new JsonObject { ["groupName"] = "Child", ["path"] = new JsonObject() }
        }.ToJsonString());
        var store = new GroupStore(path, JsonConfigHelper.LocalShortcutArguments);
        var root = store.Read();
        File.Delete(linkPath);
        Assert.Equal(Id(root["2"]!.AsObject()), store.Read()["1"]!["items"]![0]!["subgroupId"]!.GetValue<string>());
    }

    [Fact]
    public void WindowsShortcutKeepsTypedArgumentsThroughShellRoundTrip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = CreateEmpty();
        foreach (int i in Enumerable.Range(1, 2))
        {
            string id = AddGroup(root, CreateGroup("Same"));
            string directory = GroupAssets.DirectoryFor(folder.FullName, id);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"AppGroup-{id}.lnk");
            JsonConfigHelper.WriteShortcut(path, id, "Same", "");
            var saved = (IWshShortcut)new WshShell().CreateShortcut(path);
            Assert.Equal(Environment.ProcessPath, saved.TargetPath, ignoreCase: true);
            Assert.Equal(GroupActivation.Arguments(id), JsonConfigHelper.LocalShortcutArguments(path));
            Assert.Equal(id, GroupActivation.ShortcutId(root, saved.Arguments));
            Assert.Equal(i, folder.GetFiles("*.lnk", SearchOption.AllDirectories).Length);
        }
    }
}
