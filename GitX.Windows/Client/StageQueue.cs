namespace GitX.Client;

// Owned by the UI thread. Keep each intent visible until the index has been read back.
public sealed class StageQueue
{
    private sealed class Request(Change source)
    {
        public Change Source { get; } = source;
        public bool Target { get; set; } = !source.Staged;
        public bool Writing { get; set; }
        public bool Partial { get; set; }
    }

    private readonly Dictionary<string, Request> requests = new(StringComparer.Ordinal);

    public bool IsPending(string path) => requests.ContainsKey(path);

    public bool CanToggle(Change change) =>
        !requests.TryGetValue(change.Path, out var request)
        || (request.Source == change && !request.Partial);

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

    public void Complete(Change[] batch, List<Change> actual)
    {
        foreach (var source in batch)
        {
            // A second click during the write may have reversed the requested state.
            // Only that reversal may use a fresh index entry. Never retry a failed write.
            if (!requests.Remove(source.Path, out var latest) || latest.Partial || latest.Target != source.Staged) continue;
            var rows = actual.Where(c => c.Path == source.Path).Take(2).ToArray();
            if (rows is [var current] && !current.Conflict && current.Staged != latest.Target)
                Set(current, latest.Target);
        }
    }

    public void Clear() => requests.Clear();
}
