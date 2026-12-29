namespace GitX.Client;

// Accessed on the UI thread. A manual request belongs to the open repository
// instance and must survive cancellation independently of the watcher setting.
public sealed class WorkspaceRefreshQueue
{
    private Repository? activeManual;
    private Repository? pending;
    private bool running;

    public bool TryStart(Repository target, bool manual, bool busy)
    {
        if (busy || running)
        {
            if (manual) pending = target;
            return false;
        }
        running = true;
        activeManual = manual ? target : null;
        return true;
    }

    public void Interrupt() => pending ??= activeManual;

    public void Clear() => pending = activeManual = null;

    public void Finish()
    {
        activeManual = null;
        running = false;
    }

    public bool TakePending(Repository? current, bool busy)
    {
        if (busy || running || pending == null) return false;
        bool resume = pending == current;
        pending = null;
        return resume;
    }
}

public static class WorkspaceRefresh
{
    public static bool SameStatus(Snapshot? current, Snapshot next) =>
        current != null && current.Branch == next.Branch && current.Head == next.Head
        && current.Changes.SequenceEqual(next.Changes);

    // Bridge reads allocate fresh arrays, even when all rows are unchanged.
    public static bool SameHistory(Commit[] current, Commit[] next)
    {
        if (current.Length != next.Length) return false;
        for (int i = 0; i < current.Length; i++)
        {
            var a = current[i];
            var b = next[i];
            if (a.Hash != b.Hash || a.ShortHash != b.ShortHash || a.Subject != b.Subject
                || a.Author != b.Author || a.Timestamp != b.Timestamp || a.Lane != b.Lane || a.Color != b.Color
                || !a.Incoming.AsSpan().SequenceEqual(b.Incoming)
                || !a.Outgoing.AsSpan().SequenceEqual(b.Outgoing)
                || !a.Through.AsSpan().SequenceEqual(b.Through)
                || !a.Refs.AsSpan().SequenceEqual(b.Refs)) return false;
        }
        return true;
    }
}

public sealed record BranchSnapshot(BranchCatalog Catalog, string[] Tags, string[] Stashes, Worktree[] Trees)
{
    public bool HasSameContent(BranchSnapshot? other) => other != null
        && Catalog.Local.SequenceEqual(other.Catalog.Local)
        && Catalog.Tracking.SequenceEqual(other.Catalog.Tracking)
        && Catalog.Remotes.SequenceEqual(other.Catalog.Remotes)
        && Tags.SequenceEqual(other.Tags)
        && Stashes.SequenceEqual(other.Stashes)
        && Trees.SequenceEqual(other.Trees);
}

public sealed partial class Repository
{
    public async Task<BranchSnapshot> ReadBranchSnapshot(CancellationToken token)
    {
        var catalog = Branches(token);
        var tags = Names("tag", token);
        var stashes = Names("stash", token);
        var trees = Worktrees(token);
        await Task.WhenAll(catalog, tags, stashes, trees).ConfigureAwait(false);
        return new(await catalog, await tags, await stashes, await trees);
    }
}
