using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GitX.Client;

public sealed record MergeDisplayOptions
{
    public bool Enabled { get; init; } = true;
    public bool Github { get; init; } = true;
    public bool Lines { get; init; } = true;
    public bool Numbers { get; init; } = true;
    public bool Methods { get; init; } = true;
    public bool HideMerged { get; init; }
}

public enum BranchMergeState
{
    Merged,
    Advanced,
    Unverified
}

public enum BranchMergeMethod
{
    Native,
    Merge,
    Squash,
    Rebase,
    Unspecified
}

/// <summary>
/// Only the immutable parts of a merged, same-repository PR are retained.
/// </summary>
public sealed record MergeRecord(
    string Repository,
    int Number,
    string Source,
    string Target,
    string Head,
    string Base,
    string Result,
    string MergedAt)
{
    public string Url => $"https://github.com/{Repository}/pull/{Number}";

    public bool IsValid =>
        Number > 0
        && !string.IsNullOrEmpty(Source)
        && !string.IsNullOrEmpty(Target)
        && !string.Equals(Source, Target, StringComparison.Ordinal)
        && !string.IsNullOrEmpty(MergedAt)
        && IsFullSha(Head)
        && IsFullSha(Base)
        && IsFullSha(Result);

    private static bool IsFullSha(string? value) =>
        value is { Length: 40 } && value.All(char.IsAsciiHexDigit);
}

public sealed record BranchMerge(
    BranchMergeState State,
    BranchMergeMethod Method,
    string Target,
    MergeRecord? Record,
    int? CommitCount)
{
    public string MethodLabel => Method switch
    {
        BranchMergeMethod.Native => "Git",
        BranchMergeMethod.Merge => "Merge",
        BranchMergeMethod.Squash => "Squash",
        BranchMergeMethod.Rebase => "Rebase",
        _ => "PR"
    };

    public bool IsVirtual =>
        State != BranchMergeState.Unverified
        && Method is BranchMergeMethod.Squash or BranchMergeMethod.Rebase or BranchMergeMethod.Unspecified;
}

public sealed record GitHubProject(string Name)
{
    public static GitHubProject? Parse(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return null;
        var value = origin.Trim();
        if (value.Contains('?') || value.Contains('#')) return null;

        if (value.StartsWith("git@github.com:", StringComparison.Ordinal))
        {
            value = "ssh://git@github.com/" + value["git@github.com:".Length..];
        }

        // Check raw path segments before Uri normalization collapses "." or "..".
        var schemeSep = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeSep <= 0) return null;
        var scheme = value[..schemeSep].ToLowerInvariant();
        if (scheme is not ("https" or "ssh" or "git")) return null;

        var afterScheme = value[(schemeSep + 3)..];
        var pathStart = afterScheme.IndexOf('/');
        if (pathStart < 0) return null;
        var authority = afterScheme[..pathStart];
        var rawPath = afterScheme[pathStart..];

        // Strip optional userinfo and reject explicit ports.
        var atIndex = authority.LastIndexOf('@');
        var hostPort = atIndex >= 0 ? authority[(atIndex + 1)..] : authority;
        if (hostPort.Contains(':') || !string.Equals(hostPort, "github.com", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort)
            return null;

        var parts = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2) return null;

        var owner = parts[0];
        var repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? parts[1][..^4]
            : parts[1];

