using GitX.Client;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private readonly StageQueue stageQueue = new();
    private Task? stageTask;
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

    private async Task DrainStages(Repository owner)
    {
        var token = lifetime.Token;
        string? error = null;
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
                    foreach (var group in batch.GroupBy(c => !c.Staged))
                        await owner.StageBatch(group, group.Key, token, requireCurrent: true);
                }
                catch (Exception ex) when (!token.IsCancellationRequested) { error ??= ex.Message; }
                finally { writingIndex = false; }

                // Even a failed command may have written some paths. Always reconcile with Git.
                var actual = await owner.Status(token);
                token.ThrowIfCancellationRequested();
                if (repo != owner || snapshot == null) return;
                stageQueue.Complete(batch, actual.Changes);
                ApplyStageStatus(snapshot, actual, batch);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (repo != owner || token.IsCancellationRequested) return;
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
