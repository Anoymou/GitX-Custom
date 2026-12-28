namespace GitX.Client;

public static class WorkspaceRefresh
{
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
