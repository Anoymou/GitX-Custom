using System.Globalization;

namespace GitX.Client;

public sealed record ReflogEntry(
    string Hash,
    string ShortHash,
    string Selector,
    int Index,
    string ActionKind,
    string ActionTitle,
    string Message,
    string Subject,
    string Author,
    long ActionTimestamp,
    string[] Refs)
{
    public string DetailText
    {
        get
        {
            int idx = Message.IndexOf(':');
            if (idx >= 0 && idx + 1 < Message.Length)
            {
                var rest = Message[(idx + 1)..].Trim();
                if (rest.Length > 0) return rest;
            }
            return Subject.Length > 0 ? Subject : Message;
        }
    }
}

public sealed partial class Repository
{
    public static string ClassifyReflogAction(string message)
    {
        var lower = message.Trim().ToLowerInvariant();
        if (lower.StartsWith("commit (amend)", StringComparison.Ordinal)) return "amend";
        if (lower.StartsWith("commit", StringComparison.Ordinal)) return "commit";
        if (lower.StartsWith("reset", StringComparison.Ordinal)) return "reset";
        if (lower.StartsWith("checkout", StringComparison.Ordinal)) return "checkout";
        if (lower.StartsWith("rebase", StringComparison.Ordinal)) return "rebase";
        if (lower.StartsWith("merge", StringComparison.Ordinal)) return "merge";
        if (lower.StartsWith("cherry-pick", StringComparison.Ordinal)) return "cherryPick";
        if (lower.StartsWith("pull", StringComparison.Ordinal)) return "pull";
        if (lower.StartsWith("branch", StringComparison.Ordinal)) return "branch";
        return "other";
    }

    public static ReflogEntry[] ParseReflog(string raw, string refName, int baseIndex = 0)
    {
        if (string.IsNullOrEmpty(raw)) return [];
        var list = new List<ReflogEntry>();
        var records = raw.Split('\u001e', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < records.Length; i++)
        {
            var clean = records[i].Trim('\r', '\n');
            var fields = clean.Split('\u001f', 8);
            if (fields.Length < 7 || fields[0].Length == 0) continue;

            var hash = fields[0];
            var shortHash = fields[1];
            var rawSelector = fields[2];
            var message = fields[3].Trim();
            var subject = fields[4];
            var author = fields[5];
            long.TryParse(fields[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var commitTs);
            var refs = fields.Length > 7
                ? fields[7].Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(r => r.Trim()).Where(r => r.Length > 0).ToArray()
                : [];

            long actionTs = ExtractReflogTimestamp(rawSelector) ?? commitTs;
            int idx = baseIndex + i;
            var selector = $"{refName}@{{{idx}}}";
            var actionKind = ClassifyReflogAction(message);
            int colon = message.IndexOf(':');
            var actionTitle = colon >= 0 ? message[..colon].Trim() : message;

            list.Add(new(hash, shortHash, selector, idx, actionKind, actionTitle, message, subject, author, actionTs, refs));
        }
        return list.ToArray();
    }

    private static long? ExtractReflogTimestamp(string selector)
    {
        int open = selector.LastIndexOf('{');
        int close = selector.LastIndexOf('}');
        if (open < 0 || close <= open) return null;
        var inner = selector[(open + 1)..close].Trim();
        return long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts) ? ts : null;
    }

    public async Task<ReflogEntry[]> ReflogAsync(string refName = "HEAD", int limit = 200, int skip = 0,
        CancellationToken token = default)
    {
        ValidateRevision(refName);
        var (exit, stdout, _) = await Commands.RunWithResult(git, Root, [
            "--no-pager", "-c", "core.quotePath=false", "-c", "i18n.logOutputEncoding=UTF-8",
            "reflog", "show", refName,
            "-n", Math.Max(1, limit).ToString(CultureInfo.InvariantCulture),
            $"--skip={Math.Max(0, skip)}",
            "--date=unix",
            "--decorate=full",
            "--format=%H%x1f%h%x1f%gd%x1f%gs%x1f%s%x1f%an%x1f%ct%x1f%D%x1e"
        ], token).ConfigureAwait(false);
        if (exit != 0) return [];
        return ParseReflog(stdout, refName, skip);
    }

    public async Task RecoverCommitAsBranchAsync(string branchName, string commitHash, bool checkout = true,
        CancellationToken token = default)
    {
        var trimmed = branchName.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('-') || trimmed.Contains(' '))
            throw new ArgumentException("无效的恢复分支名称。 / Invalid recovery branch name.");
        ValidateRevision(commitHash);
        await Git(["check-ref-format", "--branch", trimmed], token).ConfigureAwait(false);
        if (checkout)
            await Git(["checkout", "-b", trimmed, commitHash], token).ConfigureAwait(false);
        else
            await Git(["branch", "--", trimmed, commitHash], token).ConfigureAwait(false);
    }
}
