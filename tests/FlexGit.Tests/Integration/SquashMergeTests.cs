namespace FlexGit.Tests.Integration;

/// <summary>Squash merges in progress: detection, info, undo and commit.</summary>
[TestClass]
public class SquashMergeTests
{
    private const string BackupRefs = "refs/flexgit/squash-merge-backup/";

    /// <summary>
    /// main: a.txt "base", del.txt, u.txt; feature changes a.txt to "feature", adds n.txt and "dir [1]/n2.txt", deletes
    /// del.txt. When <paramref name="mainMoves"/>, main then commits a.txt "main" (a conflict) or, with
    /// <paramref name="conflict"/> false, m.txt. main is checked out.
    /// </summary>
    private static async Task<GitRepository> CreateScenarioAsync(GitSandbox sandbox, bool mainMoves = true, bool conflict = true)
    {
        var repo = await sandbox.InitRepositoryAsync("repo");
        GitSandbox.WriteFile(repo, "a.txt", "base\n");
        GitSandbox.WriteFile(repo, "del.txt", "to delete\n");
        GitSandbox.WriteFile(repo, "u.txt", "unrelated\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Base");

        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        GitSandbox.WriteFile(repo, "a.txt", "feature\n");
        GitSandbox.WriteFile(repo, "n.txt", "new\n");
        GitSandbox.WriteFile(repo, "dir [1]/n2.txt", "new too\n");
        File.Delete(Path.Combine(repo.WorkingDirectory, "del.txt"));
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Feature work");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");

