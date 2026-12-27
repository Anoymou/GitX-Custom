using System.Text;

namespace GitX.Client;

public enum RebaseAction
{
    Pick,
    Reword,
    Edit,
    Squash,
    Fixup,
    Drop
}

public enum RebaseOutcome
{
    Completed,
    PausedForConflict,
    PausedForEdit
}

public sealed record RebaseCommit(string Hash, string ShortHash, string Author, long Timestamp, string Subject, string Body)
{
    public string FullMessage
    {
        get
        {
            var body = Body.Trim();
            return body.Length == 0 ? Subject : $"{Subject}\n\n{body}";
        }
    }
}

public sealed class RebaseEntry
{
    public RebaseCommit Commit { get; }
    public RebaseAction Action { get; set; } = RebaseAction.Pick;
    public string? CustomMessage { get; set; }

    public RebaseEntry(RebaseCommit commit, RebaseAction action = RebaseAction.Pick, string? customMessage = null)
    {
        Commit = commit;
        Action = action;
        CustomMessage = customMessage;
    }

    public string EffectiveMessage
    {
        get
        {
            var trimmed = CustomMessage?.Trim() ?? "";
            return trimmed.Length == 0 ? Commit.FullMessage : trimmed;
        }
    }

    public static bool MeldsIntoPrevious(RebaseAction action) => action is RebaseAction.Squash or RebaseAction.Fixup;
}

public sealed record RebaseSnapshot(string Head, string HeadRef, string? BaseRef, string? BaseCommit);

public sealed record RebasePlan(RebaseSnapshot Snapshot, IReadOnlyList<RebaseEntry> Entries, bool AutoStash);

public sealed record RebaseScript(string TodoContent, List<(string Path, string Content)> MessageFiles);

public sealed partial class Repository
{
    public async Task<RebaseOutcome> RebaseOntoAsync(string targetRef, bool autoStash = false,
        CancellationToken token = default)
    {
        ValidateRevision(targetRef);
        var args = new List<string> { "--no-pager", "-c", "core.quotePath=false", "-c", "core.editor=true", "rebase" };
        if (autoStash) args.Add("--autostash");
        args.Add(targetRef);

        var (exit, _, stderr) = await Commands.RunWithResult(git, Root, args, token,
            extraEnv: new Dictionary<string, string> { ["GIT_EDITOR"] = "true", ["EDITOR"] = "true" })
            .ConfigureAwait(false);

        if (await Operation(token).ConfigureAwait(false) == "rebase")
        {
            var status = await Status(token).ConfigureAwait(false);
            return status.Changes.Any(c => c.Conflict)
                ? RebaseOutcome.PausedForConflict
                : RebaseOutcome.PausedForEdit;
        }
        if (exit == 0) return RebaseOutcome.Completed;
        throw new IOException(string.IsNullOrWhiteSpace(stderr) ? $"git rebase ({exit})" : stderr.Trim());
    }

    private const string StaleRebasePlan =
        "分支、HEAD 或变基基准已变化。请重新打开交互式变基并核对提交。 / " +
        "The branch, HEAD or rebase base changed. Reopen interactive rebase and review the commits.";

    private async Task<RebaseSnapshot> ReadRebaseSnapshot(string? baseRef, CancellationToken token)
    {
        // Detached HEAD reports "HEAD" instead of a full branch ref.
        var head = (await Git(["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"], token))
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (head.Length != 2) throw new InvalidOperationException(StaleRebasePlan);
        string? baseCommit = null;
        if (baseRef != null)
        {
            ValidateRevision(baseRef);
            baseCommit = (await Git(["rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}"],
                token, allowDifference: true)).TrimEnd();
            if (baseCommit.Length == 0) throw new InvalidOperationException(StaleRebasePlan);
        }
        return new(head[0], head[1], baseRef, baseCommit);
    }

