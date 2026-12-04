namespace FlexGit.Tests.Unit;

[TestClass]
public class RefSpecMapperTests
{
    [DataTestMethod]
    [DataRow("+refs/heads/*:refs/remotes/origin/*", "refs/heads/feature-old", "refs/remotes/origin/feature-old")]
    [DataRow("+refs/heads/*:refs/remotes/origin/*", "refs/heads/a/b [1]", "refs/remotes/origin/a/b [1]")]
    [DataRow("refs/heads/main:refs/remotes/origin/main", "refs/heads/main", "refs/remotes/origin/main")]
    [DataRow("+refs/heads/team/*/wip:refs/remotes/origin/wip/*", "refs/heads/team/ann/wip", "refs/remotes/origin/wip/ann")]
    public void MapToTracking_MapsThroughTheRefspec(string refspec, string remoteRef, string expected)
    {
        Assert.AreEqual(expected, RefSpecMapper.MapToTracking(new[] { refspec }, remoteRef));
    }

    [DataTestMethod]
    [DataRow("refs/heads/main:refs/remotes/origin/main", "refs/heads/feature")]
    [DataRow("refs/heads/feature", "refs/heads/feature")] // no destination: fetched into FETCH_HEAD only
    [DataRow("+refs/heads/*:refs/remotes/origin/*", "refs/tags/v1")]
    [DataRow("+refs/heads/team/*/wip:refs/remotes/origin/wip/*", "refs/heads/team/wip")]
    public void MapToTracking_NoMatch_ReturnsNull(string refspec, string remoteRef)
    {
        Assert.IsNull(RefSpecMapper.MapToTracking(new[] { refspec }, remoteRef));
    }

    [TestMethod]
    public void MapToTracking_FirstMatchWins_AndNegativeRefspecsExclude()
    {
        var refspecs = new[]
        {
            "^refs/heads/secret/*",
            "+refs/heads/release:refs/remotes/origin/stable",
            "+refs/heads/*:refs/remotes/origin/*"
        };

        Assert.AreEqual("refs/remotes/origin/stable", RefSpecMapper.MapToTracking(refspecs, "refs/heads/release"));
        Assert.AreEqual("refs/remotes/origin/other", RefSpecMapper.MapToTracking(refspecs, "refs/heads/other"));
        Assert.IsNull(RefSpecMapper.MapToTracking(refspecs, "refs/heads/secret/plan"));
    }
}
