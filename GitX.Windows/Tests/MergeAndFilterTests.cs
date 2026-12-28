using System.Net;
using System.Net.Http;
using System.Text.Json;
using GitX.Client;

internal static class MergeAndFilterTests
{
    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline", new IOException("No network"));
    }

    public static async Task Run(string root, string bridge, Func<string[], Task> git, Action<bool, string> check)
    {
        TestFilteredCommitAndSettings(root, check);
        TestGitHubProjectAndRecords(check);
        await TestOfflineCacheScope(root, check);
        TestOverlappingVirtualMergeLayout(check);
        TestBranchMergeFilter(check);
        await TestGitMergeAnalysisEndToEnd(root, bridge, check);
    }

    private static void TestFilteredCommitAndSettings(string root, Action<bool, string> check)
    {
        var login = new Change("src/Login.cs", null, 'M', true);
        var hidden = new Change("src/hidden file.cs", null, 'M', true);
        var snap = new Snapshot("main", "1111111111111111111111111111111111111111", [login, hidden]);

        check(FilteredCommit.Evaluate(snap, "   ", [login, hidden], _ => "Default", "staging", false, false) == null,
            "whitespace filter produces no filtered commit review");
        check(FilteredCommit.Evaluate(snap, "src/", [login, hidden], _ => "Default", "staging", false, false) == null,
            "matching filter produces no filtered commit review");

        var review = FilteredCommit.Evaluate(snap, "  LOGIN  ", [login, hidden], _ => "Default", "staging", false, false);
        check(review != null && review.TotalFileCount == 2 && review.HiddenPaths.SequenceEqual(["src/hidden file.cs"]),
            "filtered commit review detects hidden files case-insensitively");

        var same = FilteredCommit.Evaluate(snap, "login", [login, hidden], _ => "Default", "staging", false, false);
        check(review != null && same != null && review.ScopeMatches(same),
            "ScopeMatches accepts identical commit scope");
        check(review != null && !review.ScopeMatches(review with { Amend = true }),
            "ScopeMatches rejects changed amend flag");
        check(review != null && !review.ScopeMatches(review with { Push = true }),
            "ScopeMatches rejects changed push flag");
        check(review != null && !review.ScopeMatches(review with { Branch = "other" }),
            "ScopeMatches rejects changed branch");
        check(review != null && !review.ScopeMatches(review with { Head = "2222222222222222222222222222222222222222" }),
            "ScopeMatches rejects changed head");
        check(review != null && !review.ScopeMatches(review with { Mode = "changelists" }),
            "ScopeMatches rejects changed mode");
        check(review != null && !review.ScopeMatches(review with { Files = [login] }),
            "ScopeMatches rejects changed files");

        var stateDir = Path.Combine(root, ".git", "settings-merge-filter");
        Directory.CreateDirectory(stateDir);
        var legacyFile = Path.Combine(stateDir, "legacy.json");
        File.WriteAllText(legacyFile, "{}");
        var legacy = WorkspaceState.Load(legacyFile);
        check(legacy.ConfirmFilteredCommit
              && legacy.MergeDisplay.Enabled
              && legacy.MergeDisplay.Github
              && legacy.MergeDisplay.Lines
              && legacy.MergeDisplay.Numbers
              && legacy.MergeDisplay.Methods
              && !legacy.MergeDisplay.HideMerged,
            "legacy workspace.json defaults confirmFilteredCommit and mergeDisplay properly");

        legacy.ConfirmFilteredCommit = false;
        legacy.MergeDisplay = legacy.MergeDisplay with { Lines = false, HideMerged = true };
        var savedFile = Path.Combine(stateDir, "saved.json");
        legacy.Save(savedFile);
        var reloaded = WorkspaceState.Load(savedFile);
        check(!reloaded.ConfirmFilteredCommit && reloaded.MergeDisplay == legacy.MergeDisplay,
            "workspace.json round-trips confirmFilteredCommit and mergeDisplay");
    }

    private static void TestGitHubProjectAndRecords(Action<bool, string> check)
    {
        var project = GitHubProject.Parse("git@github.com:Owner/Repo.git");
        check(project is { Name: "owner/repo" }, "GitHubProject parses git@ URL");
        check(GitHubProject.Parse("https://github.com/Owner/Repo/") == project, "GitHubProject parses https URL with trailing slash");
        check(GitHubProject.Parse("ssh://git@github.com/owner/repo.git") == project, "GitHubProject parses ssh URL");
        check(GitHubProject.Parse("git://github.com/owner/repo.git") == project, "GitHubProject parses git:// URL");

        foreach (var bad in new[]
        {
            "https://github.com.evil.invalid/org/repo",
            "https://github.com/org/repo/pulls",
            "file:///repo",
            "https://github.com/o/../",
            "https://github.com/o/r?token=test",
            "https://github.com:443/o/r"
        })
        {
            check(GitHubProject.Parse(bad) == null, $"GitHubProject rejects '{bad}'");
        }

        var sha = new string('b', 40);
        var json = """
            [{"number":21,"merged_at":"2026-01-01","merge_commit_sha":"__SHA__",
              "base":{"ref":"main","sha":"__SHA__","repo":{"full_name":"owner/repo"}},
              "head":{"ref":"feature","sha":"__SHA__","repo":{"full_name":"Owner/Repo"}}}]
            """.Replace("__SHA__", sha);
        check(project!.ParseRecords(json).Length == 1, "ParseRecords accepts valid same-repo merged PR");
        check(project.ParseRecords(json.Replace("Owner/Repo", "fork/repo")).Length == 0, "ParseRecords rejects fork PR");
        check(project.ParseRecords(json.Replace("\"2026-01-01\"", "null")).Length == 0, "ParseRecords rejects unmerged PR");
        check(project.ParseRecords(json.Replace(sha, "--invalid")).Length == 0, "ParseRecords rejects invalid SHA");
    }

    private static async Task TestOfflineCacheScope(string root, Action<bool, string> check)
    {
        var cacheDir = Path.Combine(root, ".git", "merge-cache-test");
        Directory.CreateDirectory(cacheDir);
        var pr = new MergeRecord(
            "owner/repo", 21, "feature", "main",
            new string('a', 40), new string('b', 40), new string('c', 40),
            "2026-01-01T12:00:00Z");
        var payload = new { Date = DateTimeOffset.MinValue, Records = new[] { pr } };
        await File.WriteAllTextAsync(Path.Combine(cacheDir, "owner+repo.json"), JsonSerializer.Serialize(payload));

        using var http = new HttpClient(new OfflineHandler());
        var client = new GitHubMergeRecords(cacheDir, http);
        var project = GitHubProject.Parse("https://github.com/owner/repo")!;
        var response = await client.LoadAsync(project);
        check(response.Offline && response.Records.SequenceEqual([pr]), "offline cache serves matching repository records");

        var other = GitHubProject.Parse("https://github.com/owner/other")!;
        var otherResponse = await client.LoadAsync(other);
        check(otherResponse.Offline && otherResponse.Records.Length == 0, "offline cache is scoped per repository");
    }

    private static void TestOverlappingVirtualMergeLayout(Action<bool, string> check)
    {
        var commits = Enumerable.Range(0, 6)
            .Select(i => new Commit(i.ToString(), i.ToString(), "", "", 0, 0, 0, [], [], []))
            .ToArray();
        var links = new[]
        {
            new BranchMerge(BranchMergeState.Merged, BranchMergeMethod.Squash, "main",
                new MergeRecord("owner/repo", 1, "f1", "main", "3", "base", "0", "2026-01-01"), 2),
            new BranchMerge(BranchMergeState.Merged, BranchMergeMethod.Squash, "main",
                new MergeRecord("owner/repo", 2, "f2", "main", "1", "base", "4", "2026-01-02"), 2)
        };
        var layout = VirtualMergeLayout.Build(commits, links);
        check(layout.Segments.TryGetValue("2", out var middle)
              && middle.Select(s => s.Lane).Distinct().Count() == 2
              && middle.All(s => s.Part == VirtualSegmentPart.Middle),
            "overlapping virtual merge links use distinct lanes");
        check(layout.Segments["0"].First().Part == VirtualSegmentPart.Top
              && layout.Segments["4"].First().Part == VirtualSegmentPart.Bottom
              && !layout.Segments.ContainsKey("5"),
            "virtual merge segment parts match top/bottom endpoints");
        check(commits.All(c => c.Incoming.Length == 0 && c.Outgoing.Length == 0),
            "virtual merge layout never mutates commit edges");
    }

    private static void TestBranchMergeFilter(Action<bool, string> check)
    {
        var sha = new string('a', 40);
        var main = new BranchRef("refs/heads/main", "main", null, sha, "main", null, false);
        var current = new BranchRef("refs/heads/current", "current", null, sha, "cur", null, true);
        var merged = new BranchRef("refs/heads/merged", "merged", null, sha, "done", null, false);
        var occupied = new BranchRef("refs/heads/occupied", "occupied", null, sha, "wt", null, false);
        var active = new BranchRef("refs/heads/active", "active", null, sha, "wip", null, false);
        var originSame = new BranchRef("refs/remotes/origin/merged", "merged", "origin", sha, "done", null, false);
        var originMoved = new BranchRef("refs/remotes/origin/merged", "merged", "origin", new string('b', 40), "moved", null, false);

        var pr = new MergeRecord("owner/repo", 7, "merged", "main", sha, new string('c', 40), new string('d', 40), "2026-01-01");
        var byBranch = new Dictionary<string, BranchMerge>(StringComparer.Ordinal)
        {
            ["current"] = new(BranchMergeState.Merged, BranchMergeMethod.Native, "main", null, null),
            ["merged"] = new(BranchMergeState.Merged, BranchMergeMethod.Squash, "main", pr, 2),
            ["occupied"] = new(BranchMergeState.Merged, BranchMergeMethod.Native, "main", null, null),
            ["active"] = new(BranchMergeState.Advanced, BranchMergeMethod.Squash, "main", pr, 2)
        };
        var trees = new[] { new Worktree("/wt", "occupied", false, false, false) };
        var opts = new MergeDisplayOptions { Enabled = true, HideMerged = true };
        var visible = BranchMergeFilter.VisibleLocalBranches([main, current, merged, occupied, active], trees, byBranch, opts, revealHidden: false);
        check(visible.Select(b => b.Name).SequenceEqual(["main", "current", "occupied", "active"]),
            "hideMerged keeps main, current, worktree-occupied, and non-merged branches");
        check(BranchMergeFilter.InfoForBranch(originSame, byBranch) != null
              && BranchMergeFilter.InfoForBranch(originMoved, byBranch) == null,
            "remote origin branch badge requires exact PR head match");
    }

    private static async Task TestGitMergeAnalysisEndToEnd(string root, string bridge, Action<bool, string> check)
    {
        async Task<string> RunGitOut(string dir, params string[] args)
        {
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(start)!;
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdoutTask, stderrTask, p.WaitForExitAsync());
            if (p.ExitCode != 0)
            {
                var err = stderrTask.Result.Trim();
                throw new IOException(string.IsNullOrEmpty(err)
                    ? $"git {string.Join(' ', args)} failed ({p.ExitCode})"
                    : $"git {string.Join(' ', args)} failed ({p.ExitCode}): {err}");
            }
            return stdoutTask.Result.TrimEnd('\r', '\n');
        }

        async Task<string> PrepareRepo(string name, int count = 3)
        {
            var dir = Directory.CreateDirectory(Path.Combine(root, ".git", name)).FullName;
            await RunGitOut(dir, "init", "-b", "main");
            await RunGitOut(dir, "config", "user.name", "Test");
            await RunGitOut(dir, "config", "user.email", "test@example.invalid");
            await RunGitOut(dir, "config", "commit.gpgsign", "false");
            await RunGitOut(dir, "config", "core.hooksPath", ".git/no-hooks");
            await File.WriteAllTextAsync(Path.Combine(dir, "base"), "base");
            await RunGitOut(dir, "add", "base");
            await RunGitOut(dir, "commit", "-m", "base");
            await RunGitOut(dir, "switch", "-c", "feature");
            for (int i = 1; i <= count; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(dir, $"part{i}"), $"part{i}");
                await RunGitOut(dir, "add", $"part{i}");
                await RunGitOut(dir, "commit", "-m", $"part{i}");
            }
            var tip = await RunGitOut(dir, "rev-parse", "HEAD");
            await RunGitOut(dir, "switch", "main");
            return tip;
        }

        static MergeRecord Rec(string head, string baseSha, string result) =>
            new("owner/repo", 21, "feature", "main", head, baseSha, result, "2026-01-01T12:00:00Z");

        async Task<BranchMerge?> Analyze(Repository r, params MergeRecord[] records)
        {
            var catalog = await r.Branches(default);
            var native = await r.NativeMergedBranches(catalog);
            var map = await r.AnalyzeMergedBranches(catalog, records, native);
            return map.GetValueOrDefault("feature");
        }

        // Squash + advanced + layout pinning + unrelated rewrite
        var squashHead = await PrepareRepo("merge-squash");
        var squashDir = Path.Combine(root, ".git", "merge-squash");
        var squashRepo = await Repository.Open(squashDir, default, bridge);
        var squashBase = await RunGitOut(squashDir, "rev-parse", "main");
        await RunGitOut(squashDir, "merge", "--squash", "feature");
        await RunGitOut(squashDir, "commit", "-m", "Combined (#21)");
        var squashResult = await RunGitOut(squashDir, "rev-parse", "main");
        var pr = Rec(squashHead, squashBase, squashResult);
        check(await Analyze(squashRepo) == null, "squash without PR record is not reported merged");
        var match = await Analyze(squashRepo, pr);
        check(match is { Method: BranchMergeMethod.Squash, State: BranchMergeState.Merged, CommitCount: 3, IsVirtual: true },
            "squash PR with multi-commit evidence detected as virtual squash merge");

        await File.WriteAllTextAsync(Path.Combine(squashDir, "later"), "later");
        await RunGitOut(squashDir, "add", "later");
        await RunGitOut(squashDir, "commit", "-m", "later");
        await RunGitOut(squashDir, "switch", "feature");
        await File.WriteAllTextAsync(Path.Combine(squashDir, "more"), "more");
        await RunGitOut(squashDir, "add", "more");
        await RunGitOut(squashDir, "commit", "-m", "more");
        var advanced = await Analyze(squashRepo, pr);
        check(advanced is { State: BranchMergeState.Advanced }, "new commits after squash merge reported as advanced");

        var rows = await squashRepo.History(default);
        var layout = VirtualMergeLayout.Build(rows, [advanced!]);
        var currentHead = await RunGitOut(squashDir, "rev-parse", "HEAD");
        check(layout.Segments.TryGetValue(squashResult, out var rSegs) && rSegs.Length == 1
              && layout.Segments.TryGetValue(squashHead, out var hSegs) && hSegs.Length == 1
              && !layout.Segments.ContainsKey(currentHead),
            "virtual merge link pins to original PR head instead of new commits");

        var hidden = VirtualMergeLayout.Build(rows, [advanced!], showLines: false);
        check(hidden.Segments.Count == 0 && hidden.Badges.ContainsKey(squashResult),
            "hiding virtual merge lines keeps result commit badges");
        check(VirtualMergeLayout.Build(rows.Where(r => r.Hash != squashHead).ToArray(), [advanced!]).Segments.Count == 0,
            "virtual merge layout drops segment when head commit is not visible");

        await RunGitOut(squashDir, "switch", "main");
        await RunGitOut(squashDir, "branch", "-f", "feature", squashBase);
        await RunGitOut(squashDir, "switch", "feature");
        await File.WriteAllTextAsync(Path.Combine(squashDir, "unrelated"), "unrelated");
        await RunGitOut(squashDir, "add", "unrelated");
        await RunGitOut(squashDir, "commit", "-m", "unrelated");
        check((await Analyze(squashRepo, pr))?.State == BranchMergeState.Unverified,
            "rewritten unrelated branch stays unverified");
        check((await RunGitOut(squashDir, "status", "--porcelain")).Length == 0,
            "merge analysis never mutates working tree");

        // Rebase + ordinary --no-ff merge
        var rbHead = await PrepareRepo("merge-rebase", 2);
        var rbDir = Path.Combine(root, ".git", "merge-rebase");
        var rbRepo = await Repository.Open(rbDir, default, bridge);
        await File.WriteAllTextAsync(Path.Combine(rbDir, "on-main"), "on-main");
        await RunGitOut(rbDir, "add", "on-main");
        await RunGitOut(rbDir, "commit", "-m", "on-main");
        var rbBase = await RunGitOut(rbDir, "rev-parse", "HEAD");
        await RunGitOut(rbDir, "cherry-pick", "feature~1", "feature");
        var rbResult = await RunGitOut(rbDir, "rev-parse", "HEAD");
        check(await Analyze(rbRepo, Rec(rbHead, rbBase, rbResult)) is { Method: BranchMergeMethod.Rebase, IsVirtual: true },
            "multi-commit rebase merge matched via git cherry");
        await RunGitOut(rbDir, "merge", "--no-ff", "feature", "-m", "merged");
        var noFfResult = await RunGitOut(rbDir, "rev-parse", "HEAD");
        check((await Analyze(rbRepo))?.Method == BranchMergeMethod.Native, "native merge detected without PR record");
        check(await Analyze(rbRepo, Rec(rbHead, rbResult, noFfResult)) is { Method: BranchMergeMethod.Merge, IsVirtual: false },
            "ordinary --no-ff merge keeps real edges");

        // Single commit is ambiguous & wrong target stays unverified
        var singleHead = await PrepareRepo("merge-single", 1);
        var singleDir = Path.Combine(root, ".git", "merge-single");
        var singleRepo = await Repository.Open(singleDir, default, bridge);
        var singleBase = await RunGitOut(singleDir, "rev-parse", "main");
        await RunGitOut(singleDir, "merge", "--squash", "feature");
        await RunGitOut(singleDir, "commit", "-m", "combined");
        var singleResult = await RunGitOut(singleDir, "rev-parse", "main");
        var singlePr = Rec(singleHead, singleBase, singleResult);
        check((await Analyze(singleRepo, singlePr))?.Method == BranchMergeMethod.Unspecified,
            "single rewritten commit stays unspecified");
        await RunGitOut(singleDir, "switch", "feature");
        await RunGitOut(singleDir, "branch", "-f", "main", singleBase);
        check(await Analyze(singleRepo, singlePr) is { State: BranchMergeState.Unverified, IsVirtual: false },
            "moved target branch marks PR unverified");

        // Remote-only source after local branch deletion
        var remHead = await PrepareRepo("merge-remote");
        var remDir = Path.Combine(root, ".git", "merge-remote");
        var remRepo = await Repository.Open(remDir, default, bridge);
        var remBase = await RunGitOut(remDir, "rev-parse", "main");
        await RunGitOut(remDir, "merge", "--squash", "feature");
        await RunGitOut(remDir, "commit", "-m", "combined");
        var remResult = await RunGitOut(remDir, "rev-parse", "main");
        await RunGitOut(remDir, "remote", "add", "origin", "https://github.com/owner/repo.git");
        await RunGitOut(remDir, "update-ref", "refs/remotes/origin/feature", remHead);
        await RunGitOut(remDir, "branch", "-D", "feature");
        check((await Analyze(remRepo, Rec(remHead, remBase, remResult)))?.Method == BranchMergeMethod.Squash,
            "remote-only origin branch still analyzed after local deletion");
    }
}
