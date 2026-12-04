namespace FlexGit.Tests.Integration;

/// <summary>Force push, commits only on one ref, commit counts and merge/rebase blockers.</summary>
[TestClass]
public class BranchControlTests
{
    private static async Task<(GitSandbox Sandbox, string Remote, GitRepository Alice)> CreateRemoteAsync()
    {
        var sandbox = GitSandbox.Create();
        var remote = await sandbox.InitBareRemoteAsync();
        var alice = await sandbox.CloneRepositoryAsync(remote, "alice");
        await sandbox.CommitFileAsync(alice, "shared.txt", "base\n", "Initial");
        await sandbox.GitAsync(alice.WorkingDirectory, "push", "--quiet", "-u", "origin", "main");
        return (sandbox, remote, alice);
    }

    /// <summary>Alice's local "feature" (one commit on main) published on the remote as "feature-old".</summary>
    private static async Task<(GitSandbox Sandbox, string Remote, GitRepository Alice)> CreatePublishedFeatureAsync()
    {
        var (sandbox, remote, alice) = await CreateRemoteAsync();
        await alice.Branches.SwitchAsync("feature", new SwitchOptions { Create = true });
        await sandbox.CommitFileAsync(alice, "f.txt", "one\n", "Feature");
        await sandbox.GitAsync(alice.WorkingDirectory, "push", "--quiet", "origin", "feature:refs/heads/feature-old");
        return (sandbox, remote, alice);
    }

    /// <summary>Bob adds a commit to feature-old on the remote.</summary>
    private static async Task<string> PushAsBobAsync(GitSandbox sandbox, string remote, string content)
    {
        var bobPath = sandbox.PathOf("bob");
        if (!Directory.Exists(bobPath))
        {
            await sandbox.GitAsync(sandbox.Root, "clone", "--quiet", remote, "bob");
            await sandbox.GitAsync(bobPath, "switch", "--quiet", "feature-old");
        }
        var bob = await GitRepository.OpenAsync(bobPath, sandbox.Options);
        await sandbox.GitAsync(bobPath, "pull", "--quiet", "--ff-only");
        var sha = await sandbox.CommitFileAsync(bob, "bob.txt", content, "Bob " + content);
        await sandbox.GitAsync(bobPath, "push", "--quiet", "origin", "feature-old");
        return sha;
    }

    private static async Task<string> RemoteRefAsync(GitSandbox sandbox, string remote, string refName)
        => (await sandbox.GitAsync(remote, "rev-parse", refName)).Trim();

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_ToDifferentlyNamedBranch_FastForwardsForcesAndReportsUpToDate()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;

        await sandbox.CommitFileAsync(alice, "f.txt", "two\n", "Feature 2");
        var fastForward = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");
        Assert.AreEqual(PushStatus.Pushed, fastForward.Status, fastForward.Message);
        Assert.AreEqual(PushRefStatus.FastForward, fastForward.RefUpdates.Single().Status);

        await sandbox.GitAsync(alice.WorkingDirectory, "commit", "--quiet", "--amend", "-m", "Feature 2 (amended)");
        var local = await alice.ResolveRevisionAsync("feature");
        var forced = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");

