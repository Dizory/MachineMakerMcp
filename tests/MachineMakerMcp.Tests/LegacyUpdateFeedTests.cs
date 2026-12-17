namespace MachineMakerMcp.Tests;

public class LegacyUpdateFeedTests
{
    [Fact]
    public void RedirectsOnlyTheLegacyBareUpdateFeedOnce()
    {
        var root = Directory.CreateTempSubdirectory("mm-update-");
        try
        {
            const string original = "[core]\n\tbare = true\n";
            const string github = "https://github.com/Dizory/MachineMakerMcp";
            const string gitflic = "https://gitflic.ru/project/ardent/machinemakermcp";
            string Feed(string name, string url, string config)
            {
                var dir = root.CreateSubdirectory(name).FullName;
                File.WriteAllText(Path.Combine(dir, "config"), config);
                File.WriteAllText(Path.Combine(dir, "HEAD"), "ref: refs/heads/stable\n");
                File.WriteAllText(Path.Combine(dir, "FETCH_HEAD"), new string('a', 40) + "\t\tbranch 'stable' of " + url + "\n");
                return dir;
            }
            static string Config(string dir) => File.ReadAllText(Path.Combine(dir, "config"));
            string old = Feed("feed-1.git", github, original);
            LegacyUpdateFeed.Redirect(old);
            string changed = Config(old);
            Assert.Contains($"[url \"{gitflic}.git\"]", changed);
            Assert.Contains("insteadOf = " + github + ".git", changed, StringComparison.OrdinalIgnoreCase);
            LegacyUpdateFeed.Redirect(old);
            Assert.Equal(changed, Config(old));
            foreach (var other in new[] {
                Feed("feed.git", gitflic, original),
                Feed("feedback.git", github, original),
                Feed("feed-2.git", github, original + "[url \"https://example.invalid/\"]\n"),
                Feed("feed-3.git", github, "[core]\n\tbare = false\n")
            })
            {
                string before = Config(other);
                LegacyUpdateFeed.Redirect(other);
                Assert.Equal(before, Config(other));
            }
        }
        finally { root.Delete(true); }
    }
}
