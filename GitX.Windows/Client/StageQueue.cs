namespace GitX.Client;

// Owned by the UI thread. Keep each intent visible until the index has been read back.
public sealed class StageQueue
{
    private sealed class Request(Change source, string? restageEntry = null)
    {
        public Change Source { get; } = source;
        public bool Target { get; set; } = !source.Staged;
        public bool Writing { get; set; }
        public bool Partial { get; set; }
        public string? RestageEntry { get; } = restageEntry;
        public string? WrittenEntry { get; set; }
        // A rename can split into a deletion and an untracked file after restore.
        public bool Reversible => !Partial && Source.Original == null && Source.Code is 'M' or '?' or 'A' or 'D';
    }

    private readonly Dictionary<string, Request> requests = new(StringComparer.Ordinal);

    public bool IsPending(string path) => requests.ContainsKey(path);

    public bool CanToggle(Change change) =>
        !requests.TryGetValue(change.Path, out var request)
        || (request.Source == change && (!request.Writing || request.Reversible));

    public void Set(Change change, bool target)
    {
        if (!CanToggle(change)) return;
        if (requests.TryGetValue(change.Path, out var request) && request.Writing)
            request.Target = target;
        else if (target == change.Staged)
            requests.Remove(change.Path);
        else
            requests[change.Path] = new Request(change);
    }

    public bool IsChecked(Change change) =>
        requests.TryGetValue(change.Path, out var request) && request.Source == change
            ? request.Target : change.Staged;

    public Change[] TakeBatch(IReadOnlyList<Change> current)
    {
        if (requests.Count == 0) return [];
        // Whole-file add and restore are not inverses for a partially staged path.
        // Inspect the full snapshot, including rows hidden by a filter or collapsed group.
        foreach (var row in current)
            if (requests.TryGetValue(row.Path, out var r) && row.Staged != r.Source.Staged)
                r.Partial = true;

        var batch = requests.Values.Where(r => !r.Writing).ToArray();
        foreach (var request in batch) request.Writing = true;
        return batch.Select(r => r.Source).ToArray();
    }

    public async Task WriteBatch(Repository owner, Change[] batch, CancellationToken token)
    {
        foreach (var group in batch.GroupBy(c => !c.Staged))
        {
            // A waiting bulk command can also reverse this write, including a partial file.
            var entries = await owner.ExpectedStageEntries(group, token);
            // Re-adding after a successful restore must not pick up a newer worktree edit.
            foreach (var change in group)
                if (requests[change.Path].RestageEntry is { } original && entries.GetValueOrDefault(change.Path) != original)
                    throw new InvalidOperationException("文件状态已变化，请刷新。 / File changed. Refresh the workspace.");

            await owner.StageBatch(group, group.Key, token, requireCurrent: true);
            foreach (var (path, entry) in entries)
                requests[path].WrittenEntry = entry;
        }
    }

    // Report an unexpected index entry before a waiting bulk command can act on it.
    public string? Complete(Change[] batch, List<Change> actual, bool sameHead = true)
    {
        string? skipped = null;
        var byPath = actual.ToLookup(c => c.Path, StringComparer.Ordinal);
        var renamedFrom = actual.Where(c => c.Staged && c.Code == 'R').Select(c => c.Original).ToHashSet(StringComparer.Ordinal);
        bool IsStaged(string path) => renamedFrom.Contains(path) || byPath[path].Any(c => c.Staged);

        foreach (var source in batch)
        {
            if (!requests.Remove(source.Path, out var latest)) continue;
            var rows = byPath[source.Path].Take(2).ToArray();
            // A restore removes both ends of a rename. A whole-file add must leave
            // the predicted index entry, even if a later click reversed the intent.
            bool unexpected = source.Staged
                ? IsStaged(source.Path) || (source.Code == 'R' && source.Original != null && IsStaged(source.Original))
                : rows.Any(c => !c.Staged || latest.WrittenEntry == null || c.IndexEntry != latest.WrittenEntry)
                    || (source.Code != 'D' && renamedFrom.Contains(source.Path));
            if (unexpected)
            {
                skipped ??= source.Path;
                continue;
            }
            if (!latest.Reversible || latest.Target != source.Staged) continue;

            // Status alone cannot tell us who wrote the index. Only reverse a successful
            // write whose staged entry matches the one we expected before dispatch.
            var expectedCode = source.Code switch { '?' => 'A', 'A' => '?', _ => source.Code };
            if (!sameHead || latest.WrittenEntry is not { } entry || rows is not [var current]
                || current.Original != null || current.Code != expectedCode)
            {
                skipped ??= source.Path;
                continue;
            }
            requests[source.Path] = new Request(current, source.Staged ? entry : null);
        }
        return skipped;
    }

    public void Clear() => requests.Clear();
}