        Assert.AreEqual(PushStatus.Pushed, forced.Status, forced.Message);
        var update = forced.RefUpdates.Single();
        Assert.AreEqual(PushRefStatus.Forced, update.Status);
        Assert.AreEqual("refs/heads/feature", update.Source);
        Assert.AreEqual("refs/heads/feature-old", update.Destination);
        Assert.AreEqual(local, await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old"));
        Assert.AreEqual(local, await alice.ResolveRevisionAsync("origin/feature-old"));

        var again = await alice.Branches.ForcePushAsync("feature", "origin", "refs/heads/feature-old");
        Assert.AreEqual(PushStatus.UpToDate, again.Status, again.Message);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_FetchedButNotIntegrated_IsRejectedAndRemoteUnchanged()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;
        var bobSha = await PushAsBobAsync(sandbox, remote, "bob\n");
        await alice.FetchAsync();
        await sandbox.GitAsync(alice.WorkingDirectory, "commit", "--quiet", "--amend", "-m", "Feature (amended)");

        var result = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");

        Assert.AreEqual(PushStatus.Rejected, result.Status, result.Message);
        Assert.IsFalse(result.Succeeded);
        var update = result.RefUpdates.Single();
        Assert.AreEqual(PushRefStatus.Rejected, update.Status);
        Assert.AreEqual(PushRejectReason.NotIntegrated, update.RejectReason);
        Assert.AreEqual("refs/heads/feature-old", update.Destination);
        Assert.AreEqual(bobSha, await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_IntegratedRemoteChanges_ThenRebased_IsAllowed()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;
        await PushAsBobAsync(sandbox, remote, "bob\n");
        await alice.FetchAsync();
        await sandbox.GitAsync(alice.WorkingDirectory, "merge", "--quiet", "--ff-only", "origin/feature-old");
        await sandbox.GitAsync(alice.WorkingDirectory, "reset", "--quiet", "--hard", "HEAD~1"); // drop Bob's commit on purpose

        var result = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");

        Assert.AreEqual(PushStatus.Pushed, result.Status, result.Message);
        Assert.AreEqual(await alice.ResolveRevisionAsync("feature"), await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_StaleTrackingRef_IsRejectedAndRemoteUnchanged()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;
        var bobSha = await PushAsBobAsync(sandbox, remote, "bob\n");
        await sandbox.GitAsync(alice.WorkingDirectory, "commit", "--quiet", "--amend", "-m", "Feature (amended)");

        var result = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");

        Assert.AreEqual(PushStatus.Rejected, result.Status, result.Message);
        Assert.AreEqual(PushRejectReason.Stale, result.RefUpdates.Single().RejectReason);
        Assert.AreEqual(GitErrorKind.Rejected, result.Error!.Kind);
        Assert.AreEqual(bobSha, await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_WithoutTrackingRef_RefusesAndSendsNothing()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;
        await sandbox.GitAsync(alice.WorkingDirectory, "push", "--quiet", "origin", "main:refs/heads/unknown");
        await sandbox.GitAsync(alice.WorkingDirectory, "update-ref", "-d", "refs/remotes/origin/unknown");
        var remoteBefore = await RemoteRefAsync(sandbox, remote, "refs/heads/unknown");

        var existing = await alice.Branches.ForcePushAsync("feature", "origin", "unknown");
        Assert.AreEqual(PushStatus.NoTrackingRef, existing.Status, existing.Message);
        Assert.AreEqual(0, existing.RefUpdates.Count);
        Assert.AreEqual(remoteBefore, await RemoteRefAsync(sandbox, remote, "refs/heads/unknown"));

        var missing = await alice.Branches.ForcePushAsync("feature", "origin", "brand-new");
        Assert.AreEqual(PushStatus.NoTrackingRef, missing.Status, missing.Message);
        var remoteRefs = await sandbox.GitAsync(remote, "for-each-ref", "--format=%(refname)");
        Assert.IsFalse(remoteRefs.Contains("brand-new"));

        await sandbox.GitAsync(alice.WorkingDirectory, "config", "remote.origin.fetch", "+refs/heads/main:refs/remotes/origin/main");
        var unmapped = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");
        Assert.AreEqual(PushStatus.NoTrackingRef, unmapped.Status, unmapped.Message);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_RefusedByRemoteHook_ReportsTheRemotesMessage()
    {
        var (sandbox, remote, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;
        var before = await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old");
        var hook = Path.Combine(remote, "hooks", "pre-receive");
        File.WriteAllText(hook, "#!/bin/sh\necho \"Protected branch: changes must go through a review.\" >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await sandbox.GitAsync(alice.WorkingDirectory, "commit", "--quiet", "--amend", "-m", "Feature (amended)");

        var result = await alice.Branches.ForcePushAsync("feature", "origin", "feature-old");

        Assert.AreEqual(PushStatus.Rejected, result.Status, result.Message);
        var update = result.RefUpdates.Single();
        Assert.AreEqual(PushRejectReason.RemoteRejected, update.RejectReason);
        Assert.AreEqual("pre-receive hook declined", update.Reason);
        CollectionAssert.Contains(result.RemoteMessages.ToList(), "Protected branch: changes must go through a review.");
        Assert.AreEqual(before, await RemoteRefAsync(sandbox, remote, "refs/heads/feature-old"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcePush_MissingBranchOrRemote_Fails()
    {
        var (sandbox, _, alice) = await CreatePublishedFeatureAsync();
        using var _ = sandbox;

        var noBranch = await alice.Branches.ForcePushAsync("nope", "origin", "feature-old");
        Assert.AreEqual(PushStatus.Failed, noBranch.Status, noBranch.Message);
        Assert.AreEqual(GitErrorKind.NotFound, noBranch.Error!.Kind);

        var noRemote = await alice.Branches.ForcePushAsync("feature", "upstream", "feature-old");
        Assert.AreEqual(PushStatus.Failed, noRemote.Status, noRemote.Message);
        Assert.AreEqual(GitErrorKind.RemoteNotFound, noRemote.Error!.Kind);

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => alice.Branches.ForcePushAsync("feature", "origin", "-x"));
    }
}
