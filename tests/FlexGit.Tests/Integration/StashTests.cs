using System.Text;

namespace FlexGit.Tests.Integration;

[TestClass]
public class StashTests
{
    private const string F = "data/f [1].txt";

    private static string Lines(params string[] lines) => string.Join("\n", lines) + "\n";

    /// <summary>Nine numbered lines with some of them replaced: (line, text) pairs.</summary>
    private static string Nine(params (int Line, string Text)[] changes)
    {
        var lines = Enumerable.Range(1, 9).Select(i => i.ToString()).ToArray();
        foreach (var (line, text) in changes)
            lines[line - 1] = text;
        return Lines(lines);
    }

    private static async Task<GitRepository> CreateAsync(GitSandbox sandbox)
    {
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, F, Nine(), "Initial");
        return repo;
    }

    private static string Read(GitRepository repo, string path) => GitSandbox.ReadFile(repo.WorkingDirectory, path);

    private static bool Exists(GitRepository repo, string path) => File.Exists(repo.GetFullPath(path));

    /// <summary>Blob id of the stage-0 index entry, or "" when the path isn't in the index.</summary>
    private static async Task<string> IndexBlobAsync(GitSandbox sandbox, GitRepository repo, string path)
    {
        var result = await sandbox.RunAsync(repo.WorkingDirectory, "rev-parse", "--verify", "--quiet", ":" + path);
        return result.Succeeded ? result.StandardOutput.Trim() : "";
    }

    private static async Task<string[]> StashShasAsync(GitSandbox sandbox, GitRepository repo) =>
        (await sandbox.GitAsync(repo.WorkingDirectory, "stash", "list", "--format=%H")).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> BackupRefsAsync(GitSandbox sandbox, GitRepository repo) =>
        (await sandbox.GitAsync(repo.WorkingDirectory, "for-each-ref", "--format=%(refname)", "refs/flexgit/")).Trim();

    private static bool HasRecordFile(GitRepository repo) => File.Exists(Path.Combine(repo.GitDirectory, "flexgit", "stash-apply"));

    /// <summary>Index, stash list, HEAD, every working-tree file and the record file: equal snapshots mean nothing changed.</summary>
    private static async Task<string> SnapshotAsync(GitSandbox sandbox, GitRepository repo)
    {
        var wd = repo.WorkingDirectory;
        var text = new StringBuilder();
        text.Append("index:\n").Append((await sandbox.GitAsync(wd, "ls-files", "--stage", "-z")).Replace('\0', '\n'));
        text.Append("stashes:\n").Append(await sandbox.GitAsync(wd, "stash", "list", "--format=%H %gs"));
        text.Append("head: ").Append((await sandbox.RunAsync(wd, "rev-parse", "--verify", "--quiet", "HEAD")).StandardOutput);
        text.Append("branch: ").Append((await sandbox.RunAsync(wd, "symbolic-ref", "--quiet", "HEAD")).StandardOutput);
        text.Append("branches: ").Append(await sandbox.GitAsync(wd, "for-each-ref", "--format=%(refname)", "refs/heads/"));
        foreach (var file in Directory.EnumerateFiles(wd, "*", SearchOption.AllDirectories)
                     .Select(f => Path.GetRelativePath(wd, f).Replace('\\', '/'))
                     .Where(f => f != ".git" && !f.StartsWith(".git/", StringComparison.Ordinal))
                     .OrderBy(f => f, StringComparer.Ordinal))
            text.Append(file).Append(" = ").Append(GitSandbox.ReadFile(wd, file)).Append('\n');
        text.Append("record: ").Append(HasRecordFile(repo));
        return text.ToString();
    }

    private static async Task<StashEntry> PushAsync(GitRepository repo, string? message = null, bool includeUntracked = true)
    {
        var result = await repo.Stash.PushAsync(message, includeUntracked);
        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.IsNotNull(result.Stash);
        return result.Stash;
    }

    /// <summary>Stash changes line 9 of <see cref="F"/>, then a commit changes the same line: popping conflicts.</summary>
    private static async Task<StashEntry> CreateConflictingStashAsync(GitSandbox sandbox, GitRepository repo)
    {
        GitSandbox.WriteFile(repo, F, Nine((9, "stash nine")));
        var stash = await PushAsync(repo, "conflicting");
        await sandbox.CommitFileAsync(repo, F, Nine((9, "committed nine")), "Conflicting change");
        return stash;
    }

    // ---- 1. StashEntry ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task List_ReportsBranchDescriptionMessageFlagBaseAndUntracked()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        var head = (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim();

        GitSandbox.WriteFile(repo, F, Nine((1, "one")));
        GitSandbox.WriteFile(repo, "new [1].txt", "untracked\n");
        await PushAsync(repo, "my message");
        GitSandbox.WriteFile(repo, F, Nine((2, "two")));
        await PushAsync(repo, includeUntracked: false);
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "--detach");
        GitSandbox.WriteFile(repo, F, Nine((3, "three")));
        await PushAsync(repo, "detached");

        var list = await repo.Stash.ListAsync();

        Assert.AreEqual(3, list.Count);
        Assert.IsNull(list[0].Branch);
        Assert.AreEqual("detached", list[0].Description);
        Assert.IsTrue(list[0].HasMessage);
        Assert.AreEqual("main", list[1].Branch);
        Assert.AreEqual(head[..7] + " Initial", list[1].Description);
        Assert.IsFalse(list[1].HasMessage);
        Assert.IsFalse(list[1].HasUntrackedFiles);
        Assert.AreEqual("main", list[2].Branch);
        Assert.AreEqual("my message", list[2].Description);
        Assert.IsTrue(list[2].HasMessage);
        Assert.IsTrue(list[2].HasUntrackedFiles);
        Assert.IsTrue(list.All(e => e.BaseSha == head));
        CollectionAssert.AreEqual(new[] { 0, 1, 2 }, list.Select(e => e.Index).ToArray());
    }

    // ---- 2. StashResult ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task Push_ReturnsTheCreatedStash_AndNoneWhenNothingToStash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);

        var nothing = await repo.Stash.PushAsync();
        Assert.AreEqual(StashStatus.NothingToStash, nothing.Status);
        Assert.IsNull(nothing.Stash);
        Assert.AreEqual(0, nothing.Paths.Count);

        GitSandbox.WriteFile(repo, F, Nine((1, "one")));
        var pushed = await repo.Stash.PushAsync("work");

        Assert.AreEqual(StashStatus.Succeeded, pushed.Status, pushed.Message);
        Assert.IsNotNull(pushed.Stash);
        Assert.AreEqual((await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "refs/stash")).Trim(), pushed.Stash.Sha);
        Assert.AreEqual(0, pushed.Stash.Index);
        Assert.AreEqual("work", pushed.Stash.Description);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Push_OnlyTheGivenPaths_IncludingUntracked()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "other.txt", "other\n", "Other");
        GitSandbox.WriteFile(repo, F, Nine((1, "one")));
        GitSandbox.WriteFile(repo, "other.txt", "changed\n");
        GitSandbox.WriteFile(repo, "data/ticked [new].txt", "new\n");
        GitSandbox.WriteFile(repo, "unticked.txt", "keep\n");

        var pushed = await repo.Stash.PushAsync("ticked", paths: [F, "data/ticked [new].txt"]);

        Assert.AreEqual(StashStatus.Succeeded, pushed.Status, pushed.Message);
        Assert.AreEqual(Nine(), Read(repo, F));
        Assert.IsFalse(Exists(repo, "data/ticked [new].txt"));
        Assert.AreEqual("changed\n", Read(repo, "other.txt"));
        Assert.IsTrue(Exists(repo, "unticked.txt"));
        var files = await repo.Stash.GetFilesAsync(pushed.Stash!);
        CollectionAssert.AreEquivalent(new[] { F, "data/ticked [new].txt" }, files.Select(f => f.Path).ToArray());
    }

    // ---- 3. Target a stash by identity ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task ApplyAndPop_ByEntry_HitTheSameStashAfterTheListShifted()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((1, "A")));
        var a = await PushAsync(repo, "A");
        GitSandbox.WriteFile(repo, F, Nine((9, "B")));
        var b = await PushAsync(repo, "B");
        Assert.AreEqual(0, a.Index, "the entry is out of date: A is stash@{1} now");

        var applied = await repo.Stash.ApplyAsync(a);

        Assert.AreEqual(StashStatus.Succeeded, applied.Status, applied.Message);
        Assert.AreEqual(a.Sha, applied.Stash?.Sha);
        Assert.AreEqual(Nine((1, "A")), Read(repo, F));

        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--", F);
        var popped = await repo.Stash.PopAsync(a);
        Assert.AreEqual(StashStatus.Succeeded, popped.Status, popped.Message);
        CollectionAssert.AreEqual(new[] { b.Sha }, await StashShasAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ByEntry_DroppedStash_IsNotFound()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((1, "A")));
        var a = await PushAsync(repo, "A");
        GitSandbox.WriteFile(repo, F, Nine((9, "B")));
        var b = await PushAsync(repo, "B");

        await repo.Stash.DropAsync(a);
        CollectionAssert.AreEqual(new[] { b.Sha }, await StashShasAsync(sandbox, repo));

        Assert.AreEqual(StashStatus.NotFound, (await repo.Stash.ApplyAsync(a)).Status);
        Assert.AreEqual(StashStatus.NotFound, (await repo.Stash.PopAsync(a)).Status);
        var exception = await Assert.ThrowsExceptionAsync<GitCommandException>(() => repo.Stash.DropAsync(a));
        Assert.AreEqual(GitErrorKind.NotFound, exception.Kind);
        CollectionAssert.AreEqual(new[] { b.Sha }, await StashShasAsync(sandbox, repo));
    }

    // ---- 4. Safe apply and pop ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_BothOptions_Throws()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((1, "A")));
        var a = await PushAsync(repo);

        await Assert.ThrowsExceptionAsync<ArgumentException>(() =>
            repo.Stash.ApplyAsync(a, new StashApplyOptions { RestoreIndex = true, MergeWithLocalChanges = true }));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_WithUnmergedFiles_IsRefusedAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await CreateConflictingStashAsync(sandbox, repo);
        GitSandbox.WriteFile(repo, "other.txt", "other\n");
        var other = await PushAsync(repo, "other");
        Assert.IsFalse((await sandbox.RunAsync(repo.WorkingDirectory, "stash", "apply", "stash@{1}")).Succeeded, "raw git leaves unmerged files");
        var before = await SnapshotAsync(sandbox, repo);

        var result = await repo.Stash.ApplyAsync(other);

        Assert.AreEqual(StashStatus.Failed, result.Status);
        StringAssert.Contains(result.Message, "unmerged");
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_DuringMerge_IsRefusedAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "other.txt", "other\n");
        var stash = await PushAsync(repo);
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "-c", "feature");
        await sandbox.CommitFileAsync(repo, F, Nine((1, "feature")), "Feature");
        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "main");
        await sandbox.CommitFileAsync(repo, F, Nine((1, "main")), "Main");
        Assert.IsFalse((await sandbox.RunAsync(repo.WorkingDirectory, "merge", "feature")).Succeeded);
        GitSandbox.WriteFile(repo, F, Nine((1, "resolved")));
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--", F);
        var before = await SnapshotAsync(sandbox, repo);

        var result = await repo.Stash.PopAsync(stash);

        Assert.AreEqual(StashStatus.Failed, result.Status);
        StringAssert.Contains(result.Message, "merge");
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_UntrackedFileOfTheStashExists_IsRefusedAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "nine")));
        GitSandbox.WriteFile(repo, "u1 [x].txt", "stash u1\n");
        GitSandbox.WriteFile(repo, "data/u2.txt", "stash u2\n");
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, "u1 [x].txt", "local u1\n");
        var before = await SnapshotAsync(sandbox, repo);

        foreach (var options in new[] { new StashApplyOptions(), new StashApplyOptions { MergeWithLocalChanges = true }, new StashApplyOptions { RestoreIndex = true } })
        {
            var result = await repo.Stash.ApplyAsync(stash, options);
            Assert.AreEqual(StashStatus.UntrackedFilesWouldBeOverwritten, result.Status, result.Message);
            CollectionAssert.AreEqual(new[] { "u1 [x].txt" }, result.Paths.ToArray());
            Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        }

        var popped = await repo.Stash.PopAsync();
        Assert.AreEqual(StashStatus.UntrackedFilesWouldBeOverwritten, popped.Status, "the int overload runs the same checks");
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_LocalChangesOverlap_IsRefusedWithPathsAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "gone.txt", "gone\n", "Gone");
        await sandbox.CommitFileAsync(repo, "unrelated.txt", "unrelated\n", "Unrelated");
        GitSandbox.WriteFile(repo, F, Nine((9, "stash")));
        GitSandbox.WriteFile(repo, "data/new.txt", "stash new\n");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--", "data/new.txt");
        File.Delete(repo.GetFullPath("gone.txt"));
        var stash = await PushAsync(repo);

        GitSandbox.WriteFile(repo, F, Nine((1, "local")));
        GitSandbox.WriteFile(repo, "data/new.txt", "local untracked\n");
        GitSandbox.WriteFile(repo, "unrelated.txt", "local\n");
        var before = await SnapshotAsync(sandbox, repo);

        var result = await repo.Stash.ApplyAsync(stash);

        Assert.AreEqual(StashStatus.LocalChangesWouldBeOverwritten, result.Status, result.Message);
        CollectionAssert.AreEquivalent(new[] { F, "data/new.txt" }, result.Paths.ToArray());
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        Assert.AreEqual(StashStatus.LocalChangesWouldBeOverwritten, (await repo.Stash.PopAsync(0)).Status);
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_StagedChangeInTheSameFile_IsMergedLikeGit()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "stash")));
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, F, Nine((1, "staged")));
        await repo.Index.StageAsync([F]);

        var result = await repo.Stash.ApplyAsync(stash);

        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.AreEqual(Nine((1, "staged"), (9, "stash")), Read(repo, F));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_MergeWithLocalChanges_CleanMerge_KeepsStagingExactly()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "stash")));
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, F, Nine((1, "staged")));
        await repo.Index.StageAsync([F]);
        GitSandbox.WriteFile(repo, F, Nine((1, "staged"), (5, "unstaged")));
        var stagedBlob = await IndexBlobAsync(sandbox, repo, F);

        var result = await repo.Stash.ApplyAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });

        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.AreEqual(Nine((1, "staged"), (5, "unstaged"), (9, "stash")), Read(repo, F));
        Assert.AreEqual(stagedBlob, await IndexBlobAsync(sandbox, repo, F), "partial staging survives exactly");
        CollectionAssert.AreEqual(new[] { stash.Sha }, await StashShasAsync(sandbox, repo));
        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Pop_MergeWithLocalChanges_CleanMerge_DropsTheStash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "stash")));
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, F, Nine((1, "local")));

        var result = await repo.Stash.PopAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });

        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.AreEqual(Nine((1, "local"), (9, "stash")), Read(repo, F));
        Assert.AreEqual((await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD:" + F)).Trim(), await IndexBlobAsync(sandbox, repo, F),
            "nothing was staged before, so nothing is staged after");
        Assert.AreEqual(0, (await StashShasAsync(sandbox, repo)).Length);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_MergeWithLocalChanges_Conflict_OursIsLocalTheirsIsStash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "stash nine")));
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, F, Nine((9, "local nine")));

        var result = await repo.Stash.PopAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });

        Assert.AreEqual(StashStatus.Conflicts, result.Status, result.Message);
        CollectionAssert.AreEqual(new[] { F }, result.Paths.ToArray());
        Assert.AreEqual(stash.Sha, result.Stash?.Sha);
        var hunk = (await repo.Conflicts.GetFileAsync(F)).Hunks.Single();
        Assert.AreEqual("local nine", hunk.Ours.TrimEnd('\n'));
        Assert.AreEqual("stash nine", hunk.Theirs.TrimEnd('\n'));
        CollectionAssert.AreEqual(new[] { stash.Sha }, await StashShasAsync(sandbox, repo), "a conflicted pop keeps the stash");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_MergeWithLocalChanges_UntrackedOverlap_BecomesConflictOrMergesClean()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "n [1].txt", "stash\n");
        await repo.Index.StageAsync(["n [1].txt"]);
        var stash = await PushAsync(repo);

        GitSandbox.WriteFile(repo, "n [1].txt", "stash\n");
        var same = await repo.Stash.ApplyAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });
        Assert.AreEqual(StashStatus.Succeeded, same.Status, same.Message);
        Assert.AreEqual("", await IndexBlobAsync(sandbox, repo, "n [1].txt"), "the file is untracked again");
        Assert.AreEqual("stash\n", Read(repo, "n [1].txt"));

        GitSandbox.WriteFile(repo, "n [1].txt", "local\n");
        var different = await repo.Stash.ApplyAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });
        Assert.AreEqual(StashStatus.Conflicts, different.Status, different.Message);
        CollectionAssert.AreEqual(new[] { "n [1].txt" }, different.Paths.ToArray());
        Assert.AreEqual(ConflictKind.BothAdded, (await repo.Conflicts.ListAsync()).Single().Conflict);
    }

    // ---- 5. Record, undo and finish ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task Conflict_IsRecorded_AndSeenByANewRepositoryInstance()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((9, "stash nine")));
        GitSandbox.WriteFile(repo, "u.txt", "untracked\n");
        var stash = await PushAsync(repo);
        GitSandbox.WriteFile(repo, F, Nine((9, "local nine")));
        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());

        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.PopAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true })).Status);

        var reopened = await GitRepository.OpenAsync(repo.WorkingDirectory, sandbox.Options);
        var record = await reopened.Stash.GetApplyInProgressAsync();
        Assert.IsNotNull(record);
        Assert.AreEqual(stash.Sha, record.StashSha);
        Assert.AreEqual(stash.Sha, record.Stash?.Sha);
        Assert.IsTrue(record.WasPop);
        Assert.IsTrue(record.MergedWithLocalChanges);
        CollectionAssert.AreEquivalent(new[] { F, "u.txt" }, record.Paths.ToArray());
        Assert.AreNotEqual("", await BackupRefsAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Apply_WhileAnApplyIsInProgress_IsRefused()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "other.txt", "other\n");
        var other = await PushAsync(repo, "other");
        var conflicting = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(conflicting)).Status);
        await repo.Conflicts.TakeTheirsAsync([F]);
        var before = await SnapshotAsync(sandbox, repo);

        var result = await repo.Stash.ApplyAsync(other);

        Assert.AreEqual(StashStatus.Failed, result.Status);
        StringAssert.Contains(result.Message, "in progress");
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        Assert.AreEqual(StashStatus.Failed, (await repo.Stash.BranchAsync("x", other)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Undo_RestoresTouchedPathsOnly_IndexAndWorkingTree()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "g.txt", "g\n", "G");
        GitSandbox.WriteFile(repo, F, Nine((9, "stash nine")));
        GitSandbox.WriteFile(repo, "n.txt", "stash n\n");
        await repo.Index.StageAsync(["n.txt"]);
        GitSandbox.WriteFile(repo, "data/u [1].txt", "stash u\n");
        var stash = await PushAsync(repo);

        GitSandbox.WriteFile(repo, F, Nine((9, "local nine")));
        await repo.Index.StageAsync([F]);
        GitSandbox.WriteFile(repo, F, Nine((1, "local one"), (9, "local nine")));
        GitSandbox.WriteFile(repo, "n.txt", "local n\n");
        GitSandbox.WriteFile(repo, "g.txt", "g local\n");
        var stagedBlob = await IndexBlobAsync(sandbox, repo, F);

        var applied = await repo.Stash.ApplyAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true });
        Assert.AreEqual(StashStatus.Conflicts, applied.Status, applied.Message);
        CollectionAssert.AreEquivalent(new[] { F, "n.txt" }, applied.Paths.ToArray());
        Assert.AreEqual("stash u\n", Read(repo, "data/u [1].txt"));
        GitSandbox.WriteFile(repo, "g.txt", "g edited after the apply\n");

        var undone = await repo.Stash.UndoApplyAsync();

        Assert.AreEqual(StashStatus.Succeeded, undone.Status, undone.Message);
        Assert.AreEqual(stash.Sha, undone.Stash?.Sha);
        Assert.AreEqual(Nine((1, "local one"), (9, "local nine")), Read(repo, F));
        Assert.AreEqual(stagedBlob, await IndexBlobAsync(sandbox, repo, F));
        Assert.AreEqual("local n\n", Read(repo, "n.txt"));
        Assert.AreEqual("", await IndexBlobAsync(sandbox, repo, "n.txt"), "n.txt is untracked again");
        Assert.IsFalse(Exists(repo, "data/u [1].txt"));
        Assert.IsFalse(Directory.Exists(repo.GetFullPath("data/u [1].txt")));
        Assert.AreEqual("g edited after the apply\n", Read(repo, "g.txt"));
        Assert.AreEqual(0, (await repo.Conflicts.ListAsync()).Count);
        CollectionAssert.AreEqual(new[] { stash.Sha }, await StashShasAsync(sandbox, repo));
        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());
        Assert.IsFalse(HasRecordFile(repo));
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Undo_WouldDeleteFilesOutsideTheStash_IsRefusedAndChangesNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "m.txt", "m\n", "M");
        await sandbox.CommitFileAsync(repo, "dir/d.txt", "d\n", "D");
        GitSandbox.WriteFile(repo, F, Nine((9, "stash nine")));
        GitSandbox.WriteFile(repo, "m.txt", "stash m\n");
        GitSandbox.WriteFile(repo, "dir/d.txt", "stash d\n");
        var stash = await PushAsync(repo);
        await sandbox.CommitFileAsync(repo, F, Nine((9, "committed nine")), "Conflicting change");
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);

        // After the apply, the user turns the file m.txt into a folder and the folder dir into a file. Restoring m.txt
        // and dir/d.txt would delete m.txt/keep.txt and dir, which the stash never touched.
        File.Delete(repo.GetFullPath("m.txt"));
        GitSandbox.WriteFile(repo, "m.txt/keep.txt", "keep\n");
        Directory.Delete(repo.GetFullPath("dir"), recursive: true);
        GitSandbox.WriteFile(repo, "dir", "user file\n");
        var before = await SnapshotAsync(sandbox, repo);

        var refused = await repo.Stash.UndoApplyAsync();

        Assert.AreEqual(StashStatus.Failed, refused.Status, refused.Message);
        CollectionAssert.AreEquivalent(new[] { "dir", "m.txt/keep.txt" }, refused.Paths.ToArray());
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        Assert.IsNotNull(await repo.Stash.GetApplyInProgressAsync());

        Directory.Delete(repo.GetFullPath("m.txt"), recursive: true);
        File.Delete(repo.GetFullPath("dir"));
        var undone = await repo.Stash.UndoApplyAsync();

        Assert.AreEqual(StashStatus.Succeeded, undone.Status, undone.Message);
        Assert.AreEqual("m\n", Read(repo, "m.txt"));
        Assert.AreEqual("d\n", Read(repo, "dir/d.txt"));
        Assert.AreEqual(Nine((9, "committed nine")), Read(repo, F));
        Assert.AreEqual("", (await sandbox.GitAsync(repo.WorkingDirectory, "status", "--porcelain")).Trim());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task UndoAndFinish_WithoutRecord_AreNotFound()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);

        Assert.AreEqual(StashStatus.NotFound, (await repo.Stash.UndoApplyAsync()).Status);
        Assert.AreEqual(StashStatus.NotFound, (await repo.Stash.FinishApplyAsync(dropStash: true)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Finish_ReportsConflictsUntilResolved_ThenDropsTheStash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        var stash = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.PopAsync()).Status);

        var early = await repo.Stash.FinishApplyAsync(dropStash: true);
        Assert.AreEqual(StashStatus.Conflicts, early.Status);
        CollectionAssert.AreEqual(new[] { F }, early.Paths.ToArray());
        CollectionAssert.AreEqual(new[] { stash.Sha }, await StashShasAsync(sandbox, repo));

        await repo.Conflicts.TakeTheirsAsync([F]);
        var resolvedBlob = await IndexBlobAsync(sandbox, repo, F);
        var finished = await repo.Stash.FinishApplyAsync(dropStash: true);

        Assert.AreEqual(StashStatus.Succeeded, finished.Status, finished.Message);
        Assert.AreEqual(0, (await StashShasAsync(sandbox, repo)).Length);
        Assert.AreEqual(resolvedBlob, await IndexBlobAsync(sandbox, repo, F), "the resolution stays staged");
        Assert.AreEqual(Nine((9, "stash nine")), Read(repo, F));
        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Finish_KeepsTheStash_OrToleratesItBeingDropped()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        var stash = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);
        await repo.Conflicts.TakeTheirsAsync([F]);

        Assert.AreEqual(StashStatus.Succeeded, (await repo.Stash.FinishApplyAsync(dropStash: false)).Status);
        CollectionAssert.AreEqual(new[] { stash.Sha }, await StashShasAsync(sandbox, repo));

        await sandbox.GitAsync(repo.WorkingDirectory, "reset", "--quiet", "--hard");
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);
        await repo.Conflicts.TakeTheirsAsync([F]);
        await repo.Stash.DropAsync(stash);
        Assert.AreEqual(StashStatus.Succeeded, (await repo.Stash.FinishApplyAsync(dropStash: true)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Record_IsStaleAfterACommit_AndDoesNotBlockApplies()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "other.txt", "other\n");
        var other = await PushAsync(repo, "other");
        var stash = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);
        await repo.Conflicts.TakeTheirsAsync([F]);
        Assert.AreEqual(CommitStatus.Committed, (await repo.CommitAsync("Resolved")).Status);

        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());
        Assert.IsFalse(HasRecordFile(repo));
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
        Assert.AreEqual(StashStatus.Succeeded, (await repo.Stash.ApplyAsync(other)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Record_IsStaleAfterDiscardingEverything()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "u.txt", "untracked\n");
        var stash = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);
        Assert.IsNotNull(await repo.Stash.GetApplyInProgressAsync());

        await repo.Index.DiscardAllAsync(deleteUntracked: true);

        Assert.IsNull(await repo.Stash.GetApplyInProgressAsync());
        Assert.IsFalse(HasRecordFile(repo));
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task Backup_SurvivesGcFromAnotherWorktree_AndRecordsArePerWorktree()
    {
        using var sandbox = GitSandbox.Create();
        var main = await CreateAsync(sandbox);
        var linkedPath = sandbox.PathOf("linked wt");
        await sandbox.GitAsync(main.WorkingDirectory, "worktree", "add", "--quiet", "-b", "other", linkedPath);
        var linked = await GitRepository.OpenAsync(linkedPath, sandbox.Options);
        GitSandbox.WriteFile(linkedPath, F, Nine((9, "stash nine")));
        var stash = await PushAsync(linked);
        GitSandbox.WriteFile(linkedPath, F, Nine((9, "local " + Guid.NewGuid())));
        var local = GitSandbox.ReadFile(linkedPath, F);
        Assert.AreEqual(StashStatus.Conflicts, (await linked.Stash.ApplyAsync(stash, new StashApplyOptions { MergeWithLocalChanges = true })).Status);
        var backup = (await sandbox.GitAsync(linkedPath, "for-each-ref", "--format=%(objectname)", "refs/flexgit/")).Trim();
        Assert.AreNotEqual("", backup);

        Assert.IsNull(await main.Stash.GetApplyInProgressAsync(), "the record belongs to the linked worktree");
        await sandbox.GitAsync(main.WorkingDirectory, "gc", "--quiet", "--prune=now");

        Assert.IsTrue((await sandbox.RunAsync(main.WorkingDirectory, "cat-file", "-e", backup)).Succeeded);
        Assert.IsNotNull(await linked.Stash.GetApplyInProgressAsync());
        Assert.AreEqual(StashStatus.Succeeded, (await linked.Stash.UndoApplyAsync()).Status);
        Assert.AreEqual(local, GitSandbox.ReadFile(linkedPath, F));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task History_AllRefs_HidesTheBackupCommit()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        var stash = await CreateConflictingStashAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.Conflicts, (await repo.Stash.ApplyAsync(stash)).Status);
        var backup = (await sandbox.GitAsync(repo.WorkingDirectory, "for-each-ref", "--format=%(objectname)", "refs/flexgit/")).Trim();

        var log = await repo.History.GetLogAsync(new LogQuery { AllRefs = true, MaxCount = 100 });

        Assert.IsFalse(log.Any(c => c.Sha == backup));
        Assert.IsTrue(log.Any(c => c.Sha == stash.Sha), "stash commits still show, as before");
    }

    // ---- 6. Files and diffs ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task GetFiles_ListsTrackedAndUntrackedChangesWithRevisions()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "old name.txt", Lines("a", "b", "c", "d", "e", "f"), "Rename source");
        await sandbox.CommitFileAsync(repo, "del.txt", "del\n", "Delete source");
        var wd = repo.WorkingDirectory;
        await sandbox.GitAsync(wd, "mv", "old name.txt", "new name.txt");
        await sandbox.GitAsync(wd, "rm", "--quiet", "del.txt");
        GitSandbox.WriteFile(repo, F, Nine((1, "modified")));
        GitSandbox.WriteFile(repo, "added Ü.txt", "added\n");
        await sandbox.GitAsync(wd, "add", "added Ü.txt");
        GitSandbox.WriteFile(repo, "dir/u [x].txt", "untracked\n");
        var stash = await PushAsync(repo);

        var files = await repo.Stash.GetFilesAsync(stash);

        CollectionAssert.AreEquivalent(
            new[]
            {
                $"Added|added Ü.txt||False|{stash.Sha}",
                $"Deleted|del.txt||False|{stash.Sha}",
                $"Modified|{F}||False|{stash.Sha}",
                $"Renamed|new name.txt|old name.txt|False|{stash.Sha}",
                $"Added|dir/u [x].txt||True|{stash.Sha}^3"
            },
            files.Select(f => $"{f.Change}|{f.Path}|{f.OriginalPath}|{f.IsUntracked}|{f.Revision}").ToArray());
        var modified = files.Single(f => f.Path == F);
        Assert.AreEqual(Nine((1, "modified")), Encoding.UTF8.GetString(await repo.History.ReadFileAsync(modified.Revision, modified.Path)));
        var untracked = files.Single(f => f.IsUntracked);
        Assert.AreEqual("untracked\n", Encoding.UTF8.GetString(await repo.History.ReadFileAsync(untracked.Revision, untracked.Path)));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task GetStashFileDiff_TrackedUntrackedRenamedDeletedAndMissing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "old.txt", Lines("a", "b", "c", "d", "e", "f"), "Rename source");
        await sandbox.CommitFileAsync(repo, "del.txt", "x\ny\n", "Delete source");
        var wd = repo.WorkingDirectory;
        GitSandbox.WriteFile(repo, F, Nine((3, "three")));
        await sandbox.GitAsync(wd, "mv", "old.txt", "new.txt");
        GitSandbox.WriteFile(repo, "new.txt", Lines("a", "b", "c", "d", "e", "F"));
        await sandbox.GitAsync(wd, "add", "new.txt");
        await sandbox.GitAsync(wd, "rm", "--quiet", "del.txt");
        GitSandbox.WriteFile(repo, "data/u [1].txt", "one\ntwo\n");
        var stash = await PushAsync(repo);

        var modified = await repo.Diff.GetStashFileDiffAsync(stash, F, contextLines: 0);
        Assert.AreEqual(DiffChangeKind.Modified, modified.Change);
        Assert.IsFalse(modified.IsUntracked);
        Assert.AreEqual(18L, modified.OldSize);
        Assert.AreEqual(22L, modified.NewSize);
        CollectionAssert.AreEqual(new[] { "-3", "+three" }, modified.Hunks.Single().Lines.Select(l => l.ToString()).ToArray());

        var untracked = await repo.Diff.GetStashFileDiffAsync(stash, "data/u [1].txt");
        Assert.AreEqual(DiffChangeKind.Added, untracked.Change);
        Assert.IsTrue(untracked.IsUntracked);
        Assert.IsNull(untracked.OldSize);
        Assert.AreEqual(8L, untracked.NewSize);
        CollectionAssert.AreEqual(new[] { "+one", "+two" }, untracked.Hunks.Single().Lines.Select(l => l.ToString()).ToArray());

        var renamed = await repo.Diff.GetStashFileDiffAsync(stash, "new.txt", originalPath: "old.txt");
        Assert.AreEqual(DiffChangeKind.Renamed, renamed.Change);
        Assert.AreEqual("old.txt", renamed.OldPath);
        Assert.AreEqual(DiffChangeKind.Added, (await repo.Diff.GetStashFileDiffAsync(stash, "new.txt")).Change);

        var deleted = await repo.Diff.GetStashFileDiffAsync(stash, "del.txt");
        Assert.AreEqual(DiffChangeKind.Deleted, deleted.Change);
        Assert.AreEqual(4L, deleted.OldSize);
        Assert.IsNull(deleted.NewSize);

        var missing = await repo.Diff.GetStashFileDiffAsync(stash, "not in stash.txt");
        Assert.AreEqual(DiffChangeKind.None, missing.Change);
        Assert.AreEqual(0, missing.Hunks.Count);
        Assert.IsNull(missing.OldSize);
        Assert.IsNull(missing.NewSize);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task GetStashFileDiff_BinaryFiles_HaveSizesAndNoHunks()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await File.WriteAllBytesAsync(repo.GetFullPath("tracked.dat"), new byte[] { 1, 0, 2 });
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "tracked.dat");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Binary");
        await File.WriteAllBytesAsync(repo.GetFullPath("tracked.dat"), new byte[] { 1, 0, 2, 3, 4 });
        await File.WriteAllBytesAsync(repo.GetFullPath("new.dat"), new byte[] { 0, 0, 0, 7 });
        var stash = await PushAsync(repo);

        var tracked = await repo.Diff.GetStashFileDiffAsync(stash, "tracked.dat");
        Assert.IsTrue(tracked.IsBinary);
        Assert.AreEqual(0, tracked.Hunks.Count);
        Assert.AreEqual((3L, 5L), (tracked.OldSize, tracked.NewSize));

        var untracked = await repo.Diff.GetStashFileDiffAsync(stash, "new.dat");
        Assert.IsTrue(untracked.IsBinary);
        Assert.IsTrue(untracked.IsUntracked);
        Assert.AreEqual(0, untracked.Hunks.Count);
        Assert.AreEqual(4L, untracked.NewSize);
    }

    [TestMethod]
    [TestCategory("Lfs")]
    [Timeout(120_000)]
    public async Task GetStashFileDiff_LfsFiles_HaveRealSizesFromPointers()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        if (!repo.Lfs.IsInstalled)
            Assert.Inconclusive("git-lfs is not installed on this machine.");
        await repo.Lfs.EnsureInstalledAsync();
        await repo.Lfs.TrackAsync("*.bin");
        Directory.CreateDirectory(repo.GetFullPath("data"));
        await File.WriteAllBytesAsync(repo.GetFullPath("data/big.bin"), new byte[3000]);
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "--all");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "LFS files");
        await File.WriteAllBytesAsync(repo.GetFullPath("data/big.bin"), new byte[4000]);
        await File.WriteAllBytesAsync(repo.GetFullPath("data/new.bin"), new byte[700]);
        var stash = await PushAsync(repo);

        var modified = await repo.Diff.GetStashFileDiffAsync(stash, "data/big.bin");
        Assert.AreEqual(DiffChangeKind.Modified, modified.Change);
        Assert.IsTrue(modified.IsLfs);
        Assert.AreEqual(0, modified.Hunks.Count);
        Assert.AreEqual((3000L, 4000L), (modified.OldSize, modified.NewSize));

        var untracked = await repo.Diff.GetStashFileDiffAsync(stash, "data/new.bin");
        Assert.AreEqual(DiffChangeKind.Added, untracked.Change);
        Assert.IsTrue(untracked.IsUntracked);
        Assert.IsTrue(untracked.IsLfs);
        Assert.AreEqual(0, untracked.Hunks.Count);
        Assert.AreEqual(700L, untracked.NewSize);

        Assert.AreEqual(StashStatus.Succeeded, (await repo.Stash.PopAsync(stash)).Status);
        Assert.AreEqual(4000L, new FileInfo(repo.GetFullPath("data/big.bin")).Length);
    }

    // ---- 7. Branch ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task Branch_CreatesBranchAtBase_RestoresStagingAndDropsTheStash()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "b.txt", "b\n", "B");
        var baseSha = (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim();
        GitSandbox.WriteFile(repo, F, Nine((1, "staged")));
        await repo.Index.StageAsync([F]);
        GitSandbox.WriteFile(repo, "b.txt", "unstaged\n");
        GitSandbox.WriteFile(repo, "u.txt", "untracked\n");
        var stash = await PushAsync(repo);
        await sandbox.CommitFileAsync(repo, "later.txt", "later\n", "Later");

        var result = await repo.Stash.BranchAsync("from-stash", stash);

        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.AreEqual(stash.Sha, result.Stash?.Sha);
        Assert.AreEqual("from-stash", await repo.Branches.GetCurrentNameAsync());
        Assert.AreEqual(baseSha, (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim());
        var status = await repo.GetStatusAsync();
        Assert.IsTrue(status.Entries.Single(e => e.Path == F).IsStaged);
        Assert.IsTrue(status.Entries.Single(e => e.Path == "b.txt").HasUnstagedChanges);
        Assert.IsTrue(status.Entries.Single(e => e.Path == "u.txt").IsUntracked);
        Assert.IsFalse(Exists(repo, "later.txt"));
        Assert.AreEqual(0, (await StashShasAsync(sandbox, repo)).Length);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Branch_Refusals_ChangeNothing()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        await sandbox.CommitFileAsync(repo, "x.txt", "in base\n", "X");
        GitSandbox.WriteFile(repo, F, Nine((1, "stash")));
        GitSandbox.WriteFile(repo, "u.txt", "stash u\n");
        var stash = await PushAsync(repo);
        await sandbox.GitAsync(repo.WorkingDirectory, "rm", "--quiet", "x.txt");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "Remove x");

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => repo.Stash.BranchAsync("-x", stash));

        await sandbox.GitAsync(repo.WorkingDirectory, "branch", "taken");
        var before = await SnapshotAsync(sandbox, repo);
        Assert.AreEqual(StashStatus.AlreadyExists, (await repo.Stash.BranchAsync("taken", stash)).Status);
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));

        GitSandbox.WriteFile(repo, F, Nine((5, "tracked local change")));
        before = await SnapshotAsync(sandbox, repo);
        var tracked = await repo.Stash.BranchAsync("b1", stash);
        Assert.AreEqual(StashStatus.LocalChangesWouldBeOverwritten, tracked.Status);
        CollectionAssert.AreEqual(new[] { F }, tracked.Paths.ToArray());
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--", F);

        GitSandbox.WriteFile(repo, "x.txt", "untracked, in the base commit\n");
        before = await SnapshotAsync(sandbox, repo);
        var checkout = await repo.Stash.BranchAsync("b2", stash);
        Assert.AreEqual(StashStatus.LocalChangesWouldBeOverwritten, checkout.Status);
        CollectionAssert.AreEqual(new[] { "x.txt" }, checkout.Paths.ToArray());
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        File.Delete(repo.GetFullPath("x.txt"));

        GitSandbox.WriteFile(repo, "u.txt", "local u\n");
        before = await SnapshotAsync(sandbox, repo);
        var clash = await repo.Stash.BranchAsync("b3", stash);
        Assert.AreEqual(StashStatus.UntrackedFilesWouldBeOverwritten, clash.Status);
        CollectionAssert.AreEqual(new[] { "u.txt" }, clash.Paths.ToArray());
        Assert.AreEqual(before, await SnapshotAsync(sandbox, repo));
        File.Delete(repo.GetFullPath("u.txt"));

        await repo.Stash.DropAsync(stash);
        Assert.AreEqual(StashStatus.NotFound, (await repo.Stash.BranchAsync("b4", stash)).Status);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Branch_UntrackedFileLaterCommittedOnTheCurrentBranch_StillBranches()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, "p.txt", "stash p\n");
        var stash = await PushAsync(repo);
        await sandbox.CommitFileAsync(repo, "p.txt", "committed p\n", "Commit p");

        var result = await repo.Stash.BranchAsync("from-stash", stash);

        Assert.AreEqual(StashStatus.Succeeded, result.Status, result.Message);
        Assert.AreEqual("stash p\n", Read(repo, "p.txt"));
        Assert.IsTrue((await repo.GetStatusAsync()).Entries.Single(e => e.Path == "p.txt").IsUntracked);
    }

    // ---- 8. Rename ----

    [TestMethod]
    [Timeout(60_000)]
    public async Task Rename_KeepsShaBranchAndDate_AndMovesTheStashToTheTop()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((1, "A")));
        var a = await PushAsync(repo, "first");
        GitSandbox.WriteFile(repo, F, Nine((9, "B")));
        var b = await PushAsync(repo);

        var renamed = await repo.Stash.RenameAsync(a, "renamed: with colon");

        Assert.AreEqual(a.Sha, renamed.Sha);
        Assert.AreEqual("main", renamed.Branch);
        Assert.AreEqual(a.Date, renamed.Date);
        Assert.AreEqual("renamed: with colon", renamed.Description);
        Assert.IsTrue(renamed.HasMessage);
        Assert.AreEqual(0, renamed.Index);
        CollectionAssert.AreEqual(new[] { a.Sha, b.Sha }, await StashShasAsync(sandbox, repo));

        await sandbox.GitAsync(repo.WorkingDirectory, "switch", "--quiet", "--detach");
        GitSandbox.WriteFile(repo, F, Nine((2, "C")));
        var c = await PushAsync(repo);
        var renamedDetached = await repo.Stash.RenameAsync(c, "detached");
        Assert.IsNull(renamedDetached.Branch);
        Assert.AreEqual("detached", renamedDetached.Description);
        CollectionAssert.AreEqual(new[] { c.Sha, a.Sha, b.Sha }, await StashShasAsync(sandbox, repo), "renaming the newest stash keeps the others");
        Assert.AreEqual("", await BackupRefsAsync(sandbox, repo));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Rename_InvalidMessageOrMissingStash_Throws()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await CreateAsync(sandbox);
        GitSandbox.WriteFile(repo, F, Nine((1, "A")));
        var a = await PushAsync(repo);

        await Assert.ThrowsExceptionAsync<ArgumentException>(() => repo.Stash.RenameAsync(a, "  "));
        await repo.Stash.DropAsync(a);
        var exception = await Assert.ThrowsExceptionAsync<GitCommandException>(() => repo.Stash.RenameAsync(a, "x"));
        Assert.AreEqual(GitErrorKind.NotFound, exception.Kind);
    }
}
