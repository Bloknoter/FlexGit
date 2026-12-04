using System.Text;

namespace FlexGit.Tests.Integration;

[TestClass]
public class HistoryTests
{
    private static async Task<string> EmptyCommitAsync(GitSandbox sandbox, GitRepository repo, string message, string? date = null)
    {
        if (date != null)
        {
            sandbox.Options.Environment["GIT_COMMITTER_DATE"] = date;
            sandbox.Options.Environment["GIT_AUTHOR_DATE"] = date;
        }
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "--allow-empty", "-m", message);
        return (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim();
    }

    /// <summary>base, then main: m1..m3 and x: x1..x3 with interleaved back-dated committer dates.</summary>
    private static async Task<(GitRepository Repo, List<string> Main, List<string> X)> CreateTwoBranchesAsync(GitSandbox sandbox)
    {
        var repo = await sandbox.InitRepositoryAsync("repo");
        await EmptyCommitAsync(sandbox, repo, "base", "2020-01-01T00:00:00Z");
        await sandbox.GitAsync(repo.WorkingDirectory, "branch", "x");

        var main = new List<string>();
        var x = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            // x commits are dated before the main commit of the same round and after the previous one.
            await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "x");
            x.Add(await EmptyCommitAsync(sandbox, repo, "x" + i, $"2020-01-0{i + 1}T00:00:00Z"));
            await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "main");
            main.Add(await EmptyCommitAsync(sandbox, repo, "m" + i, $"2020-01-0{i + 1}T12:00:00Z"));
        }
        return (repo, main, x);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_Revisions_OnlyThoseTips()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        var a = await sandbox.CommitFileAsync(repo, "data/a.txt", "a", "a");
        var b = await sandbox.CommitFileAsync(repo, "data/b.txt", "b", "b");
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "-b", "x", a);
        var c = await sandbox.CommitFileAsync(repo, "data/c.txt", "c", "c");
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "main");
        GitSandbox.WriteFile(repo, "data/a.txt", "changed");
        await sandbox.GitAsync(repo.WorkingDirectory, "stash", "push", "--quiet");

        var log = await repo.History.GetLogAsync(new LogQuery { Revisions = new[] { c } });

        CollectionAssert.AreEqual(new[] { c, a }, log.Select(l => l.Sha).ToArray());
        Assert.IsFalse(log.Any(l => l.Sha == b));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_Revisions_Empty_NoCommits()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "data/a.txt", "a", "a");

        var log = await repo.History.GetLogAsync(new LogQuery { Revisions = new string[0] });

        Assert.AreEqual(0, log.Count);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_Revisions_LeadingDash_Throws()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "data/a.txt", "a", "a");

        await Assert.ThrowsExceptionAsync<ArgumentException>(
            () => repo.History.GetLogAsync(new LogQuery { Revisions = new[] { "-x" } }));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task Log_Revisions_ThreeThousandTips()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        var shas = new List<string>();
        for (var i = 0; i < 3; i++)
            shas.Add(await sandbox.CommitFileAsync(repo, $"data/{i}.txt", "x", "c" + i));

        // Write the refs directly (packed-refs): 3,000 `git tag` processes would be slow.
        var packed = new StringBuilder("# pack-refs with: peeled fully-peeled sorted \n");
        var tips = new List<string>();
        for (var i = 0; i < 3000; i++)
        {
            var sha = shas[i % 3];
            packed.Append(sha).Append(" refs/tags/t").Append(i.ToString("D4")).Append('\n');
            tips.Add(sha);
        }
        File.WriteAllText(Path.Combine(repo.GitDirectory, "packed-refs"), packed.ToString(), new UTF8Encoding(false));
        Assert.AreEqual(3000, (await repo.Tags.ListAsync()).Count);

        var log = await repo.History.GetLogAsync(new LogQuery { Revisions = tips });

        Assert.AreEqual(3, log.Count);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_DateOrder_ChildrenFirst_Repeatable()
    {
        using var sandbox = GitSandbox.Create();
        var (repo, main, x) = await CreateTwoBranchesAsync(sandbox);
        var query = new LogQuery { Revisions = new[] { main[2], x[2] }, Order = LogOrder.Date };

        var first = await repo.History.GetLogAsync(query);
        var second = await repo.History.GetLogAsync(query);

        Assert.AreEqual(7, first.Count);
        var index = first.Select((c, i) => (c.Sha, i)).ToDictionary(p => p.Sha, p => p.i);
        foreach (var commit in first)
            foreach (var parent in commit.ParentShas)
                Assert.IsTrue(index[commit.Sha] < index[parent], "child must come before its parent");
        CollectionAssert.AreEqual(first.Select(c => c.Sha).ToArray(), second.Select(c => c.Sha).ToArray());
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_TopoOrder_BranchesNotInterleaved()
    {
        using var sandbox = GitSandbox.Create();
        var (repo, main, x) = await CreateTwoBranchesAsync(sandbox);

        var log = await repo.History.GetLogAsync(new LogQuery { Revisions = new[] { main[2], x[2] }, Order = LogOrder.Topological });

        var shas = log.Select(c => c.Sha).ToList();
        foreach (var branch in new[] { main, x })
        {
            var positions = branch.Select(s => shas.IndexOf(s)).OrderBy(p => p).ToList();
            Assert.AreEqual(positions[0] + 2, positions[2], "a branch's commits must be contiguous");
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Log_Revisions_SkipPages_Concatenate()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        for (var i = 0; i < 10; i++)
            await sandbox.CommitFileAsync(repo, "data/a.txt", "v" + i, "c" + i);
        var head = (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim();

        var pages = new List<string>();
        foreach (var skip in new[] { 0, 4, 8 })
        {
            var page = await repo.History.GetLogAsync(new LogQuery { Revisions = new[] { head }, Skip = skip, MaxCount = 4 });
            pages.AddRange(page.Select(c => c.Sha));
        }
        var all = await repo.History.GetLogAsync(new LogQuery { Revisions = new[] { head }, MaxCount = 10 });

        Assert.AreEqual(10, pages.Count);
        CollectionAssert.AreEqual(all.Select(c => c.Sha).ToArray(), pages);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task Tags_TargetType()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "data/a.txt", "a", "a");
        await sandbox.GitAsync(repo.WorkingDirectory, "tag", "-a", "-m", "annotated", "annotated");
        await sandbox.GitAsync(repo.WorkingDirectory, "tag", "tree-tag", "HEAD^{tree}");

        var tags = await repo.Tags.ListAsync();

        Assert.AreEqual(GitObjectType.Commit, tags.Single(t => t.Name == "annotated").TargetType);
        Assert.AreEqual(GitObjectType.Tree, tags.Single(t => t.Name == "tree-tag").TargetType);
    }

    private static async Task<string> HeadAsync(GitSandbox sandbox, GitRepository repo) =>
        (await sandbox.GitAsync(repo.WorkingDirectory, "rev-parse", "HEAD")).Trim();

    private static string[] Describe(IEnumerable<CommitFile> files) =>
        files.Select(f => $"{f.Path}|{f.Change}|{f.OriginalPath}").ToArray();

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_RootCommit_AllAdded()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        GitSandbox.WriteFile(repo, "data/b", "b");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "data/b");
        var root = await sandbox.CommitFileAsync(repo, "a", "a", "root");

        var files = await repo.History.GetCommitFilesAsync(root);

        CollectionAssert.AreEqual(new[] { "a|Added|", "data/b|Added|" }, Describe(files));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_ModifiedAddedDeleted()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        GitSandbox.WriteFile(repo, "data/b", "b");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "data/b");
        await sandbox.CommitFileAsync(repo, "a", "a", "root");
        GitSandbox.WriteFile(repo, "a", "changed");
        GitSandbox.WriteFile(repo, "c", "c");
        File.Delete(Path.Combine(repo.WorkingDirectory, "data", "b"));
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "-A");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "change");

        var files = await repo.History.GetCommitFilesAsync(await HeadAsync(sandbox, repo));

        CollectionAssert.AreEqual(new[] { "a|Modified|", "c|Added|", "data/b|Deleted|" }, Describe(files));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_Rename()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "a", "some content\nmore content\n", "root");
        await sandbox.GitAsync(repo.WorkingDirectory, "mv", "a", "z");
        await sandbox.GitAsync(repo.WorkingDirectory, "commit", "--quiet", "-m", "rename");

        var files = await repo.History.GetCommitFilesAsync(await HeadAsync(sandbox, repo));

        CollectionAssert.AreEqual(new[] { "z|Renamed|a" }, Describe(files));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_Merge_AgainstFirstParent()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        GitSandbox.WriteFile(repo, "f", "f");
        await sandbox.GitAsync(repo.WorkingDirectory, "add", "f");
        await sandbox.CommitFileAsync(repo, "m", "m", "base");
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "-b", "side");
        await sandbox.CommitFileAsync(repo, "f", "f changed", "side");
        await sandbox.GitAsync(repo.WorkingDirectory, "checkout", "--quiet", "main");
        await sandbox.CommitFileAsync(repo, "m", "m changed", "main");
        await sandbox.GitAsync(repo.WorkingDirectory, "merge", "--quiet", "--no-ff", "-m", "merge", "side");

        var files = await repo.History.GetCommitFilesAsync(await HeadAsync(sandbox, repo));

        CollectionAssert.AreEqual(new[] { "f|Modified|" }, Describe(files));
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_UnknownSha_NotFound()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        await sandbox.CommitFileAsync(repo, "a", "a", "root");

        var exception = await Assert.ThrowsExceptionAsync<GitCommandException>(
            () => repo.History.GetCommitFilesAsync(new string('1', 40)));

        Assert.AreEqual(GitErrorKind.NotFound, exception.Error.Kind);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task CommitFiles_PathWithSpaces()
    {
        using var sandbox = GitSandbox.Create();
        var repo = await sandbox.InitRepositoryAsync("repo");
        var sha = await sandbox.CommitFileAsync(repo, "data/my file.txt", "x", "spaces");

        var files = await repo.History.GetCommitFilesAsync(sha);

        CollectionAssert.AreEqual(new[] { "data/my file.txt|Added|" }, Describe(files));
    }
}
