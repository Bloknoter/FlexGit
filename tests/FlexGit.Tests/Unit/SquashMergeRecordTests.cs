namespace FlexGit.Tests.Unit;

[TestClass]
public class SquashMergeRecordTests
{
    private const string Sha1 = "ba2906d0666cf726c7eaadd2cd3db615dedfdf3a";
    private const string Sha2 = "3e757656cf36eca53338e520d134963a44f793f8";
    private const string Zero = "0000000000000000000000000000000000000000";

    [TestMethod]
    public void IndexStates_ReadsAddedModifiedDeletedAndUnmergedPaths()
    {
        var raw = $":100644 000000 {Sha1} {Zero} U\0a.txt\0" +
                  $":000000 100644 {Zero} {Sha2} A\0dir [1]/new file.txt\0" +
                  $":100644 000000 {Sha1} {Zero} D\0gone.txt\0" +
                  $":100644 100755 {Sha1} {Sha2} M\0tool.sh\0";
        var unmerged = $"100644 {Sha1} 1\ta.txt\0100644 {Sha2} 3\ta.txt\0";

        var states = SquashMergeRecord.IndexStates(raw, unmerged);

        Assert.AreEqual(4, states.Count);
        Assert.AreEqual($"100644 {Sha1} 1,100644 {Sha2} 3", states["a.txt"]);
        Assert.AreEqual($"100644 {Sha2} 0", states["dir [1]/new file.txt"]);
        Assert.AreEqual(SquashMergeRecord.Absent, states["gone.txt"]);
        Assert.AreEqual($"100755 {Sha2} 0", states["tool.sh"]);
    }

    [TestMethod]
    public void Record_RoundTrips_AndIncompleteContentIsRejected()
    {
        var index = new Dictionary<string, string>
        {
            ["b.txt"] = SquashMergeRecord.Absent,
            ["a/ü [x].txt"] = $"100644 {Sha1} 1,100644 {Sha2} 2",
        };
        var record = new SquashMergeRecord(Sha1, "origin/feature", Sha2, Sha1, Sha2, Sha1, Sha2, index);

        var bytes = record.Serialize();
        var parsed = SquashMergeRecord.Parse(bytes);

        Assert.IsNotNull(parsed);
        Assert.AreEqual("origin/feature", parsed.Revision);
        Assert.AreEqual(Sha2, parsed.RevisionSha);
        Assert.AreEqual(Sha2, parsed.ResultTree);
        CollectionAssert.AreEqual(new[] { "a/ü [x].txt", "b.txt" }, parsed.Paths.ToArray());
        Assert.AreEqual(index["a/ü [x].txt"], parsed.ResultIndex["a/ü [x].txt"]);
        Assert.IsNull(SquashMergeRecord.Parse(bytes.Take(bytes.Length / 2).ToArray()));
        Assert.IsNull(SquashMergeRecord.Parse(System.Text.Encoding.UTF8.GetBytes("flexgit-stash-apply=1\0")));
    }
}
