namespace GitX.Client;

public sealed record BranchSearchResult(BranchRef[] Local, BranchRef[] Remote);

public static class BranchSearch
{
    public static BranchSearchResult Filter(BranchCatalog? catalog, string? query)
    {
        if (catalog == null) return new([], []);
        var term = (query ?? "").Trim();
        bool Matches(BranchRef branch) =>
            term.Length == 0 || branch.Label.Contains(term, StringComparison.OrdinalIgnoreCase);

        var locals = catalog.Local
            .OrderByDescending(b => b.Current)
            .Where(Matches)
            .ToArray();
        var remotes = catalog.Tracking
            .Where(Matches)
            .ToArray();
        return new(locals, remotes);
    }

    public static BranchRef? SubmitTarget(IReadOnlyList<BranchRef> matches, string? query, string? highlightedFullRef)
    {
        if (!string.IsNullOrEmpty(highlightedFullRef))
        {
            for (int i = 0; i < matches.Count; i++)
            {
                if (matches[i].FullRef == highlightedFullRef)
                    return matches[i];
            }
        }
        var term = (query ?? "").Trim();
        return term.Length == 0 || matches.Count == 0 ? null : matches[0];
    }

    public static string? StepHighlight(IReadOnlyList<BranchRef> matches, string? currentFullRef, int delta)
    {
        if (matches.Count == 0 || delta == 0) return null;
        int index = -1;
        if (!string.IsNullOrEmpty(currentFullRef))
        {
            for (int i = 0; i < matches.Count; i++)
            {
                if (matches[i].FullRef == currentFullRef)
                {
                    index = i;
                    break;
                }
            }
        }
        if (index < 0)
            return delta > 0 ? matches[0].FullRef : matches[^1].FullRef;
        var next = Math.Clamp(index + delta, 0, matches.Count - 1);
        return matches[next].FullRef;
    }
}
