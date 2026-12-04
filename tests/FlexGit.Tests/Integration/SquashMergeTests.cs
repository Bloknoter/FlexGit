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
        Assert.AreEqual(RepositoryState.None, (await repo.GetStatusAsync()).State);
        Assert.IsNull(await repo.GetSquashMergeAsync());
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
    }
}
