namespace FlexGit.Tests.Unit;

[TestClass]
public class PushParserTests
{
    [DataTestMethod]
    [DataRow("[rejected] (stale info)", PushRejectReason.Stale, "stale info")]
    [DataRow("[rejected] (remote ref updated since checkout)", PushRejectReason.NotIntegrated, "remote ref updated since checkout")]
    [DataRow("[rejected] (non-fast-forward)", PushRejectReason.NonFastForward, "non-fast-forward")]
    [DataRow("[rejected] (fetch first)", PushRejectReason.NonFastForward, "fetch first")]
    [DataRow("[rejected] (already exists)", PushRejectReason.AlreadyExists, "already exists")]
    [DataRow("[remote rejected] (pre-receive hook declined)", PushRejectReason.RemoteRejected, "pre-receive hook declined")]
    [DataRow("[remote rejected] (non-fast-forward)", PushRejectReason.RemoteRejected, "non-fast-forward")]
    [DataRow("[remote failure] (remote failed to report status)", PushRejectReason.Other, "remote failed to report status")]
    [DataRow("[rejected] (needs force)", PushRejectReason.Other, "needs force")]
    [DataRow("[rejected] (atomic push failed)", PushRejectReason.Other, "atomic push failed")]
    public void Parse_RejectedRef_ReportsReason(string summary, PushRejectReason reason, string text)
    {
        var updates = PushPorcelainParser.Parse("To remote\n!\trefs/heads/feature:refs/heads/feature-old\t" + summary + "\nDone\n");

        var update = updates.Single();
        Assert.AreEqual(PushRefStatus.Rejected, update.Status);
        Assert.AreEqual(reason, update.RejectReason);
        Assert.AreEqual(text, update.Reason);
        Assert.AreEqual("refs/heads/feature", update.Source);
        Assert.AreEqual("refs/heads/feature-old", update.Destination);
    }

    [TestMethod]
    public void Parse_AcceptedRefs_HaveNoReason()
    {
        var updates = PushPorcelainParser.Parse(
            "+\trefs/heads/a:refs/heads/a\taf5668a...182cc60 (forced update)\n" +
            "*\trefs/heads/b:refs/heads/b\t[new branch]\n" +
            "=\trefs/heads/c:refs/heads/c\t[up to date]\n");

        Assert.AreEqual(3, updates.Count);
        Assert.IsTrue(updates.All(u => u.RejectReason == PushRejectReason.None && u.Reason == string.Empty));
        Assert.AreEqual(PushRefStatus.Forced, updates[0].Status);
    }

    [TestMethod]
    public void ParseRemoteMessages_KeepsRemoteTextWithoutProgress()
    {
        var standardError =
            "Enumerating objects: 3, done.\n" +
            "remote: Resolving deltas:  50% (1/2)\rremote: Resolving deltas: 100% (2/2), done.        \n" +
            "remote: Protected branch: changes must go through a review.        \n" +
            "remote: \n" +
            "remote:   see https://example.invalid/rules\n" +
            "error: failed to push some refs to 'origin'\n";

        var messages = PushPorcelainParser.ParseRemoteMessages(standardError);

        CollectionAssert.AreEqual(
            new[] { "Protected branch: changes must go through a review.", "  see https://example.invalid/rules" },
            messages.ToArray());
    }
}
