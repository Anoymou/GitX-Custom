namespace GitX.Client;

/// <summary>
/// A one-shot confirmation snapshot for "Stage Tracked Only" (<c>git add -u</c>).
/// </summary>
public sealed record StageTrackedReview(
    Change[] ModifiedFiles,
    Change[] DeletedFiles,
    Change[] ProtectedFiles,
    Change[] UntrackedFiles,
    Change[] ConflictedFiles,
    string[] HiddenToStagePaths,
    string Branch,
    string Head)
{
    public Change[] FilesToStage => [.. ModifiedFiles, .. DeletedFiles];
    public int TotalToStageCount => ModifiedFiles.Length + DeletedFiles.Length;
    public int ExcludedCount => ProtectedFiles.Length + UntrackedFiles.Length + ConflictedFiles.Length;
    public bool CanStage => TotalToStageCount > 0;
    public bool HasAnythingToReview => TotalToStageCount > 0 || ExcludedCount > 0;

    public bool ScopeMatches(StageTrackedReview other) =>
        ModifiedFiles.SequenceEqual(other.ModifiedFiles)
        && DeletedFiles.SequenceEqual(other.DeletedFiles)
        && ProtectedFiles.SequenceEqual(other.ProtectedFiles)
        && UntrackedFiles.SequenceEqual(other.UntrackedFiles)
        && ConflictedFiles.SequenceEqual(other.ConflictedFiles)
        && string.Equals(Branch, other.Branch, StringComparison.Ordinal)
        && string.Equals(Head, other.Head, StringComparison.Ordinal);
}

public static class StageTracked
{
    public static StageTrackedReview Evaluate(
        Snapshot snapshot,
        Project project,
        string? filterText,
        Func<Change, string> groupDisplayName)
    {
        var renamedFrom = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in snapshot.Changes)
        {
            if (!string.IsNullOrEmpty(c.Original))
                renamedFrom[c.Path] = c.Original;
        }

        var modified = new List<Change>();
        var deleted = new List<Change>();
        var protectedFiles = new List<Change>();
        var untracked = new List<Change>();
        var conflicted = new List<Change>();

        foreach (var c in snapshot.Changes)
        {
            if (c.Staged) continue;
            if (c.Conflict)
            {
                conflicted.Add(c);
            }
            else if (c.Code == '?')
            {
                untracked.Add(c);
            }
            else
            {
                var orig = c.Original ?? renamedFrom.GetValueOrDefault(c.Path);
                if (project.IsPathProtected(c.Path) || (orig != null && project.IsPathProtected(orig)))
                {
                    protectedFiles.Add(c);
                }
                else if (c.Code == 'D')
                {
                    deleted.Add(c);
                }
                else
                {
                    modified.Add(c);
                }
            }
        }

        var query = (filterText ?? "").Trim();
        var toStage = modified.Concat(deleted).ToArray();
        var hidden = query.Length == 0
            ? Array.Empty<string>()
            : toStage
                .Where(c => !FilteredCommit.MatchesFilter(c, query, groupDisplayName(c)))
                .Select(c => c.Path)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        return new StageTrackedReview(
            [.. modified],
            [.. deleted],
            [.. protectedFiles],
            [.. untracked],
            [.. conflicted],
            hidden,
            snapshot.Branch,
            snapshot.Head);
    }
}