    public async Task<(RebaseSnapshot Snapshot, RebaseCommit[] Commits)> InteractiveRebaseCommitsAsync(
        string baseRef, bool isRoot = false, CancellationToken token = default)
    {
        var snapshot = await ReadRebaseSnapshot(isRoot ? null : baseRef, token).ConfigureAwait(false);
        var args = new List<string>
        {
            "log", "--reverse", "--no-merges",
            "--format=%H%x1f%h%x1f%an%x1f%at%x1f%s%x1f%b%x1e"
        };
        if (isRoot)
        {
            args.Add(snapshot.Head);
        }
        else
        {
            args.Add("--right-only");
            args.Add("--cherry-pick");
            args.Add($"{snapshot.BaseCommit}...{snapshot.Head}");
        }

        var raw = await Git(args.ToArray(), token).ConfigureAwait(false);
        var list = new List<RebaseCommit>();
        foreach (var record in raw.Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
        {
            var clean = record.Trim('\r', '\n');
            var fields = clean.Split('\u001f', 6);
            if (fields.Length < 5 || fields[0].Length == 0) continue;
            long.TryParse(fields[3], out var ts);
            var body = fields.Length > 5 ? fields[5].Trim() : "";
            list.Add(new(fields[0], fields[1], fields[2], ts, fields[4], body));
        }
        return (snapshot, list.ToArray());
    }

    public static string? ValidateRebaseEntries(IReadOnlyList<RebaseEntry> entries)
    {
        if (entries.Count == 0)
            return "没有可供交互式变基的提交。 / No commits to rebase.";

        var firstActive = entries.FirstOrDefault(e => e.Action != RebaseAction.Drop);
        if (firstActive == null)
            return "请至少保留一条提交（不能全部设为 Drop）。 / Keep at least one commit.";

        if (RebaseEntry.MeldsIntoPrevious(firstActive.Action))
            return $"第一条保留提交（{firstActive.Commit.ShortHash}）不能设置为 Squash 或 Fixup。";

        foreach (var e in entries)
        {
            if (e.Action == RebaseAction.Reword)
            {
                var msg = (e.CustomMessage ?? e.Commit.FullMessage).Trim();
                if (msg.Length == 0)
                    return $"提交 {e.Commit.ShortHash} 的 Reword 提交信息不能为空。";
            }
        }
        return null;
    }

    public static string PosixSingleQuoted(string value) =>
        "'" + value.Replace("'", "'\\''") + "'";

    private static string SanitizeTodoSubject(string subject) =>
        subject.Replace('\r', ' ').Replace('\n', ' ').Trim();

    public static RebaseScript BuildRebaseScript(IReadOnlyList<RebaseEntry> entries, string tempDirectory)
    {
        var leadingDrops = new List<RebaseEntry>();
        var groups = new List<(RebaseEntry Lead, List<RebaseEntry> Followers)>();

        foreach (var entry in entries)
        {
            if (entry.Action is RebaseAction.Pick or RebaseAction.Reword or RebaseAction.Edit)
            {
                groups.Add((entry, []));
            }
            else if (groups.Count == 0)
            {
                leadingDrops.Add(entry);
            }
            else
            {
                groups[^1].Followers.Add(entry);
            }
        }

        var todoLines = new List<string>();
        var msgFiles = new List<(string Path, string Content)>();

        foreach (var drop in leadingDrops)
            todoLines.Add($"drop {drop.Commit.Hash} {SanitizeTodoSubject(drop.Commit.Subject)}");

        for (int g = 0; g < groups.Count; g++)
        {
            var (lead, followers) = groups[g];
            var leadSub = SanitizeTodoSubject(lead.Commit.Subject);
            var melds = followers.Where(f => RebaseEntry.MeldsIntoPrevious(f.Action)).ToList();

            bool leadCustom = lead.Action == RebaseAction.Reword
                && (lead.CustomMessage != null || lead.EffectiveMessage != lead.Commit.FullMessage);
            var squashCustoms = melds
                .Where(m => m.Action == RebaseAction.Squash && !string.IsNullOrWhiteSpace(m.CustomMessage))
                .ToList();
            bool needsAmend = leadCustom || squashCustoms.Count > 0;

            var leadCmd = lead.Action == RebaseAction.Edit ? "edit" : "pick";
            if (!needsAmend)
            {
                todoLines.Add($"{leadCmd} {lead.Commit.Hash} {leadSub}");
                foreach (var f in followers)
                {
                    var cmd = f.Action.ToString().ToLowerInvariant();
                    todoLines.Add($"{cmd} {f.Commit.Hash} {SanitizeTodoSubject(f.Commit.Subject)}");
                }
            }
            else
            {
                string finalMsg;
                if (squashCustoms.Count > 0)
                {
                    finalMsg = squashCustoms[^1].CustomMessage!.Trim();
                }
                else
                {
                    var parts = new List<string> { lead.EffectiveMessage };
                    foreach (var m in melds.Where(x => x.Action == RebaseAction.Squash))
                    {
                        var mt = m.Commit.FullMessage.Trim();
                        if (mt.Length > 0) parts.Add(mt);
                    }
                    finalMsg = string.Join("\n\n", parts);
                }

                var msgPath = Path.Combine(tempDirectory, $"msg-{g}.txt").Replace('\\', '/');
                msgFiles.Add((msgPath, finalMsg + "\n"));

                todoLines.Add($"{leadCmd} {lead.Commit.Hash} {leadSub}");
                foreach (var f in followers)
                {
                    var cmd = RebaseEntry.MeldsIntoPrevious(f.Action) ? "fixup" : "drop";
                    todoLines.Add($"{cmd} {f.Commit.Hash} {SanitizeTodoSubject(f.Commit.Subject)}");
                }
                todoLines.Add($"exec git commit --amend -F {PosixSingleQuoted(msgPath)}");
            }
        }

        return new(string.Join("\n", todoLines) + "\n", msgFiles);
    }

    public async Task<RebaseOutcome> RunInteractiveRebaseAsync(RebasePlan plan, CancellationToken token = default)
    {
        var err = ValidateRebaseEntries(plan.Entries);
        if (err != null) throw new InvalidOperationException(err);

        var snapshot = plan.Snapshot;
        if (await ReadRebaseSnapshot(snapshot.BaseRef, token).ConfigureAwait(false) != snapshot)
            throw new InvalidOperationException(StaleRebasePlan);

        var tempDir = Path.Combine(Path.GetTempPath(), "gitx-irebase-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var script = BuildRebaseScript(plan.Entries, tempDir);
        var todoPath = Path.Combine(tempDir, "todo.txt");
        var utf8NoBom = new UTF8Encoding(false);
        await File.WriteAllTextAsync(todoPath, script.TodoContent, utf8NoBom, token).ConfigureAwait(false);
        foreach (var (path, content) in script.MessageFiles)
            await File.WriteAllTextAsync(path, content, utf8NoBom, token).ConfigureAwait(false);

        var posixTodo = todoPath.Replace('\\', '/');
        // Check again inside Git in case a hook or another process moved refs.
        var editorPath = Path.Combine(tempDir, "seq-editor.sh").Replace('\\', '/');
        var checks = new List<string>
        {
            $"test \"$(git rev-parse HEAD)\" = {PosixSingleQuoted(snapshot.Head)}",
            $"test \"$(git rev-parse --symbolic-full-name HEAD)\" = {PosixSingleQuoted(snapshot.HeadRef)}"
        };
        if (snapshot.BaseRef != null && snapshot.BaseCommit != null)
        {
            var revision = PosixSingleQuoted(snapshot.BaseRef + "^{commit}");
            checks.Add($"test \"$(git rev-parse --verify --quiet --end-of-options {revision})\" = {PosixSingleQuoted(snapshot.BaseCommit)}");
        }
        var editor = string.Join(" &&\n", checks) + " ||\n" +
            $"{{ echo {PosixSingleQuoted(StaleRebasePlan)} >&2; exit 1; }}\n" +
            $"cp {PosixSingleQuoted(posixTodo)} \"$1\"\n";
        await File.WriteAllTextAsync(editorPath, editor, utf8NoBom, token).ConfigureAwait(false);
        var seqEditorCmd = $"sh {PosixSingleQuoted(editorPath)}";
        var args = new List<string>
        {
            "--no-pager",
            "-c", "core.quotePath=false",
            "-c", "rebase.missingCommitsCheck=error",
            "-c", "core.editor=true",
            "rebase", "-i"
        };
        if (plan.AutoStash) args.Add("--autostash");
        args.Add(snapshot.BaseCommit ?? "--root");

        var (exit, _, stderr) = await Commands.RunWithResult(git, Root, args, token,
            extraEnv: new Dictionary<string, string>
            {
                ["GIT_SEQUENCE_EDITOR"] = seqEditorCmd,
                ["GIT_EDITOR"] = "true",
                ["EDITOR"] = "true"
            }).ConfigureAwait(false);

        if (await Operation(token).ConfigureAwait(false) == "rebase")
        {
            // Keep tempDir alive while paused so subsequent `exec git commit --amend -F ...` works on --continue.
            var status = await Status(token).ConfigureAwait(false);
            return status.Changes.Any(c => c.Conflict)
                ? RebaseOutcome.PausedForConflict
                : RebaseOutcome.PausedForEdit;
        }

        try { Directory.Delete(tempDir, recursive: true); } catch { }

        if (exit == 0) return RebaseOutcome.Completed;
        throw new IOException(string.IsNullOrWhiteSpace(stderr) ? $"git rebase -i ({exit})" : stderr.Trim());
    }
}
