using System.Text.Json.Nodes;
using static AppGroup.AppGroupConfigSchema;
using static AppGroup.GroupStore;
using Xunit;

namespace AppGroup.Tests;

public sealed class GroupStoreTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("AppGroup-");
    private string Config => Path.Combine(folder.FullName, "appgroups.json");
    private GroupStore Store => new(Config);
    private static string Fixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-v1-appgroups.json"));
    public void Dispose() => folder.Delete(true);

    [Fact]
    public void BackupPrecedesMigrationAndSecondOpenIsByteStable()
    {
        File.WriteAllText(Config, Fixture);
        var bytes = File.ReadAllBytes(Config);
        var root = Store.Read();
        Assert.Equal(bytes, File.ReadAllBytes(Config + ".pre-schema2.bak"));
        Assert.Equal(3, EnumerateGroups(root).Count());
        var work = root["1"]!;
        Assert.True(work["showOnTray"]!.GetValue<bool>());
        Assert.Equal(11, work["labelSize"]!.GetValue<int>());
        Assert.Equal(2, work["items"]!.AsArray().Count);
        Assert.EndsWith("Work_regular.ico", work["groupIcon"]!.GetValue<string>());
        var migrated = File.ReadAllBytes(Config);
        Assert.True(JsonNode.DeepEquals(root, Store.Read()));
        Assert.Equal(migrated, File.ReadAllBytes(Config));
        Assert.Single(folder.GetFiles("*.bak*"));
    }

    [Fact]
    public void InterruptedMigrationKeepsOlderBackupAndRecovers()
    {
        File.WriteAllText(Config, Fixture);
        File.WriteAllText(Config + ".pre-schema2.bak", "partial");
        File.WriteAllText(Config + ".abandoned.tmp", "truncated");
        Store.Read();
        Assert.Equal("partial", File.ReadAllText(Config + ".pre-schema2.bak"));
        Assert.Equal(Fixture, File.ReadAllText(Assert.Single(folder.GetFiles(), file => file.Name.Contains(".bak.")).FullName));
        Assert.False(Migrate(File.ReadAllText(Config)).Changed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"$schemaVersion":3}""")]
    [InlineData("""{"$schemaVersion":null}""")]
    [InlineData("""{"1":{"groupName":"ok","path":{}},"2":null}""")]
    [InlineData("""{"1":{"groupName":"ok","path":{}},"2":{"groupName":"bad","path":[]}}""")]
    [InlineData("""{"1":{"groupName":"ok","path":{"test":{"args":42}}}}""")]
    [InlineData("""{"1":{},"1":{}}""")]
    [InlineData("""{"$schemaVersion":2,"1":{"id":"../escape","groupName":"bad","items":[]}}""")]
    public void CorruptionIsIsolatedWithoutReplacingAnyGroup(string invalid)
    {
        File.WriteAllText(Config, invalid);
        Assert.Throws<ConfigMigrationException>(() => Store.Read());
        Assert.Equal(invalid, File.ReadAllText(Config));
        Assert.Empty(folder.GetFiles("*.bak"));
    }

    [Fact]
    public void BlockedReplacementPreservesOriginalAndBackup()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Config, Fixture);
        using (File.Open(Config, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.True(Record.Exception(() => Store.Read()) is IOException or UnauthorizedAccessException);
        Assert.Equal(Fixture, File.ReadAllText(Config));
        Assert.Equal(Fixture, File.ReadAllText(Config + ".pre-schema2.bak"));
        Assert.Empty(folder.GetFiles("*.tmp"));
        Assert.Equal(3, EnumerateGroups(Store.Read()).Count());
    }

    private static PersistedGroupItem Item(string args) =>
        new(NewStableId(), @"Z:\missing.exe", "App", args, "icon.png", @"Z:\cwd", true, "launch", null, "app!id");

    private static PersistedGroupItem Link(string childId) =>
        new(NewStableId(), $"AppGroup-{childId}.lnk", "", "", "", "", false, "subgroup", childId, null);

    [Fact]
    public void SubgroupPickerKeepsSameNameChoicesSeparateThroughRenameAndRecreation()
    {
        string first = NewStableId(), second = NewStableId(), parent = NewStableId();
        Store.Save(first, null, CreateGroup("Work"), [Item("A")]);
        var other = CreateGroup("Work");
        other["groupIcon"] = "second.ico";
        Store.Save(second, null, other, [Item("B")]);
        var choices = SubgroupChoice.ForParent(Store.Read(), parent);
        Assert.Equal(new[] { first, second }, choices.Select(c => c.Id));
        Assert.NotEqual(choices[0].Detail, choices[1].Detail);
        Assert.Equal("second.ico", choices[1].Icon);

        var link = Link(choices[1].Id);
        Store.Save(parent, null, CreateGroup("Parent"), [link]);
        Store.Change(root => RenameGroup(root, second, "Renamed"));
        var root = Store.Read();
        Assert.Equal("Renamed", SubgroupChoice.ForParent(root, parent).Single(c => c.Id == second).Name);
        Assert.Equal(second, RequireGroup(root, parent)["items"]![0]!["subgroupId"]!.GetValue<string>());
        Store.Delete(second, RequireGroup(root, second));
        Store.Save(NewStableId(), null, CreateGroup("Renamed"), []);
        Store.Save(parent, RequireGroup(Store.Read(), parent), CreateGroup("Parent renamed"), [link]);
        var saved = RequireGroup(Store.Read(), parent)["items"]![0]!.AsObject();
        Assert.Equal(link.Id, Id(saved));
        Assert.Equal(second, saved["subgroupId"]!.GetValue<string>());
        Assert.Null(FindGroupByStableId(Store.Read(), second));
    }

    [Fact]
    public void PickerExcludesSelfAndAncestorsAndSaveRechecksLinksUnderLock()
    {
        string parent = NewStableId(), child = NewStableId(), other = NewStableId();
        Store.Save(parent, null, CreateGroup("Parent"), []);
        Assert.Empty(SubgroupChoice.ForParent(Store.Read(), parent));
        Store.Save(child, null, CreateGroup("Child"), []);
        Store.Save(other, null, CreateGroup("Other"), [Link(child)]);
        var snapshot = RequireGroup(Store.Read(), parent);
        Assert.Equal(2, SubgroupChoice.ForParent(Store.Read(), parent).Count);
        Store.Save(child, RequireGroup(Store.Read(), child), CreateGroup("Child"), [Link(parent)]);
        Assert.Empty(SubgroupChoice.ForParent(Store.Read(), parent.ToUpperInvariant()));
        var before = File.ReadAllBytes(Config);
        foreach (string target in new[] { parent, child, other, NewStableId() })
            Assert.Throws<InvalidOperationException>(() => Store.Save(parent, snapshot, snapshot, [Link(target)]));
        Assert.Equal(before, File.ReadAllBytes(Config));
    }

    [Fact]
    public void SaveEditReorderDuplicateAndDeleteUseIdsEvenWhenTargetsAreMissing()
    {
        var first = Item("--first");
        var second = Item("--second");
        string id = NewStableId();
        var data = CreateGroup("Apps");
        Store.Save(id, null, data, [first, second]);
        var original = RequireGroup(Store.Read(), id);
        Assert.Equal(2, GetItems(original).Count);
        Assert.Single(original["path"]!.AsObject());
        Store.ReorderItems(id, original, [second.Id, first.Id], null);
        var snapshot = RequireGroup(Store.Read(), id);
        Assert.Equal("--second", snapshot["items"]![0]!["arguments"]!.GetValue<string>());
        data["groupName"] = "Renamed";
        Store.Save(id, snapshot, data, [second, first with { Target = "repaired.exe", Arguments = "-a", Icon = "new.png" }]);
        var item = RequireGroup(Store.Read(), id)["items"]![1]!.AsObject();
        Assert.Equal(first.Id, Id(item));
        Assert.Equal("repaired.exe", item["target"]!.GetValue<string>());
        Assert.Equal(@"Z:\cwd", item["workingDirectory"]!.GetValue<string>());
        Assert.Equal("app!id", item["appIdentity"]!.GetValue<string>());
        Assert.True(item["runAsAdministrator"]!.GetValue<bool>());
        string copy = Store.Duplicate(id);
        Assert.NotEqual(id, copy);
        Assert.NotEqual(first.Id, Id(RequireGroup(Store.Read(), copy)["items"]![1]!.AsObject()));
        Store.Delete(id, RequireGroup(Store.Read(), id));
        Assert.Throws<InvalidOperationException>(() => Store.Save(id, snapshot, data, [first]));
        Store.Save(NewStableId(), null, data, [Item("")]);
        Assert.Null(FindGroupByStableId(Store.Read(), id));
    }

    [Fact]
    public void ConcurrentStoresPreserveUnrelatedChangesAndRejectStaleEdits()
    {
        File.WriteAllText(Config, Fixture);
        var root = Store.Read();
        var work = root["1"]!.AsObject();
        string id = Id(work);
        Parallel.For(0, 8, _ => Store.Save(NewStableId(), null, CreateGroup("Same"), [Item("")]));
        Store.Change(current => RenameGroup(current, id, "Updated elsewhere"));
        Assert.Throws<InvalidOperationException>(() => Store.Save(id, work, CreateGroup("stale"), []));
        Assert.Throws<InvalidOperationException>(() => Store.Delete(id, work));
        Assert.Throws<InvalidOperationException>(() => Store.ReorderItems(id, work, [], null));
        Assert.Equal(11, EnumerateGroups(Store.Read()).Count());
        Assert.Equal("Updated elsewhere", FindGroupByStableId(Store.Read(), id)!.DisplayName);
        Assert.True(JsonNode.DeepEquals(root["2"], Store.Read()["2"]));
    }

    [Fact]
    public void FilteredDragPreservesHiddenGroupMetadataAndNumericJumpListRouting()
    {
        File.WriteAllText(Config, Fixture);
        Store.Change(current => current["future"] = 42);
        var old = Store.Read();
        string first = Id(old["1"]!.AsObject()), last = Id(old["3"]!.AsObject());
        Store.ReorderGroups([first, last], [last, first]);
        var current = Store.Read();
        Assert.True(JsonNode.DeepEquals(old["2"], current["2"]));
        Assert.Equal(42, current["future"]!.GetValue<int>());
        Assert.Equal(last, Id(current["1"]!.AsObject()));
        Assert.Equal(first, GroupActivation.Parse(current, "EditGroupWindow", "--id=1").Id);
        Assert.Equal(last, GroupActivation.Parse(current, "LaunchAll", "--groupId=3").Id);
        Store.Delete(first, RequireGroup(current, first));
        Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(Store.Read(), "EditGroupWindow", "--id=1"));
    }

    [Fact]
    public void TypedRequestsNeverFallBackEvenWhenNameIsAnotherGroupsId()
    {
        var root = CreateEmpty();
        string first = AddGroup(root, CreateGroup("same"));
        string second = AddGroup(root, CreateGroup("SAME"));
        string named = AddGroup(root, CreateGroup(first));
        string unknown = NewStableId();
        AddGroup(root, CreateGroup(unknown));
        Assert.Equal(first, GroupActivation.Parse(root, "--group", first).Id);
        Assert.Equal(second, GroupActivation.Parse(root, "--group=" + second).Id);
        Assert.Equal(named, GroupActivation.Parse(root, first).Id);
        Assert.Equal(named, GroupActivation.Parse(root, "LaunchAll", "--groupName=" + first).Id);
        Assert.Equal(named, GroupActivation.ShortcutId(root, $"\"{first}\""));
        Assert.Null(GroupActivation.ShortcutId(root, "\"same\""));
        Assert.False(GroupActivation.MatchesPin("\"same\"", first, null));
        Assert.False(GroupActivation.MatchesPin(first, first, null));
        Assert.True(GroupActivation.MatchesPin(first, named, first));
        Assert.True(GroupActivation.MatchesPin(GroupActivation.Arguments(second), second, null));
        Assert.False(GroupActivation.MatchesPin(GroupActivation.Arguments(first), second, "same"));
        Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(root, "same"));
        foreach (var verb in new[] { "LaunchAll", "EditGroupWindow" })
        {
            Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(root, verb, "--group", unknown));
            Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(root, verb, "--group", "same"));
        }
        Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(root, "--group", unknown));
        Assert.Throws<InvalidOperationException>(() => GroupActivation.Parse(root, "--group", "same", "--group", second));
    }

    [Fact]
    public void DeletedAndAmbiguousChildrenCannotRebindAfterRenameOrRecreation()
    {
        File.WriteAllText(Config, Fixture);
        var root = Store.Read();
        string child = Id(root["2"]!.AsObject()), parent = Id(root["3"]!.AsObject());
        Store.Change(current => {
            RenameGroup(current, parent, "Parent renamed");
            RenameGroup(current, child, "Child renamed");
            AddGroup(current, CreateGroup("Child renamed"));
        });
        Store.Delete(child, RequireGroup(Store.Read(), child));
        Store.Save(NewStableId(), null, CreateGroup("Child"), []);
        Assert.Equal(child, RequireGroup(Store.Read(), parent)["items"]![0]!["subgroupId"]!.GetValue<string>());
        Assert.Null(FindGroupByStableId(Store.Read(), child));

        var legacy = JsonNode.Parse(Fixture)!.AsObject();
        legacy["4"] = legacy["2"]!.DeepClone();
        var ambiguous = ParseCurrent(legacy.ToJsonString());
        var unresolved = ambiguous["3"]!["items"]![0]!;
        Assert.Null(unresolved["subgroupId"]);
        Assert.Equal("subgroup", unresolved["type"]!.GetValue<string>());
        ambiguous.Remove("4");
        Assert.Null(ParseCurrent(ambiguous.ToJsonString())["3"]!["items"]![0]!["subgroupId"]);
    }
}
