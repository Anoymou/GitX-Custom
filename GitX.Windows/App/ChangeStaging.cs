using GitX.Client;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private readonly StageQueue stageQueue = new();
    private Task<string?>? stageTask;
    private volatile bool writingIndex;
    private string? stageError;

    private bool CanStageChange(Change change) => repo != null && !change.Conflict && stageQueue.CanToggle(change)
        && (change.Staged || !ActiveProject.IsProtected(change));

    private bool CanStartStage(Change change) => !busy && !stageQueue.IsPending(change.Path) && CanStageChange(change);

    private void QueueStage(Change change, bool target)
    {
        if (busy || repo == null || snapshot == null || lifetime.IsCancellationRequested
            || !CanStageChange(change) || !snapshot.Changes.Contains(change))
        {
            changeRows.GetValueOrDefault(change)?.Invoke(change);
            return;
        }
        stageQueue.Set(change, target);
        // Sync both halves immediately, including a cancellation that leaves no batch.
        foreach (var (row, bind) in changeRows)
            if (row.Path == change.Path) bind(row);
        if (stageTask != null || !stageQueue.IsPending(change.Path))
        {
            if (selectedChange?.Path == change.Path) StageButton.IsEnabled = CanStartStage(selectedChange);
            return;
        }
        InterruptWorkspaceRefresh();
        stageTask = DrainStages(repo);
        UpdateActions();
    }

    // The result belongs to this drain only. A batch awaiting it must not replay a
    // failed or unverifiable write, but a subsequent user retry can use the new snapshot.
    private async Task<string?> DrainStages(Repository owner)
    {
        var token = lifetime.Token;
        string? error = null;
        string? unverified = null;
        bool attempted = false;
        try
        {
            // Give rapid clicks a chance to coalesce without blocking the list or its preview.
            await Task.Delay(50, token);
            while (repo == owner && snapshot != null && stageQueue.TakeBatch(snapshot.Changes) is { Length: > 0 } batch)
            {
                attempted = true;
                foreach (var row in batch)
                    if (!stageQueue.CanToggle(row)) changeRows.GetValueOrDefault(row)?.Invoke(row);
                try
                {
                    writingIndex = true;
                    await stageQueue.WriteBatch(owner, batch, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested) { error ??= ex.Message; }
                finally { writingIndex = false; }

                // Even a failed command may have written some paths. Always reconcile with Git.
                var actual = await owner.Status(token);
                token.ThrowIfCancellationRequested();
                if (repo != owner || snapshot == null) return null;
                bool sameHead = snapshot.Head == actual.Head && snapshot.Branch == actual.Branch;
                bool reversing = batch.Any(c => stageQueue.IsChecked(c) == c.Staged);
                if (stageQueue.Complete(batch, actual.Changes, sameHead) is { } skipped)
                {
                    unverified ??= skipped;
                    if (reversing)
                        error ??= T($"无法确认 {skipped} 的暂存内容，已跳过反向操作，请核对。",
                            $"Skipped reversing the change to {skipped}. Verify its staged content before committing.");
                }
                ApplyStageStatus(snapshot, actual, batch);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (repo != owner || token.IsCancellationRequested) return null;
            stageQueue.Clear();
            foreach (var (change, bind) in changeRows) bind(change);
            error = ex.Message;
            QueueRefresh();
        }
        finally
        {
            stageQueue.Clear();
            stageTask = null;
            if (!token.IsCancellationRequested)
            {
                if (repo == owner && (attempted || error != null))
                {
                    if (error != null) Notice.Text = error;
                    else if (stageError != null && Notice.Text == stageError) Notice.Text = workspaceSummary ?? "";
                    stageError = error;
                }
                UpdateActions();
                ResumeManualRefresh();
            }
        }
        return error ?? (unverified == null ? null : T($"无法确认 {unverified} 的暂存内容，已跳过批量操作，请核对。",
            $"Skipped the bulk operation. Verify the staged content of {unverified}."));
    }

    private void ApplyStageStatus(Snapshot previous, Snapshot actual, Change[] batch)
    {
        snapshot = actual;
        if (previous.Head != actual.Head || previous.Branch != actual.Branch
            || CountChangedFiles(previous) != CountChangedFiles(actual)
            || previous.Changes.Count(c => c.Conflict) != actual.Changes.Count(c => c.Conflict))
            _ = RefreshWorkspace();

        if (topMode != "workspace" || workspaceTab != "changes") return;
        var selected = selectedChange;
        if (!UpdateStageRows(previous, actual)) RenderChangesList();
        else
        {
            // Failed writes leave the snapshot unchanged, but both controls need to be restored.
            var paths = batch.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var (row, bind) in changeRows)
                if (paths.Contains(row.Path)) bind(row);
        }
        if (selected != selectedChange)
            ShowSelection(refreshing: selected != null && selected.Path == selectedChange?.Path);
        else UpdateActions();
    }

    private bool UpdateStageRows(Snapshot previous, Snapshot actual)
    {
        // A partial stage can merge two rows. A rename can change the group or filter.
        // Only patch rows in place when their membership and labels are stable.
        if (previous.Changes.Count != actual.Changes.Count) return false;
        var added = actual.Changes.ToHashSet();
        var removed = previous.Changes.Where(c => !added.Remove(c)).ToArray();
        if (removed.Length == 0) return true;
        if (changesViewMode == "staging" || removed.DistinctBy(c => c.Path).Count() != removed.Length) return false;
        var replacements = new Dictionary<string, Change>(StringComparer.Ordinal);
        foreach (var next in added)
            if (!replacements.TryAdd(next.Path, next)) return false;
        foreach (var old in removed)
        {
            if (!replacements.TryGetValue(old.Path, out var next) || !changeRows.ContainsKey(old)
                || next.Original != old.Original || next.Conflict != old.Conflict) return false;
        }
        foreach (var old in removed)
        {
            var next = replacements[old.Path];
            var bind = changeRows[old];
            changeRows.Remove(old);
            changeRows[next] = bind;
            if (selectedChange == old) selectedChange = next;
            bind(next);
        }
        return true;
    }
}
