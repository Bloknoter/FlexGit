using System.Text;

namespace FlexGit.Tests.Unit;

[TestClass]
public class StashParserTests
{
    private const string Base = "1111111111111111111111111111111111111111";
    private const string Index = "2222222222222222222222222222222222222222";
    private const string Untracked = "3333333333333333333333333333333333333333";
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Line(string selector, string sha, string subject, string parents) =>
        string.Join("\0", selector, sha, subject, "2026-12-03T18:25:52+01:00", parents) + "\n";

    [DataTestMethod]
    [DataRow("On main: my message", "main", "my message", true)]
    [DataRow("WIP on feature/x: abc1234 Subject: with colon", "feature/x", "abc1234 Subject: with colon", false)]
    [DataRow("On (no branch): detached msg", null, "detached msg", true)]
    [DataRow("WIP on (no branch): abc1234 Initial", null, "abc1234 Initial", false)]
    [DataRow("autostash", null, "autostash", true)]
    [DataRow("Created via \"git stash store\".", null, "Created via \"git stash store\".", true)]
    [DataRow("On main: ", "main", "", true)]
    public void ParseSubject_SplitsBranchAndDescription(string subject, string? branch, string description, bool hasMessage)
    {
        StashParser.ParseSubject(subject, out var parsedBranch, out var parsedDescription, out var parsedHasMessage);

        Assert.AreEqual(branch, parsedBranch);
        Assert.AreEqual(description, parsedDescription);
        Assert.AreEqual(hasMessage, parsedHasMessage);
    }

    [TestMethod]
    public void ParseList_ReadsIndexShaParentsAndSubject()
    {
        var output = Line("stash@{0}", Sha, "WIP on main: abc1234 Initial", Base + " " + Index) +
                     Line("stash@{1}", Index, "On dev: with untracked", Base + " " + Index + " " + Untracked);

        var entries = StashParser.ParseList(output);

        Assert.AreEqual(2, entries.Count);
        var first = entries[0];
        Assert.AreEqual(0, first.Index);
        Assert.AreEqual("stash@{0}", first.Name);
        Assert.AreEqual(Sha, first.Sha);
        Assert.AreEqual("WIP on main: abc1234 Initial", first.Message);
        Assert.AreEqual("main", first.Branch);
        Assert.AreEqual("abc1234 Initial", first.Description);
        Assert.IsFalse(first.HasMessage);
        Assert.AreEqual(Base, first.BaseSha);
        Assert.IsFalse(first.HasUntrackedFiles);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 3, 18, 25, 52, TimeSpan.FromHours(1)), first.Date);

        var second = entries[1];
        Assert.AreEqual(1, second.Index);
        Assert.AreEqual("dev", second.Branch);
        Assert.IsTrue(second.HasMessage);
        Assert.IsTrue(second.HasUntrackedFiles);
    }

    [TestMethod]
    public void ParseNameStatus_ReadsKindsAndRenames()
    {
        var output = "A\0added.txt\0D\0del.txt\0M\0f [1].txt\0T\0link\0R087\0old name.txt\0new name.txt\0";

        var files = StashParser.ParseNameStatus(output);

        CollectionAssert.AreEqual(
            new[] { "Added added.txt", "Deleted del.txt", "Modified f [1].txt", "Modified link", "Renamed old name.txt -> new name.txt" },
            files.Select(f => f.Change + " " + (f.OldPath != null ? f.OldPath + " -> " : "") + f.Path).ToArray());
    }

    [TestMethod]
    public void SplitNul_SkipsEmptyItems()
    {
        CollectionAssert.AreEqual(new[] { "a b", "c/[d].txt" }, StashParser.SplitNul("a b\0c/[d].txt\0").ToArray());
        Assert.AreEqual(0, StashParser.SplitNul("").Count);
    }

    [TestMethod]
    public void ApplyRecord_RoundTrips()
    {
        var record = new StashApplyRecord(Sha, wasPop: true, mergedWithLocalChanges: false, headSha: Base, backupCommit: Index,
            indexTree: Untracked, worktreeTree: Base, paths: ["a b.txt", "dir/[x].txt", "Сцена.txt"]);

        var parsed = StashApplyRecord.Parse(record.Serialize());

        Assert.IsNotNull(parsed);
        Assert.AreEqual(Sha, parsed.StashSha);
        Assert.IsTrue(parsed.WasPop);
        Assert.IsFalse(parsed.MergedWithLocalChanges);
        Assert.AreEqual(Base, parsed.HeadSha);
        Assert.AreEqual(Index, parsed.BackupCommit);
        Assert.AreEqual(Untracked, parsed.IndexTree);
        Assert.AreEqual(Base, parsed.WorktreeTree);
        CollectionAssert.AreEqual(new[] { "a b.txt", "dir/[x].txt", "Сцена.txt" }, parsed.Paths.ToArray());
    }

    [TestMethod]
    public void ApplyRecord_UnbornHeadRoundTrips()
    {
        var record = new StashApplyRecord(Sha, false, true, null, Index, Untracked, Base, []);

        var parsed = StashApplyRecord.Parse(record.Serialize());

        Assert.IsNotNull(parsed);
        Assert.IsNull(parsed.HeadSha);
        Assert.IsTrue(parsed.MergedWithLocalChanges);
        Assert.AreEqual(0, parsed.Paths.Count);
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("garbage")]
    [DataRow("flexgit-stash-apply=2\0stash=aaaa\0")]
    [DataRow("flexgit-stash-apply=1\0stash=aaaa\0pop=1\0paths\0x\0")]
    public void ApplyRecord_RejectsCorruptContent(string content)
    {
        Assert.IsNull(StashApplyRecord.Parse(Encoding.UTF8.GetBytes(content)));
    }
}
