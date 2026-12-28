using GitX.Client;

internal static class RefreshTests
{
    public static async Task Run(Repository repo, Commit[] history, Action<bool, string> check)
    {
        var reread = await repo.History(default);
        check(WorkspaceRefresh.SameHistory(history, reread), "a fresh read of the same graph keeps the history view");
        check(!WorkspaceRefresh.SameHistory(history, reread[1..]), "a changed history length refreshes the graph");
        check(!WorkspaceRefresh.SameHistory(history, [reread[0] with { Outgoing = [] }, .. reread[1..]]),
            "graph edge changes invalidate history even when commit IDs match");

        var branches = await repo.ReadBranchSnapshot(default);
        check(branches.HasSameContent(await repo.ReadBranchSnapshot(default)),
            "a fresh branch read preserves the existing drawer");
        await repo.Action("tag", "refresh-test");
        try
        {
            var tagged = await repo.History(default);
            check(history[0].Hash == tagged[0].Hash && !WorkspaceRefresh.SameHistory(history, tagged),
                "a tag at the current tip refreshes history decorations");
            check(!branches.HasSameContent(await repo.ReadBranchSnapshot(default)),
                "a tag at the current tip refreshes the branch drawer");
        }
        finally { await repo.Action("untag", "refresh-test"); }

        check(!branches.HasSameContent(branches with { Stashes = ["stash@{0}"] }),
            "stash changes refresh the drawer without a new commit");
        check(!branches.HasSameContent(branches with { Trees = [branches.Trees[0] with { Locked = true }] }),
            "worktree lock changes refresh the drawer");
        var catalog = branches.Catalog;
        var local = catalog.Local[0] with { Current = !catalog.Local[0].Current };
        check(!branches.HasSameContent(branches with { Catalog = catalog with { Local = [local, .. catalog.Local[1..]] } }),
            "changing the current branch at the same tip refreshes the drawer");
    }
}