        if (!IsSafeSegment(owner) || !IsSafeSegment(repo)) return null;
        return new GitHubProject($"{owner}/{repo}".ToLowerInvariant());
    }

    private static bool IsSafeSegment(string part) =>
        part is not ("" or "." or "..")
        && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_');

    public MergeRecord[] ParseRecords(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Expected a JSON array of pull requests.");

        var records = new List<MergeRecord>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("number", out var numberProp) || numberProp.ValueKind != JsonValueKind.Number
                || !numberProp.TryGetInt32(out var number))
                continue;
            if (!item.TryGetProperty("merged_at", out var mergedAtProp) || mergedAtProp.ValueKind != JsonValueKind.String)
                continue;
            var mergedAt = mergedAtProp.GetString();
            if (!item.TryGetProperty("merge_commit_sha", out var resultProp) || resultProp.ValueKind != JsonValueKind.String)
                continue;
            var resultSha = resultProp.GetString();
            if (mergedAt == null || resultSha == null) continue;

            if (!TryReadRef(item, "head", out var headRepo, out var headRef, out var headSha)) continue;
            if (!TryReadRef(item, "base", out var baseRepo, out var baseRef, out var baseSha)) continue;

            if (!string.Equals(headRepo, Name, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(baseRepo, Name, StringComparison.OrdinalIgnoreCase))
                continue;

            var record = new MergeRecord(Name, number, headRef, baseRef, headSha, baseSha, resultSha, mergedAt);
            if (record.IsValid) records.Add(record);
        }
        return [.. records];
    }

    private static bool TryReadRef(JsonElement pull, string propertyName, out string repoFullName, out string refName, out string sha)
    {
        repoFullName = "";
        refName = "";
        sha = "";
        if (!pull.TryGetProperty(propertyName, out var refObj) || refObj.ValueKind != JsonValueKind.Object)
            return false;
        if (!refObj.TryGetProperty("repo", out var repoObj) || repoObj.ValueKind != JsonValueKind.Object)
            return false;
        if (!repoObj.TryGetProperty("full_name", out var fullNameProp) || fullNameProp.ValueKind != JsonValueKind.String)
            return false;
        if (!refObj.TryGetProperty("ref", out var refProp) || refProp.ValueKind != JsonValueKind.String)
            return false;
        if (!refObj.TryGetProperty("sha", out var shaProp) || shaProp.ValueKind != JsonValueKind.String)
            return false;

        repoFullName = fullNameProp.GetString() ?? "";
        refName = refProp.GetString() ?? "";
        sha = shaProp.GetString() ?? "";
        return true;
    }
}

public sealed record MergeRecordsResponse(MergeRecord[] Records, bool Offline);

public sealed class GitHubMergeRecords
{
    public static GitHubMergeRecords Shared { get; } = new();

    private sealed record CachePayload(DateTimeOffset Date, MergeRecord[] Records);

    private readonly string directory;
    private readonly HttpClient httpClient;
    private readonly object gate = new();
    private readonly Dictionary<string, DateTimeOffset> retryAfter = new(StringComparer.Ordinal);

    public GitHubMergeRecords(string? cacheDirectory = null, HttpClient? httpClient = null)
    {
        directory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GitX", "Cache", "MergedPulls");
        this.httpClient = httpClient ?? CreateDefaultClient();
    }