        if (mainMoves)
        {
            if (conflict)
                await sandbox.CommitFileAsync(repo, "a.txt", "main\n", "Main changes a");
            else
                await sandbox.CommitFileAsync(repo, "m.txt", "main\n", "Main adds m");
        }
        return repo;
    }

    private static bool Exists(GitRepository repo, string path) =>
        File.Exists(Path.Combine(repo.WorkingDirectory, path)) || Directory.Exists(Path.Combine(repo.WorkingDirectory, path));

    private static bool GitFileExists(GitRepository repo, string name) => File.Exists(Path.Combine(repo.GitDirectory, name));

    private static async Task<string> BackupRefsAsync(GitSandbox sandbox, GitRepository repo) =>
        (await sandbox.GitAsync(repo.WorkingDirectory, "for-each-ref", "--format=%(refname)", BackupRefs)).Trim();

    [TestMethod]
    [Timeout(120_000)]
    public async Task CleanSquash_IsPendingWithInfo_AndCommitFinishesIt()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, conflict: false);
        var featureSha = await repo.ResolveRevisionAsync("feature");
        var head = await repo.ResolveRevisionAsync("HEAD");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        Assert.AreEqual(MergeStatus.Squashed, merge.Status, merge.Message);

        Assert.AreEqual(RepositoryState.SquashMerging, (await repo.GetStatusAsync()).State);
        Assert.AreEqual(RepositoryState.SquashMerging, (await repo.GetStatusAsync(new StatusOptions { Paths = new[] { "u.txt" } })).State,
            "a status of other paths still sees the squash");
        Assert.AreEqual(RepositoryState.None, repo.GetState(), "GetState() reads files only and can't tell a squash from a leftover message");

        var info = await repo.GetSquashMergeAsync();
        Assert.IsNotNull(info);
        Assert.AreEqual("feature", info.Revision);
        Assert.AreEqual(featureSha, info.RevisionSha);
        StringAssert.StartsWith(info.Message, "Squashed commit of the following:");
        Assert.IsFalse(info.HasConflicts);
        Assert.AreEqual(0, info.ConflictedPaths.Count);
        CollectionAssert.AreEqual(new[] { "a.txt", "del.txt", "dir [1]/n2.txt", "n.txt" }, info.Paths.ToArray());
        Assert.IsTrue(info.CanUndo);
        Assert.AreNotEqual("", await BackupRefsAsync(sandbox, repo));

        var commit = await repo.CommitAsync(null);
        Assert.IsTrue(commit.Succeeded, commit.Message);
        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo), "committing drops the undo data");
        Assert.IsFalse(File.Exists(Path.Combine(repo.GitDirectory, "flexgit", "squash-merge")));
        Assert.AreEqual(head, (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD^")).Trim());
        Assert.AreEqual(1, (await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%P")).Trim().Split(' ').Length, "a squash commit has one parent");
        Assert.AreEqual("Squashed commit of the following:", (await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%s")).Trim());
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ConflictedSquash_IsSquashMerging_AndUndoRestoresEveryTouchedPath()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        GitSandbox.WriteFile(repo, "u.txt", "my unstaged edit\n");
        var head = await repo.ResolveRevisionAsync("HEAD");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        Assert.AreEqual(MergeStatus.Conflicts, merge.Status, merge.Message);

        var status = await repo.GetStatusAsync();
        Assert.AreEqual(RepositoryState.SquashMerging, status.State, "squash conflicts aren't a merge in progress");
        Assert.IsTrue(status.HasConflicts);
        Assert.AreEqual(RepositoryState.SquashMerging, (await repo.Conflicts.GetOverviewAsync()).Operation);
        var info = await repo.GetSquashMergeAsync();
        Assert.IsNotNull(info);
        Assert.IsTrue(info.HasConflicts);
        CollectionAssert.AreEqual(new[] { "a.txt" }, info.ConflictedPaths.ToArray());
        CollectionAssert.AreEqual(new[] { "a.txt", "del.txt", "dir [1]/n2.txt", "n.txt" }, info.Paths.ToArray());
        Assert.IsTrue(info.CanUndo);
        Assert.IsTrue(GitFileExists(repo, "SQUASH_MSG") && GitFileExists(repo, "MERGE_MSG"));

        var undo = await repo.UndoSquashMergeAsync();

        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        Assert.IsTrue(undo.Succeeded);
        Assert.AreEqual(head, await repo.ResolveRevisionAsync("HEAD"));
        Assert.AreEqual("main\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));
        Assert.AreEqual("to delete\n", GitSandbox.ReadFile(repo.WorkingDirectory, "del.txt"));
        Assert.IsFalse(Exists(repo, "n.txt"));
        Assert.IsFalse(Exists(repo, "dir [1]"), "the folder the squash created is removed with its file");
        Assert.AreEqual("my unstaged edit\n", GitSandbox.ReadFile(repo.WorkingDirectory, "u.txt"));
        var after = await repo.GetStatusAsync();
        Assert.AreEqual(RepositoryState.None, after.State);
        Assert.AreEqual("u.txt", after.Entries.Single().Path);
        Assert.IsFalse(after.Entries.Single().IsStaged);
        foreach (var name in new[] { "SQUASH_MSG", "MERGE_MSG", "AUTO_MERGE", "MERGE_RR" })
            Assert.IsFalse(GitFileExists(repo, name), name);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));

        Assert.AreEqual(MergeStatus.NoMergeInProgress, (await repo.UndoSquashMergeAsync()).Status);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task FastForwardSquash_UndoKeepsUnrelatedStagedChanges()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, mainMoves: false);
        GitSandbox.WriteFile(repo, "u.txt", "staged edit\n");
        GitSandbox.WriteFile(repo, "staged.txt", "staged new file\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "u.txt", "staged.txt");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        Assert.AreEqual(MergeStatus.Squashed, merge.Status, merge.Message);
        CollectionAssert.AreEqual(new[] { "a.txt", "del.txt", "dir [1]/n2.txt", "n.txt" }, (await repo.GetSquashMergeAsync())!.Paths.ToArray());

        var undo = await repo.UndoSquashMergeAsync();

        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        var status = await repo.GetStatusAsync();
        CollectionAssert.AreEquivalent(new[] { "staged.txt", "u.txt" }, status.Entries.Select(e => e.Path).ToArray());
        Assert.IsTrue(status.Entries.All(e => e.IsStaged && !e.HasUnstagedChanges));
        Assert.AreEqual("base\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));
        Assert.IsFalse(Exists(repo, "n.txt"));
        Assert.IsTrue(Exists(repo, "del.txt"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task EditedConflictedFile_BlocksUndo_UntilDiscarded()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        Assert.AreEqual(MergeStatus.Conflicts, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);

        GitSandbox.WriteFile(repo, "a.txt", "my resolution\n");
        var unstaged = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, unstaged.Status, unstaged.Message);
        CollectionAssert.AreEqual(new[] { "a.txt" }, unstaged.BlockingLocalChanges.ToArray());

        await sandbox.GitAsync(repo.WorkingDirectory, "add", "a.txt");
        GitSandbox.WriteFile(repo, "n.txt", "edited new file\n");
        var staged = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, staged.Status, staged.Message);
        CollectionAssert.AreEqual(new[] { "a.txt", "n.txt" }, staged.BlockingLocalChanges.ToArray());

        // Nothing was touched.
        Assert.AreEqual("my resolution\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));
        Assert.AreEqual("edited new file\n", GitSandbox.ReadFile(repo.WorkingDirectory, "n.txt"));
        Assert.IsTrue(Exists(repo, "dir [1]/n2.txt"));
        Assert.IsTrue(GitFileExists(repo, "SQUASH_MSG"));
        Assert.AreEqual(RepositoryState.SquashMerging, (await repo.GetStatusAsync()).State);

        // Discarding the edits (back to HEAD, back to the squash result) makes the undo safe again.
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "HEAD", "--", "a.txt");
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--", "n.txt");
        var undo = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        Assert.AreEqual("main\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));
        Assert.IsFalse(Exists(repo, "n.txt"));
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task LeftoverSquashMessage_AfterDiscardingEverything_IsNotPending()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, conflict: false);
        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);

        await sandbox.GitAsync(repo.WorkingDirectory, "restore", "--source=HEAD", "--staged", "--worktree", ".");
        Assert.IsTrue(GitFileExists(repo, "SQUASH_MSG"), "precondition: git leaves the message behind");
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count, "precondition: nothing of the squash is left");

        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual(MergeStatus.NoMergeInProgress, (await repo.UndoSquashMergeAsync()).Status);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Record_IsSeenByANewRepositoryInstance()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        Assert.AreEqual(MergeStatus.Conflicts, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);

        var reopened = await GitRepository.OpenAsync(repo.WorkingDirectory, sandbox.Options);
        var info = await reopened.GetSquashMergeAsync();
        Assert.IsNotNull(info);
        Assert.AreEqual("feature", info.Revision);
        Assert.IsTrue(info.CanUndo);

        Assert.AreEqual(MergeStatus.Aborted, (await reopened.UndoSquashMergeAsync()).Status);
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count);
    }

    [DataTestMethod]
    [Timeout(120_000)]
    [DataRow(true, DisplayName = "fast-forward squash")]
    [DataRow(false, DisplayName = "squash with a merge")]
    public async Task SquashOverIgnoredFile_UndoRestoresIt(bool fastForward)
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, mainMoves: !fastForward, conflict: false);
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "feature");
        GitSandbox.WriteFile(repo, "build.log", "feature's log\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--force", "build.log");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Track a log");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        File.WriteAllText(Path.Combine(repo.GitDirectory, "info", "exclude"), "*.log\n");
        GitSandbox.WriteFile(repo, "build.log", "my ignored log\n");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        if (!fastForward && merge.Status == MergeStatus.UntrackedFilesWouldBeOverwritten)
        {
            // git before 2.34 ("recursive") refuses to overwrite ignored files in a merge; ort overwrites them.
            CollectionAssert.AreEqual(new[] { "build.log" }, merge.BlockingUntrackedFiles.ToArray());
            Assert.AreEqual("my ignored log\n", GitSandbox.ReadFile(repo.WorkingDirectory, "build.log"));
            Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
            return;
        }
        Assert.AreEqual(MergeStatus.Squashed, merge.Status, merge.Message);
        Assert.AreEqual("feature's log\n", GitSandbox.ReadFile(repo.WorkingDirectory, "build.log"), "precondition: git overwrites ignored files");

        Assert.AreEqual(MergeStatus.Aborted, (await repo.UndoSquashMergeAsync()).Status);

        Assert.AreEqual("my ignored log\n", GitSandbox.ReadFile(repo.WorkingDirectory, "build.log"));
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count, "the log is ignored again, not tracked");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task SquashStartedByGit_IsPendingButCannotBeUndone()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, conflict: false);
        await sandbox.RunAsync(repo.WorkingDirectory, "merge", "--squash", "feature");

        Assert.AreEqual(RepositoryState.SquashMerging, (await repo.GetStatusAsync()).State);
        var info = await repo.GetSquashMergeAsync();
        Assert.IsNotNull(info);
        Assert.IsNull(info.Revision);
        Assert.IsNull(info.RevisionSha);
        Assert.IsFalse(info.CanUndo);
        StringAssert.StartsWith(info.Message, "Squashed commit of the following:");
        CollectionAssert.AreEqual(new[] { "a.txt", "del.txt", "dir [1]/n2.txt", "n.txt" }, info.Paths.ToArray());

        var undo = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.Failed, undo.Status, undo.Message);
        Assert.IsTrue(Exists(repo, "n.txt"));
        Assert.AreEqual(4, (await repo.GetStatusAsync()).Entries.Count(e => e.IsStaged));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ResolvedSquash_ContinueMerge_CommitsWithTheSquashMessage()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        var head = await repo.ResolveRevisionAsync("HEAD");
        Assert.AreEqual(MergeStatus.Conflicts, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        Assert.AreEqual(MergeStatus.Conflicts, (await repo.ContinueMergeAsync()).Status, "unresolved");

        GitSandbox.WriteFile(repo, "a.txt", "resolved\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "a.txt");
        var done = await repo.ContinueMergeAsync();

        Assert.AreEqual(MergeStatus.Merged, done.Status, done.Message);
        Assert.AreEqual(head, (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD^")).Trim());
        Assert.AreEqual(1, (await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%P")).Trim().Split(' ').Length, "a squash commit has one parent");
        Assert.AreEqual("Squashed commit of the following:", (await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%s")).Trim());
        StringAssert.DoesNotMatch(await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%B"), new System.Text.RegularExpressions.Regex("Conflicts"),
            "git's conflict hint is a comment, not part of the message");
        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ResolvedSquash_CommitWithoutMessage_LeavesOutGitsConflictHint()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        Assert.AreEqual(MergeStatus.Conflicts, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        GitSandbox.WriteFile(repo, "a.txt", "resolved\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "a.txt");

        var commit = await repo.CommitAsync(null);

        Assert.IsTrue(commit.Succeeded, commit.Message);
        var message = await sandbox.GitAsync(repo.WorkingDirectory, "log", "-1", "--format=%B");
        StringAssert.StartsWith(message, "Squashed commit of the following:");
        StringAssert.DoesNotMatch(message, new System.Text.RegularExpressions.Regex("Conflicts"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task IntentToAddFile_IsNotPartOfTheSquash_AndSurvivesUndo()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, mainMoves: false);
        GitSandbox.WriteFile(repo, "mine.txt", "my precious work\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--intent-to-add", "mine.txt");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        Assert.AreEqual(MergeStatus.Squashed, merge.Status, merge.Message);
        var info = await repo.GetSquashMergeAsync();
        Assert.IsNotNull(info);
        CollectionAssert.AreEqual(new[] { "a.txt", "del.txt", "dir [1]/n2.txt", "n.txt" }, info.Paths.ToArray());

        var undo = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        Assert.AreEqual("my precious work\n", GitSandbox.ReadFile(repo.WorkingDirectory, "mine.txt"));
        Assert.AreEqual("mine.txt", (await sandbox.GitAsync(repo.WorkingDirectory, "ls-files", "--", "mine.txt")).Trim(), "still added with intent");
    }

    /// <summary>Squashes (clean), then discards all of it with git, which leaves SQUASH_MSG behind.</summary>
    private static async Task<GitRepository> CreateDiscardedSquashAsync(GitSandbox sandbox)
    {
        var repo = await CreateScenarioAsync(sandbox, conflict: false);
        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        await sandbox.GitAsync(repo.WorkingDirectory, "restore", "--source=HEAD", "--staged", "--worktree", ".");
        Assert.IsTrue(GitFileExists(repo, "SQUASH_MSG"), "precondition: git leaves the message behind");
        return repo;
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task DiscardedSquash_LaterStagedWork_IsNotTakenForTheSquash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateDiscardedSquashAsync(sandbox);
        Assert.IsNull(await repo.GetSquashMergeAsync(), "nothing of the squash is left");
        var head = await repo.ResolveRevisionAsync("HEAD");

        GitSandbox.WriteFile(repo, "unrelated.txt", "later work\n");
        await repo.Index.StageAsync(new[] { "unrelated.txt" });

        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual(MergeStatus.NoMergeInProgress, (await repo.ContinueMergeAsync()).Status);
        Assert.AreEqual(head, await repo.ResolveRevisionAsync("HEAD"), "the later work isn't committed as the squash");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task DiscardedSquash_LaterEditOfATouchedFile_IsNotTakenForTheSquash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateDiscardedSquashAsync(sandbox);
        GitSandbox.WriteFile(repo, "a.txt", "my own edit\n");

        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State, "an unstaged edit isn't the squash's result");
        await repo.Index.StageAsync(new[] { "a.txt" });
        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State, "nor once staged: the squash was seen to be gone");
        Assert.AreEqual(MergeStatus.NoMergeInProgress, (await repo.UndoSquashMergeAsync()).Status);
        Assert.AreEqual("my own edit\n", GitSandbox.ReadFile(repo.WorkingDirectory, "a.txt"));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task DiscardedSquash_LaterStashConflict_IsNotASquashConflict()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, conflict: false);
        // Stashed before the squash: stashing runs "reset --hard", which deletes SQUASH_MSG.
        GitSandbox.WriteFile(repo, "a.txt", "stashed\n");
        Assert.AreEqual(StashStatus.Succeeded, (await repo.Stash.PushAsync("mine")).Status);
        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        await sandbox.GitAsync(repo.WorkingDirectory, "restore", "--source=HEAD", "--staged", "--worktree", ".");
        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);

        GitSandbox.WriteFile(repo, "a.txt", "staged since\n");
        await repo.Index.StageAsync(new[] { "a.txt" });
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync()).Status);
        Assert.IsTrue(GitFileExists(repo, "SQUASH_MSG"), "precondition: the leftover message is still there");

        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.AreEqual(RepositoryState.None, (await repo.Conflicts.GetOverviewAsync()).Operation);
        Assert.AreEqual(MergeStatus.NoMergeInProgress, (await repo.UndoSquashMergeAsync()).Status);
        Assert.IsTrue((await repo.GetStatusAsync()).HasConflicts, "the stash conflict is left alone");
    }

    [DataTestMethod]
    [Timeout(120_000)]
    [DataRow(true, true, DisplayName = "folder becomes a file, fast-forward squash")]
    [DataRow(true, false, DisplayName = "folder becomes a file, squash with a merge")]
    [DataRow(false, true, DisplayName = "file becomes a folder, fast-forward squash")]
    [DataRow(false, false, DisplayName = "file becomes a folder, squash with a merge")]
    public async Task SquashSwappingAFileAndAFolder_CanBeUndone(bool folderToFile, bool fastForward)
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        var before = folderToFile ? "d/x.txt" : "d";
        var after = folderToFile ? "d" : "d/x.txt";
        GitSandbox.WriteFile(repo, before, "before\n");
        GitSandbox.WriteFile(repo, "u.txt", "unrelated\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Base");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        await sandbox.GitAsync(repo.WorkingDirectory, "rm", "--quiet", before);
        GitSandbox.WriteFile(repo, after, "after\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Swap");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        if (!fastForward)
            await sandbox.CommitFileAsync(repo, "m.txt", "main\n", "Main adds m");

        var merge = await repo.MergeAsync("feature", new MergeOptions { Squash = true });
        Assert.AreEqual(MergeStatus.Squashed, merge.Status, merge.Message);
        Assert.AreEqual("after\n", GitSandbox.ReadFile(repo.WorkingDirectory, after));
        Assert.IsTrue((await repo.GetSquashMergeAsync())?.CanUndo, "the undo data was saved");

        var undo = await repo.UndoSquashMergeAsync();
        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        Assert.AreEqual("before\n", GitSandbox.ReadFile(repo.WorkingDirectory, before));
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task SquashWithAutoStashConfigured_UndoKeepsOtherEdits()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox);
        await sandbox.GitAsync(repo.WorkingDirectory, "config", "merge.autoStash", "true");
        GitSandbox.WriteFile(repo, "u.txt", "my edit\n");

        Assert.AreEqual(MergeStatus.Conflicts, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        var undo = await repo.UndoSquashMergeAsync();

        Assert.AreEqual(MergeStatus.Aborted, undo.Status, undo.Message);
        Assert.AreEqual("my edit\n", GitSandbox.ReadFile(repo.WorkingDirectory, "u.txt"));
        Assert.IsFalse((await sandbox.RunAsync(repo.WorkingDirectory, "rev-parse", "--verify", "--quiet", "MERGE_AUTOSTASH")).Succeeded,
            "nothing is left in git's autostash");
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task SecondSquash_WhileOneIsPending_IsRefusedAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateScenarioAsync(sandbox, mainMoves: false);
        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        var message = File.ReadAllText(Path.Combine(repo.GitDirectory, "SQUASH_MSG"));

        var second = await repo.MergeAsync("feature", new MergeOptions { Squash = true });

        Assert.AreEqual(MergeStatus.Failed, second.Status, second.Message);
        Assert.AreEqual(GitErrorKind.OperationInProgress, second.Error?.Kind);
        Assert.AreEqual(message, File.ReadAllText(Path.Combine(repo.GitDirectory, "SQUASH_MSG")));
        Assert.AreEqual(MergeStatus.Aborted, (await repo.UndoSquashMergeAsync()).Status, "the first squash can still be undone");
        Assert.AreEqual(0, (await repo.GetStatusAsync()).Entries.Count);
    }

    /// <summary>
    /// main and feature, where feature adds 20 *.bin files; a clean filter on *.bin counts how often git reads one into the
    /// repository (the cost that matters for big LFS files).
    /// </summary>
    private static async Task<(GitRepository Repo, Func<int> Reads)> CreateCountedFilesScenarioAsync(GitSandbox sandbox)
    {
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "u.txt", "unrelated\n", "Base");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        for (var i = 0; i < 20; i++)
            GitSandbox.WriteFile(repo, $"f{i:00}.bin", $"asset {i}\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Assets");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        await sandbox.CommitFileAsync(repo, "m.txt", "main\n", "Main adds m");

        var counter = sandbox.PathOf("clean-count.txt").Replace('\\', '/');
        await sandbox.GitAsync(repo.WorkingDirectory, "config", "filter.count.clean", $"echo x >> '{counter}'; cat");
        File.WriteAllText(Path.Combine(repo.GitDirectory, "info", "attributes"), "*.bin filter=count\n");
        return (repo, () => File.Exists(counter) ? File.ReadAllLines(counter).Length : 0);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Squash_DoesNotReadTheFilesItWroteAgain()
    {
        using var sandbox = GitSandbox.Create();
        var (repo, reads) = await CreateCountedFilesScenarioAsync(sandbox);

        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);

        Assert.IsTrue(reads() <= 2, $"the squash read {reads()} of its 20 files again");
        Assert.IsTrue((await repo.GetSquashMergeAsync())?.CanUndo);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task UndoCheck_ReadsOnlyTheFilesThatChanged()
    {
        using var sandbox = GitSandbox.Create();
        var (repo, reads) = await CreateCountedFilesScenarioAsync(sandbox);
        Assert.AreEqual(MergeStatus.Squashed, (await repo.MergeAsync("feature", new MergeOptions { Squash = true })).Status);
        // Index stat data the user's next status can trust (no racily clean entries), as when the user comes back later.
        foreach (var file in Directory.GetFiles(repo.WorkingDirectory, "*.bin"))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
        await sandbox.GitAsync(repo.WorkingDirectory, "update-index", "-q", "--refresh");
        GitSandbox.WriteFile(repo, "f00.bin", "changed since the squash\n");
        var readsBefore = reads();

        var undo = await repo.UndoSquashMergeAsync();

        Assert.AreEqual(MergeStatus.LocalChangesWouldBeOverwritten, undo.Status, undo.Message);
        CollectionAssert.AreEqual(new[] { "f00.bin" }, undo.BlockingLocalChanges.ToArray());
        Assert.IsTrue(reads() - readsBefore <= 2, $"the undo check read {reads() - readsBefore} of the 20 files");
    }
}
