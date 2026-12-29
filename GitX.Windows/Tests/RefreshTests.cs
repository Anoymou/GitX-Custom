using GitX.Client;

internal static class RefreshTests
{
    public static async Task Run(Repository repo, Commit[] history, Action<bool, string> check)
    {
        var staged = new Change("a", null, 'M', true, "100644:one");
        var initial = new Snapshot("main", "head", [staged]);
        check(WorkspaceRefresh.SameStatus(initial, new("main", "head", [staged with { }])),
            "a delayed index notification with the same content needs no workspace load");
        check(!WorkspaceRefresh.SameStatus(initial, initial with { Changes = [staged with { IndexEntry = "100644:two" }] })
            && !WorkspaceRefresh.SameStatus(initial, initial with { Changes = [staged, new("a", null, 'M', false)] }),
            "external staged content and partial changes invalidate the index snapshot");
        check(!WorkspaceRefresh.SameStatus(null, initial)
            && !WorkspaceRefresh.SameStatus(initial, initial with { Head = "next" })
            && !WorkspaceRefresh.SameStatus(initial, initial with { Branch = "next" }),
            "a different HEAD or branch requires a workspace load");

        var requests = new WorkspaceRefreshQueue();
        check(requests.TryStart(repo, manual: true, busy: false), "F5 starts when idle");
        check(!requests.TryStart(repo, manual: true, busy: false)
            && !requests.TryStart(repo, manual: true, busy: false),
            "repeated F5 requests do not start concurrent reads");
        requests.Finish();
        check(requests.TakePending(repo, busy: false) && !requests.TakePending(repo, busy: false),
            "repeated F5 requests coalesce into exactly one follow-up");

        requests.TryStart(repo, manual: true, busy: false);
        requests.Interrupt();
        check(!requests.TakePending(repo, busy: false), "command finishing first waits for the interrupted read");
        requests.Finish();
        check(!requests.TakePending(repo, busy: true) && requests.TakePending(repo, busy: false),
            "manual retry waits for foreground work even with automatic refresh off");

        requests.TryStart(repo, manual: false, busy: false);
        requests.Interrupt();
        requests.Finish();
        check(!requests.TakePending(repo, busy: false), "an automatic read cannot schedule a manual retry");
        requests.TryStart(repo, manual: false, busy: false);
        requests.TryStart(repo, manual: true, busy: false);
        requests.Interrupt();
        requests.Finish();
        check(requests.TakePending(repo, busy: false), "F5 survives interruption of an automatic read");

        var reopened = await Repository.Open(repo.Root, default);
        requests.TryStart(repo, manual: true, busy: true);
        check(!requests.TakePending(reopened, busy: false) && !requests.TakePending(repo, busy: false),
            "a queued F5 cannot cross a repository switch, even at the same path");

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