    private static HttpClient CreateDefaultClient() => new(new HttpClientHandler
    {
        UseCookies = false,
        UseDefaultCredentials = false
    })
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    public async Task<MergeRecordsResponse> LoadAsync(GitHubProject project, bool force = false, CancellationToken token = default)
    {
        var file = Path.Combine(directory, project.Name.Replace('/', '+') + ".json");
        CachePayload? cache = null;
        if (File.Exists(file))
        {
            try
            {
                cache = JsonSerializer.Deserialize<CachePayload>(await File.ReadAllBytesAsync(file, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { cache = null; }
        }

        var cached = cache?.Records?
            .Where(r => string.Equals(r.Repository, project.Name, StringComparison.Ordinal) && r.IsValid)
            .ToArray() ?? [];

        if (!force && cache != null && (DateTimeOffset.UtcNow - cache.Date).TotalSeconds < 900)
            return new MergeRecordsResponse(cached, Offline: false);

        if (!force)
        {
            lock (gate)
            {
                if (retryAfter.TryGetValue(project.Name, out var next) && next > DateTimeOffset.UtcNow)
                    return new MergeRecordsResponse(cached, Offline: true);
            }
        }

        try
        {
            // Never send a local path, branch name, Git credential or remote URL to the API.
            var url = $"https://api.github.com/repos/{project.Name}/pulls?state=closed&sort=updated&direction=desc&per_page=100";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.ParseAdd("GitX");

            using var response = await httpClient.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException($"Unexpected status {(int)response.StatusCode}");

            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var fresh = project.ParseRecords(body);
            token.ThrowIfCancellationRequested();

            var seen = fresh.Select(r => r.Number).ToHashSet();
            var records = fresh
                .Concat(cached.Where(r => !seen.Contains(r.Number)))
                .OrderByDescending(r => r.MergedAt, StringComparer.Ordinal)
                .Take(500)
                .ToArray();

            lock (gate) retryAfter.Remove(project.Name);
            WriteCacheAtomic(file, new CachePayload(DateTimeOffset.UtcNow, records));
            return new MergeRecordsResponse(records, Offline: false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            if (!token.IsCancellationRequested)
            {
                lock (gate) retryAfter[project.Name] = DateTimeOffset.UtcNow.AddSeconds(120);
            }
            return new MergeRecordsResponse(cached, Offline: true);
        }
    }

    private void WriteCacheAtomic(string file, CachePayload payload)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(payload));
                File.Move(tmp, file, true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        catch { }
    }
}

public enum VirtualSegmentPart
{
    Top,
    Middle,
    Bottom
}

public sealed record VirtualSegment(VirtualSegmentPart Part, int Lane, BranchMerge Merge);

/// <summary>
/// A second drawing layer. It never adds a parent to a Git commit or a lane to its real graph.
/// </summary>
public sealed class VirtualMergeLayout
{
    public static VirtualMergeLayout Empty { get; } = new(
        new Dictionary<string, VirtualSegment[]>(StringComparer.Ordinal),
        new Dictionary<string, BranchMerge>(StringComparer.Ordinal),
        0);

    public IReadOnlyDictionary<string, VirtualSegment[]> Segments { get; }
    public IReadOnlyDictionary<string, BranchMerge> Badges { get; }
    public int LaneCount { get; }

    private VirtualMergeLayout(
        IReadOnlyDictionary<string, VirtualSegment[]> segments,
        IReadOnlyDictionary<string, BranchMerge> badges,
        int laneCount)
    {
        Segments = segments;
        Badges = badges;
        LaneCount = laneCount;
    }

    public static VirtualMergeLayout Build(IReadOnlyList<Commit> commits, IEnumerable<BranchMerge> merges, bool showLines = true)
    {
        var mergeList = merges as IReadOnlyCollection<BranchMerge> ?? merges.ToArray();
        if (mergeList.Count == 0 || commits.Count == 0) return Empty;

        var positions = new Dictionary<string, int>(commits.Count, StringComparer.Ordinal);
        for (int i = 0; i < commits.Count; i++) positions[commits[i].Hash] = i;

        var badges = new Dictionary<string, BranchMerge>(StringComparer.Ordinal);
        var intervals = new List<(int Lo, int Hi, BranchMerge Info)>();

        foreach (var info in mergeList)
        {
            if (info.State == BranchMergeState.Unverified || info.Record is not { } pr) continue;
            badges[pr.Result] = info;
            if (!showLines || !info.IsVirtual) continue;
            if (!positions.TryGetValue(pr.Result, out var a) || !positions.TryGetValue(pr.Head, out var b) || a == b)
                continue;
            intervals.Add((Math.Min(a, b), Math.Max(a, b), info));
        }

        // History may be date- or topology-ordered. Route overlapping links on separate rails.
        var segmentLists = new Dictionary<string, List<VirtualSegment>>(StringComparer.Ordinal);
        var ends = new Dictionary<int, int>();
        int laneCount = 0;

        foreach (var (lo, hi, info) in intervals.OrderBy(x => x.Lo))
        {
            // Keep short links close to their endpoints even when distant history is very wide.
            int lane = 1;
            for (int i = lo; i <= hi; i++)
                lane = Math.Max(lane, MaxLaneCount(commits[i]));
            while (ends.TryGetValue(lane, out var end) && end >= lo) lane++;
            ends[lane] = hi;
            laneCount = Math.Max(laneCount, lane + 1);

            for (int i = lo; i <= hi; i++)
            {
                var part = i == lo ? VirtualSegmentPart.Top : i == hi ? VirtualSegmentPart.Bottom : VirtualSegmentPart.Middle;
                var hash = commits[i].Hash;
                if (!segmentLists.TryGetValue(hash, out var list))
                {
                    list = [];
                    segmentLists[hash] = list;
                }
                list.Add(new VirtualSegment(part, lane, info));
            }
        }

        var segments = segmentLists.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
        return new VirtualMergeLayout(segments, badges, laneCount);
    }

    private static int MaxLaneCount(Commit commit)
    {
        int max = commit.Lane;
        foreach (var e in commit.Through) { if (e.From > max) max = e.From; if (e.To > max) max = e.To; }
        foreach (var e in commit.Incoming) { if (e.From > max) max = e.From; if (e.To > max) max = e.To; }
        foreach (var e in commit.Outgoing) { if (e.From > max) max = e.From; if (e.To > max) max = e.To; }
        return max + 1;
    }
}

public static class BranchMergeFilter
{
    private static readonly HashSet<string> ProtectedBranchNames = new(StringComparer.Ordinal) { "main", "master", "develop" };

    public static BranchMerge? InfoForBranch(BranchRef branch, IReadOnlyDictionary<string, BranchMerge> byBranch)
    {
        if (branch.Remote == null) return byBranch.GetValueOrDefault(branch.Name);
        if (string.Equals(branch.Remote, "origin", StringComparison.Ordinal)
            && byBranch.TryGetValue(branch.Name, out var info)
            && info.State == BranchMergeState.Merged
            && string.Equals(info.Record?.Head, branch.Hash, StringComparison.Ordinal))
            return info;
        return null;
    }

    public static BranchRef[] VisibleLocalBranches(
        BranchRef[] locals,
        Worktree[] trees,
        IReadOnlyDictionary<string, BranchMerge> byBranch,
        MergeDisplayOptions options,
        bool revealHidden)
    {
        if (!options.Enabled || !options.HideMerged || revealHidden) return locals;
        return locals.Where(branch =>
            branch.Current
            || trees.Any(t => t.Occupies(branch.Name))
            || ProtectedBranchNames.Contains(branch.Name)
            || byBranch.GetValueOrDefault(branch.Name)?.State != BranchMergeState.Merged).ToArray();
    }
}

public sealed partial class Repository
{
    private static readonly IReadOnlyDictionary<string, string> NoLazyFetchEnv =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_NO_LAZY_FETCH"] = "1" };

    private async Task<string?> TryGitNoLazy(string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var result = await Commands.RunWithResult(
                git, Root,
                ["--no-pager", "--literal-pathspecs", "-c", "core.quotePath=false", "-c", "i18n.logOutputEncoding=UTF-8", .. args],
                token, extraEnv: NoLazyFetchEnv).ConfigureAwait(false);
            return result.ExitCode == 0 ? result.Stdout.TrimEnd('\r', '\n') : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (IOException) { return null; }
    }

    private async Task<bool> IsAncestorOrEqual(string tip, string ancestor, CancellationToken token)
    {
        if (string.Equals(tip, ancestor, StringComparison.Ordinal)) return true;
        return await TryGitNoLazy(["merge-base", "--is-ancestor", ancestor, tip], token).ConfigureAwait(false) != null;
    }

    private static BranchRef? FindMergeTarget(BranchCatalog catalog, string name) =>
        catalog.Local.FirstOrDefault(b => b.FullRef == "refs/heads/" + name)
        ?? catalog.Tracking.FirstOrDefault(b => b.FullRef == "refs/remotes/origin/" + name);

    public Task<string?> OriginUrl(CancellationToken token = default) =>
        TryGitNoLazy(["config", "--get", "remote.origin.url"], token);

    /// <summary>
    /// All checks use immutable object IDs. No checkout, fetch, rewrite or branch deletion.
    /// </summary>
    public async Task<Dictionary<string, BranchMerge>> NativeMergedBranches(BranchCatalog catalog, CancellationToken token = default)
    {
        var result = new Dictionary<string, BranchMerge>(StringComparer.Ordinal);
        var symbolic = await TryGitNoLazy(["symbolic-ref", "-q", "refs/remotes/origin/HEAD"], token).ConfigureAwait(false);
        string? preferred = symbolic != null && symbolic.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)
            ? symbolic["refs/remotes/origin/".Length..]
            : null;

        BranchRef? baseBranch = null;
        foreach (var candidate in new[] { preferred, "main", "master" })
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            baseBranch = FindMergeTarget(catalog, candidate);
            if (baseBranch != null) break;
        }
        if (baseBranch == null) return result;

        var refsRaw = await TryGitNoLazy(
            ["for-each-ref", "--merged=" + baseBranch.Hash, "--format=%(objectname)%09%(refname)", "refs/heads"],
            token).ConfigureAwait(false);
        if (refsRaw == null) return result;

        var reachable = new HashSet<string>(refsRaw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (var branch in catalog.Local)
        {
            if (string.Equals(branch.Name, baseBranch.Name, StringComparison.Ordinal)) continue;
            if (reachable.Contains(branch.Hash + "\t" + branch.FullRef))
            {
                result[branch.Name] = new BranchMerge(
                    BranchMergeState.Merged, BranchMergeMethod.Native, baseBranch.Name, null, null);
            }
        }
        return result;
    }

    public async Task<Dictionary<string, BranchMerge>> AnalyzeMergedBranches(
        BranchCatalog catalog,
        IReadOnlyList<MergeRecord> records,
        IReadOnlyDictionary<string, BranchMerge> native,
        CancellationToken token = default)
    {
        var result = new Dictionary<string, BranchMerge>(native, StringComparer.Ordinal);
        var groups = records.Where(r => r.IsValid).GroupBy(r => r.Source, StringComparer.Ordinal);

        // Prefer the local tip, but allow a still-visible origin branch after local deletion.
        foreach (var group in groups)
        {
            if (token.IsCancellationRequested) break;
            var name = group.Key;
            var branch = FindMergeTarget(catalog, name);
            var pr = group.MaxBy(r => r.MergedAt, StringComparer.Ordinal);
            if (branch == null || pr == null) continue;

            var unknown = new BranchMerge(BranchMergeState.Unverified, BranchMergeMethod.Unspecified, pr.Target, pr, null);
            var baseBranch = FindMergeTarget(catalog, pr.Target);
            if (baseBranch == null
                || !await IsAncestorOrEqual(baseBranch.Hash, pr.Result, token).ConfigureAwait(false)
                || !await IsAncestorOrEqual(branch.Hash, pr.Head, token).ConfigureAwait(false))
            {
                result.TryAdd(name, unknown);
                continue;
            }

            var parents = await TryGitNoLazy(["show", "-s", "--format=%P", pr.Result], token).ConfigureAwait(false);
            if (parents == null)
            {
                result.TryAdd(name, unknown);
                continue;
            }

            var parentIds = parents.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var countRaw = await TryGitNoLazy(["rev-list", "--count", $"{pr.Base}..{pr.Head}"], token).ConfigureAwait(false);
            int? count = int.TryParse(countRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount)
                ? parsedCount
                : null;

            BranchMergeMethod method;
            if (await IsAncestorOrEqual(pr.Result, pr.Head, token).ConfigureAwait(false))
            {
                method = parentIds.Length > 1 ? BranchMergeMethod.Merge : BranchMergeMethod.Native;
            }
            else if (parentIds.Length == 1 && count is > 1 && string.Equals(parents, pr.Base, StringComparison.Ordinal))
            {
                // A multi-commit PR became exactly one new commit on its recorded base.
                method = BranchMergeMethod.Squash;
            }
            else if (parentIds.Length == 1 && count is > 1
                && await TryGitNoLazy(["rev-list", "--count", "--first-parent", $"{pr.Base}..{pr.Result}"], token).ConfigureAwait(false) == count.Value.ToString(CultureInfo.InvariantCulture)
                && await IsAncestorOrEqual(pr.Result, pr.Base, token).ConfigureAwait(false)
                && await TryGitNoLazy(["cherry", pr.Result, pr.Head, pr.Base], token).ConfigureAwait(false) is { } cherry
                && cherry.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Count(l => l.StartsWith("- ", StringComparison.Ordinal)) == count.Value)
            {
                method = BranchMergeMethod.Rebase;
            }
            else
            {
                // A single rewritten commit alone cannot distinguish Squash from Rebase.
                method = BranchMergeMethod.Unspecified;
            }

            var isMerged = string.Equals(branch.Hash, pr.Head, StringComparison.Ordinal)
                || await IsAncestorOrEqual(baseBranch.Hash, branch.Hash, token).ConfigureAwait(false);
            result[name] = new BranchMerge(
                isMerged ? BranchMergeState.Merged : BranchMergeState.Advanced,
                method, pr.Target, pr, count);
        }
        return result;
    }
}
