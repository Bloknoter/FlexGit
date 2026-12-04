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
    public async Task Count_ExplicitTips_MatchesTheLog()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "a.txt", "1\n", "Base");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        await sandbox.CommitFileAsync(repo, "f.txt", "1\n", "Feature 1");
        await sandbox.CommitFileAsync(repo, "f.txt", "2\n", "Feature 2");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        await sandbox.CommitFileAsync(repo, "m.txt", "1\n", "Main 1");

        var tips = new LogQuery { Revisions = new[] { "main", "feature" }, MaxCount = 1000 };
        Assert.AreEqual((await repo.History.GetLogAsync(tips)).Count, await repo.History.CountAsync(tips));
        Assert.AreEqual(4, await repo.History.CountAsync(tips));
        Assert.AreEqual(2, await repo.History.CountAsync(new LogQuery { Revisions = new[] { "feature", "^main" } }));
        Assert.AreEqual(0, await repo.History.CountAsync(new LogQuery { Revisions = new string[0], Revision = "main" }), "an empty tip list selects nothing");

        var empty = await sandbox.InitRepositoryAsync("empty");
        var missing = await Assert.ThrowsExceptionAsync<GitCommandException>(() => empty.History.CountAsync(new LogQuery { Revisions = new[] { "nope" } }));
        Assert.AreEqual(GitErrorKind.NotFound, missing.Error.Kind, "a missing tip isn't an unborn HEAD");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Count_RangesRevisionsPathsFirstParentAndUnbornHead()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        Assert.AreEqual(0, await repo.History.CountAsync());

        await sandbox.CommitFileAsync(repo, "a.txt", "1", "A1");
        await sandbox.CommitFileAsync(repo, "b.txt", "1", "B1");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        await sandbox.CommitFileAsync(repo, "dir [1]/c.txt", "1", "C1");
        await sandbox.CommitFileAsync(repo, "a.txt", "2", "A2");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        await sandbox.CommitFileAsync(repo, "m.txt", "1", "M1");
        await sandbox.GitAsync(repo.WorkingDirectory, "merge", "--quiet", "--no-ff", "-m", "Merge feature", "feature");

        Assert.AreEqual(6, await repo.History.CountAsync());
        Assert.AreEqual(4, await repo.History.CountAsync(new LogQuery { FirstParentOnly = true }));
        Assert.AreEqual(4, await repo.History.CountAsync(new LogQuery { Revision = "feature" }));
        Assert.AreEqual(2, await repo.History.CountAsync(new LogQuery { Revision = "feature..main" }));
        Assert.AreEqual(0, await repo.History.CountAsync(new LogQuery { Revision = "main..feature" }));
        Assert.AreEqual(2, await repo.History.CountAsync(new LogQuery { Path = "a.txt" }));
        Assert.AreEqual(1, await repo.History.CountAsync(new LogQuery { Path = "dir [1]/c.txt" }));
        Assert.AreEqual(6, await repo.History.CountAsync(new LogQuery { MaxCount = 1, Skip = 3 }), "paging doesn't limit a count");

        // FlexGit's internal refs don't count with AllRefs.
        var tree = (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD^{tree}")).Trim();
        var hidden = (await sandbox.GitAsync(repo.WorkingDirectory, "commit-tree", "-m", "hidden", tree)).Trim();
        await sandbox.GitAsync(repo.WorkingDirectory, "update-ref", "refs/flexgit/test", hidden);
        Assert.AreEqual(6, await repo.History.CountAsync(new LogQuery { AllRefs = true }));

        var error = await Assert.ThrowsExceptionAsync<GitCommandException>(() => repo.History.CountAsync(new LogQuery { Revision = "nope" }));
        Assert.AreEqual(GitErrorKind.NotFound, error.Kind);
    }

    /// <summary>Alice on main with a local "feature" of three commits (f1, f2, f3, oldest first).</summary>
    private static async Task<(GitSandbox Sandbox, string Remote, GitRepository Alice, string[] Feature)> CreateFeatureOfThreeAsync()
    {
        var (sandbox, remote, alice) = await CreateRemoteAsync();
        await alice.Branches.SwitchAsync("feature", new SwitchOptions { Create = true });
        var f1 = await sandbox.CommitFileAsync(alice, "f1.txt", "1", "F1");
        var f2 = await sandbox.CommitFileAsync(alice, "f2.txt", "2", "F2");
        var f3 = await sandbox.CommitFileAsync(alice, "f3.txt", "3", "F3");
        await alice.Branches.SwitchAsync("main");
        return (sandbox, remote, alice, new[] { f1, f2, f3 });
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnlyOn_LocalBranch_ListsNewestFirstWithLimitAndTotal()
    {
        var (sandbox, _, alice, f) = await CreateFeatureOfThreeAsync();
        using var _ = sandbox;

        var all = await alice.Branches.ListCommitsOnlyOnAsync("feature");
        Assert.AreEqual(3, all.TotalCount);
        CollectionAssert.AreEqual(new[] { f[2], f[1], f[0] }, all.Commits.Select(c => c.Sha).ToArray());
        Assert.IsFalse(all.HasMore);

        var limited = await alice.Branches.ListCommitsOnlyOnAsync("refs/heads/feature", 1);
        Assert.AreEqual(3, limited.TotalCount);
        Assert.AreEqual(f[2], limited.Commits.Single().Sha);
        Assert.IsTrue(limited.HasMore);

        var countOnly = await alice.Branches.ListCommitsOnlyOnAsync("feature", 0);
        Assert.AreEqual(3, countOnly.TotalCount);
        Assert.AreEqual(0, countOnly.Commits.Count);

        await Assert.ThrowsExceptionAsync<ArgumentOutOfRangeException>(() => alice.Branches.ListCommitsOnlyOnAsync("feature", -1));
        var error = await Assert.ThrowsExceptionAsync<GitCommandException>(() => alice.Branches.ListCommitsOnlyOnAsync("nope"));
        Assert.AreEqual(GitErrorKind.NotFound, error.Kind);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnlyOn_TagsAndRemoteTrackingBranchesKeepCommits_InternalRefsDoNot()
    {
        var (sandbox, _, alice, f) = await CreateFeatureOfThreeAsync();
        using var _ = sandbox;

        await sandbox.GitAsync(alice.WorkingDirectory, "tag", "-a", "-m", "Tag", "v1", f[0]);
        await sandbox.GitAsync(alice.WorkingDirectory, "push", "--quiet", "origin", f[1] + ":refs/heads/shared");
        foreach (var hiddenRef in new[] { "refs/flexgit/test", "refs/original/refs/heads/feature", "refs/stash", "refs/notes/x" })
            await sandbox.GitAsync(alice.WorkingDirectory, "update-ref", hiddenRef, f[2]);

        var only = await alice.Branches.ListCommitsOnlyOnAsync("feature");
        Assert.AreEqual(1, only.TotalCount);
        Assert.AreEqual(f[2], only.Commits.Single().Sha);

        await sandbox.GitAsync(alice.WorkingDirectory, "merge", "--quiet", "--ff-only", "feature");
        Assert.AreEqual(0, (await alice.Branches.ListCommitsOnlyOnAsync("feature")).TotalCount);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnlyOn_HeadCountsWhenItPointsElsewhere_SymbolicRefsDoNot()
    {
        var (sandbox, _, alice, f) = await CreateFeatureOfThreeAsync();
        using var _ = sandbox;

        // The current branch keeps its own commits: HEAD on it is the same ref.
        await alice.Branches.SwitchAsync("feature");
        Assert.AreEqual(3, (await alice.Branches.ListCommitsOnlyOnAsync("feature")).TotalCount);

        // A detached HEAD at the tip keeps all of them.
        await sandbox.GitAsync(alice.WorkingDirectory, "switch", "--quiet", "--detach", "feature");
        Assert.AreEqual(0, (await alice.Branches.ListCommitsOnlyOnAsync("feature")).TotalCount);
        await sandbox.GitAsync(alice.WorkingDirectory, "switch", "--quiet", "main");

        // origin/main has a commit local main dropped; origin/HEAD points to origin/main but isn't another ref.
        var pushed = await sandbox.CommitFileAsync(alice, "m2.txt", "2", "M2");
        await sandbox.GitAsync(alice.WorkingDirectory, "push", "--quiet", "origin", "main");
        await sandbox.GitAsync(alice.WorkingDirectory, "reset", "--quiet", "--hard", "HEAD~1");
        await sandbox.GitAsync(alice.WorkingDirectory, "remote", "set-head", "origin", "main");
        var remoteOnly = await alice.Branches.ListCommitsOnlyOnAsync("origin/main");
        Assert.AreEqual(1, remoteOnly.TotalCount);
        Assert.AreEqual(pushed, remoteOnly.Commits.Single().Sha);
        Assert.AreEqual(1, (await alice.Branches.ListCommitsOnlyOnAsync("refs/remotes/origin/main")).TotalCount);
        Assert.AreEqual(1, (await alice.Branches.ListCommitsOnlyOnAsync("origin/HEAD")).TotalCount, "a symbolic ref means its target");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task OnlyOn_ThousandsOfRefs_UsesStdin()
    {
        var (sandbox, _, alice, f) = await CreateFeatureOfThreeAsync();
        using var _ = sandbox;
        var main = (await sandbox.GitAsync(alice.WorkingDirectory, "rev-parse", "main")).Trim();
        var commands = new System.Text.StringBuilder();
        for (var i = 0; i < 3000; i++)
            commands.Append($"create refs/tags/release/very-long-tag-name-to-fill-the-command-line-{i:D5} {main}\n");
        var runner = await sandbox.GetRunnerAsync();
        var created = await runner.RunAsync(new GitRunRequest("update-ref", "--stdin")
        {
            WorkingDirectory = alice.WorkingDirectory,
            StandardInput = System.Text.Encoding.UTF8.GetBytes(commands.ToString())
        }, CancellationToken.None);
        Assert.IsTrue(created.Succeeded, created.StandardError);

        var only = await alice.Branches.ListCommitsOnlyOnAsync("feature", 2);
        Assert.AreEqual(3, only.TotalCount);
        CollectionAssert.AreEqual(new[] { f[2], f[1] }, only.Commits.Select(c => c.Sha).ToArray());
    }

    /// <summary>
    /// main: a.txt, s.txt (and m.txt when <paramref name="mainMoves"/>); feature adds "dir [1]/new file.txt" and
    /// "d/inner.txt" and changes a.txt. main is checked out.
    /// </summary>
    private static async Task<GitRepository> CreateMergeScenarioAsync(GitSandbox sandbox, bool mainMoves)
    {
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "a.txt", "base\n", "Base a");
        await sandbox.CommitFileAsync(repo, "s.txt", "base\n", "Base s");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        GitSandbox.WriteFile(repo, "dir [1]/new file.txt", "theirs\n");
        GitSandbox.WriteFile(repo, "d/inner.txt", "theirs\n");
        GitSandbox.WriteFile(repo, "a.txt", "feature\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Feature");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        if (mainMoves)
            await sandbox.CommitFileAsync(repo, "m.txt", "main\n", "Main");
        return repo;
    }

    [DataTestMethod]
    [Timeout(120_000)]
    [DataRow(false, FastForwardMode.Never, false, DisplayName = "merge --no-ff")]
    [DataRow(false, FastForwardMode.Auto, true, DisplayName = "merge --squash")]
    [DataRow(true, FastForwardMode.Auto, false, DisplayName = "fast-forward")]
    [DataRow(true, FastForwardMode.Auto, true, DisplayName = "fast-forward --squash")]
    public async Task Merge_UntrackedFilesInTheWay_ListsThemAndChangesNothing(bool fastForward, FastForwardMode mode, bool squash)
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: !fastForward);
        GitSandbox.WriteFile(repo, "dir [1]/new file.txt", "mine\n");
        GitSandbox.WriteFile(repo, "d/inner.txt", "mine too\n");
        GitSandbox.WriteFile(repo, "unrelated.txt", "x\n");
        var head = await repo.ResolveRevisionAsync("HEAD");

        var result = await repo.MergeAsync("feature", new MergeOptions { FastForward = mode, Squash = squash });

        Assert.AreEqual(MergeStatus.UntrackedFilesWouldBeOverwritten, result.Status, result.Message);
        Assert.IsFalse(result.Succeeded);
        CollectionAssert.AreEqual(new[] { "d/inner.txt", "dir [1]/new file.txt" }, result.BlockingUntrackedFiles.ToArray());
        Assert.AreEqual(0, result.BlockingLocalChanges.Count);
        Assert.AreEqual(head, await repo.ResolveRevisionAsync("HEAD"));
        Assert.AreEqual("mine\n", GitSandbox.ReadFile(repo.WorkingDirectory, "dir [1]/new file.txt"));
        Assert.IsFalse(File.Exists(Path.Combine(repo.GitDirectory, "SQUASH_MSG")));
        Assert.IsFalse(File.Exists(Path.Combine(repo.GitDirectory, "MERGE_HEAD")));
        Assert.IsTrue((await repo.GetStatusAsync()).Entries.All(e => e.IsUntracked), "only the untracked files are changed");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Merge_UntrackedFileWhereTheirFolderGoes_IsListed()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: true);
        GitSandbox.WriteFile(repo, "d", "a file where feature has a folder\n");

        var result = await repo.MergeAsync("feature", new MergeOptions { FastForward = FastForwardMode.Never });

        Assert.AreEqual(MergeStatus.UntrackedFilesWouldBeOverwritten, result.Status, result.Message);
        CollectionAssert.AreEqual(new[] { "d" }, result.BlockingUntrackedFiles.ToArray());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task BlockingPaths_IgnoredFilesInTheWay_AreListedWhenGitNamesUntrackedFiles()
    {
        // git's "recursive" strategy (the default before 2.34) refuses to overwrite ignored files; ort overwrites them.
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: true);
        File.WriteAllText(Path.Combine(repo.GitDirectory, "info", "exclude"), "d/\n*.txt\n");
        GitSandbox.WriteFile(repo, "d/inner.txt", "my ignored file\n");
        GitSandbox.WriteFile(repo, "other.txt", "ignored, but feature doesn't touch it\n");
        var head = await repo.ResolveRevisionAsync("HEAD");
        var feature = (await repo.ResolveRevisionAsync("feature"))!;

        var (untracked, local) = await BlockingPathFinder.ForMergeAsync(repo.Context, head, feature, false, includeIgnored: true, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "d/inner.txt" }, untracked);
        Assert.AreEqual(0, local.Count);
        var (withoutIgnored, _) = await BlockingPathFinder.ForMergeAsync(repo.Context, head, feature, false, includeIgnored: false, CancellationToken.None);
        Assert.AreEqual(0, withoutIgnored.Count);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Merge_LocalChanges_ListsTrackedFiles()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: true);

        GitSandbox.WriteFile(repo, "a.txt", "my edit\n");
        var unstaged = await repo.MergeAsync("feature");
        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, unstaged.Status, unstaged.Message);
        CollectionAssert.AreEqual(new[] { "a.txt" }, unstaged.BlockingLocalChanges.ToArray());
        Assert.AreEqual(0, unstaged.BlockingUntrackedFiles.Count);
        Assert.AreEqual("my edit\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));

        // Both kinds at once: local changes decide the status, both lists are filled.
        GitSandbox.WriteFile(repo, "d/inner.txt", "mine\n");
        var mixed = await repo.MergeAsync("feature");
        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, mixed.Status, mixed.Message);
        CollectionAssert.AreEqual(new[] { "a.txt" }, mixed.BlockingLocalChanges.ToArray());
        CollectionAssert.AreEqual(new[] { "d/inner.txt" }, mixed.BlockingUntrackedFiles.ToArray());

        // A real merge needs an index without staged changes, even in files the merge doesn't touch.
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--", "a.txt");
        File.Delete(Path.Combine(repo.WorkingDirectory, "d", "inner.txt"));
        GitSandbox.WriteFile(repo, "s.txt", "staged edit\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "s.txt");
        var staged = await repo.MergeAsync("feature");
        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, staged.Status, staged.Message);
        CollectionAssert.AreEqual(new[] { "s.txt" }, staged.BlockingLocalChanges.ToArray());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Rebase_UntrackedFileInTheWay_ListsItAndDoesNotStart()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: true);
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "feature");
        GitSandbox.WriteFile(repo, "m.txt", "mine\n");
        var head = await repo.ResolveRevisionAsync("HEAD");

        var result = await repo.Rebase.StartAsync("main");

        Assert.AreEqual(RebaseStatus.UntrackedFilesWouldBeOverwritten, result.Status, result.Message);
        CollectionAssert.AreEqual(new[] { "m.txt" }, result.BlockingUntrackedFiles.ToArray());
        Assert.AreEqual(0, result.BlockingLocalChanges.Count);
        Assert.IsFalse(repo.Rebase.IsInProgress);
        Assert.AreEqual(head, await repo.ResolveRevisionAsync("HEAD"));
        Assert.AreEqual("feature", await repo.Branches.GetCurrentNameAsync());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Rebase_TrackedChanges_ListsAllOfThem()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateMergeScenarioAsync(sandbox, mainMoves: true);
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "feature");
        GitSandbox.WriteFile(repo, "s.txt", "unstaged\n");
        GitSandbox.WriteFile(repo, "staged.txt", "staged\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "staged.txt");

        var result = await repo.Rebase.StartAsync("main");

        Assert.AreEqual(RebaseStatus.LocalChangesWouldBeOverwritten, result.Status, result.Message);
        CollectionAssert.AreEqual(new[] { "s.txt", "staged.txt" }, result.BlockingLocalChanges.ToArray());
        Assert.IsFalse(repo.Rebase.IsInProgress);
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
