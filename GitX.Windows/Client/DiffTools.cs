using System.Globalization;
using System.Text;

namespace GitX.Client;

public enum LinePatchAction
{
    Stage,
    Unstage,
    Discard
}

public sealed record SideBySideDiffRow(
    DiffLine? Left,
    DiffLine? Right,
    int? LeftIndex,
    int? RightIndex)
{
    public bool IsHeader =>
        (Left?.Kind is "file" or "hunk" or "truncated")
        || (Right?.Kind is "file" or "hunk" or "truncated");

    public bool IsChangeRow =>
        Left?.Kind == "deletion" || Right?.Kind == "addition";

    public IEnumerable<int> SelectableChangeIndices()
    {
        if (Left?.Kind == "deletion" && LeftIndex.HasValue) yield return LeftIndex.Value;
        if (Right?.Kind == "addition" && RightIndex.HasValue) yield return RightIndex.Value;
    }
}

public static class DiffTools
{
    public static string LineKey(DiffLine line) =>
        $"{line.Kind}:{line.Old?.ToString(CultureInfo.InvariantCulture) ?? ""}:{line.New?.ToString(CultureInfo.InvariantCulture) ?? ""}";

    public static bool IsChangeLine(DiffLine line) =>
        line.Kind is "addition" or "deletion";

    public static SideBySideDiffRow[] BuildSideBySide(DiffLine[] lines)
    {
        var rows = new List<SideBySideDiffRow>(lines.Length);
        int i = 0;
        string? lastKind = null;

        while (i < lines.Length)
        {
            var line = lines[i];
            switch (line.Kind)
            {
                case "file":
                case "hunk":
                case "truncated":
                    rows.Add(new(line, line, i, i));
                    lastKind = null;
                    i++;
                    break;

                case "context":
                    rows.Add(new(line, line, i, i));
                    lastKind = "context";
                    i++;
                    break;

                case "deletion":
                {
                    var deletions = new List<(DiffLine Line, int Index)>();
                    while (i < lines.Length && lines[i].Kind == "deletion")
                    {
                        deletions.Add((lines[i], i));
                        i++;
                    }
                    (DiffLine Line, int Index)? delMeta = null;
                    if (i < lines.Length && lines[i].Kind == "meta")
                    {
                        delMeta = (lines[i], i);
                        i++;
                    }

                    var additions = new List<(DiffLine Line, int Index)>();
                    while (i < lines.Length && lines[i].Kind == "addition")
                    {
                        additions.Add((lines[i], i));
                        i++;
                    }
                    (DiffLine Line, int Index)? addMeta = null;
                    if (i < lines.Length && lines[i].Kind == "meta")
                    {
                        addMeta = (lines[i], i);
                        i++;
                    }

                    int pairCount = Math.Max(deletions.Count, additions.Count);
                    for (int k = 0; k < pairCount; k++)
                    {
                        var left = k < deletions.Count ? deletions[k] : ((DiffLine Line, int Index)?)null;
                        var right = k < additions.Count ? additions[k] : ((DiffLine Line, int Index)?)null;
                        rows.Add(new(left?.Line, right?.Line, left?.Index, right?.Index));
                    }
                    if (delMeta != null || addMeta != null)
                        rows.Add(new(delMeta?.Line, addMeta?.Line, delMeta?.Index, addMeta?.Index));
                    lastKind = additions.Count == 0 ? "deletion" : "addition";
                    break;
                }

                case "addition":
                    rows.Add(new(null, line, null, i));
                    lastKind = "addition";
                    i++;
                    break;

                case "meta":
                    if (lastKind == "deletion") rows.Add(new(line, null, i, null));
                    else if (lastKind == "addition") rows.Add(new(null, line, null, i));
                    else rows.Add(new(line, line, i, i));
                    i++;
                    break;

                default:
                    rows.Add(new(line, line, i, i));
                    i++;
                    break;
            }
        }
        return rows.ToArray();
    }

    public static string? BuildLinesPatch(string rawDiff, IReadOnlySet<int> selectedLineIndices, LinePatchAction action)
    {
        if (string.IsNullOrEmpty(rawDiff) || selectedLineIndices.Count == 0) return null;
        // Match exact zero-based index across non-header body lines.
        return BuildLinesPatchInternal(rawDiff, (lineIdx, _) => selectedLineIndices.Contains(lineIdx), action);
    }

    public static string? BuildLinesPatchByKeys(string rawDiff, IReadOnlySet<string> selectedLineKeys, LinePatchAction action)
    {
        if (string.IsNullOrEmpty(rawDiff) || selectedLineKeys.Count == 0) return null;
        return BuildLinesPatchInternal(rawDiff, (_, key) => selectedLineKeys.Contains(key), action);
    }

    private static string? BuildLinesPatchInternal(
        string rawDiff,
        Func<int, string, bool> isSelected,
        LinePatchAction action)
    {
        var rawLines = SplitLines(rawDiff);
        var headerLines = new List<string>();
        var hunks = new List<(int OldStart, int OldCount, int NewStart, int NewCount, List<(char Prefix, string Content, int BodyIndex, int? OldNum, int? NewNum)> Lines)>();

        bool inHunk = false;
        int curOldStart = 0, curOldCount = 0, curNewStart = 0, curNewCount = 0;
        int oldCursor = 0, newCursor = 0;
        List<(char Prefix, string Content, int BodyIndex, int? OldNum, int? NewNum)>? curLines = null;
        int bodyIndex = 0;

        foreach (var raw in rawLines)
        {
            if (raw.StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (TryParseHunkHeader(raw, out int os, out int oc, out int ns, out int nc))
                {
                    curOldStart = os;
                    curOldCount = oc;
                    curNewStart = ns;
                    curNewCount = nc;
                    oldCursor = os;
                    newCursor = ns;
                    curLines = [];
                    hunks.Add((curOldStart, curOldCount, curNewStart, curNewCount, curLines));
                    inHunk = true;
                }
                continue;
            }
            if (!inHunk)
            {
                if (raw.StartsWith("diff --git ", StringComparison.Ordinal)
                    || raw.StartsWith("--- ", StringComparison.Ordinal)
                    || raw.StartsWith("+++ ", StringComparison.Ordinal)
                    || raw.StartsWith("old mode ", StringComparison.Ordinal)
                    || raw.StartsWith("new mode ", StringComparison.Ordinal)
                    || raw.StartsWith("rename from ", StringComparison.Ordinal)
                    || raw.StartsWith("rename to ", StringComparison.Ordinal)
                    || raw.StartsWith("similarity index ", StringComparison.Ordinal))
                {
                    headerLines.Add(raw);
                }
                continue;
            }
            if (curLines == null) continue;
            if (raw.StartsWith('+'))
            {
                curLines.Add(('+', raw[1..], bodyIndex++, null, newCursor++));
            }
            else if (raw.StartsWith('-'))
            {
                curLines.Add(('-', raw[1..], bodyIndex++, oldCursor++, null));
            }
            else if (raw.StartsWith(' '))
            {
                curLines.Add((' ', raw[1..], bodyIndex++, oldCursor++, newCursor++));
            }
            else if (raw.StartsWith('\\'))
            {
                curLines.Add(('\\', raw, bodyIndex++, null, null));
            }
        }

        if (headerLines.Count == 0 || hunks.Count == 0) return null;

        bool isReverse = action is LinePatchAction.Unstage or LinePatchAction.Discard;
        var outHunks = new List<string>();
        int runningDelta = 0;

        foreach (var hunk in hunks)
        {
            bool anySelected = hunk.Lines.Any(l =>
            {
                if (l.Prefix is not ('+' or '-')) return false;
                var kind = l.Prefix == '+' ? "addition" : "deletion";
                var key = $"{kind}:{l.OldNum?.ToString(CultureInfo.InvariantCulture) ?? ""}:{l.NewNum?.ToString(CultureInfo.InvariantCulture) ?? ""}";
                return isSelected(l.BodyIndex, key);
            });
            if (!anySelected) continue;

            var body = new List<string>();
            int oldCount = 0;
            int newCount = 0;
            bool lastEmitted = false;

            foreach (var l in hunk.Lines)
            {
                var kind = l.Prefix switch
                {
                    '+' => "addition",
                    '-' => "deletion",
                    '\\' => "meta",
                    _ => "context"
                };
                var key = $"{kind}:{l.OldNum?.ToString(CultureInfo.InvariantCulture) ?? ""}:{l.NewNum?.ToString(CultureInfo.InvariantCulture) ?? ""}";
                bool selected = isSelected(l.BodyIndex, key);

                switch (l.Prefix)
                {
                    case ' ':
                        body.Add(" " + l.Content);
                        oldCount++;
                        newCount++;
                        lastEmitted = true;
                        break;

                    case '-':
                        if (isReverse)
                        {
                            if (selected)
                            {
                                body.Add("-" + l.Content);
                                oldCount++;
                                lastEmitted = true;
                            }
                            else
                            {
                                lastEmitted = false;
                            }
                        }
                        else
                        {
                            if (selected)
                            {
                                body.Add("-" + l.Content);
                                oldCount++;
                            }
                            else
                            {
                                body.Add(" " + l.Content);
                                oldCount++;
                                newCount++;
                            }
                            lastEmitted = true;
                        }
                        break;

                    case '+':
                        if (isReverse)
                        {
                            if (selected)
                            {
                                body.Add("+" + l.Content);
                                newCount++;
                            }
                            else
                            {
                                body.Add(" " + l.Content);
                                oldCount++;
                                newCount++;
                            }
                            lastEmitted = true;
                        }
                        else
                        {
                            if (selected)
                            {
                                body.Add("+" + l.Content);
                                newCount++;
                                lastEmitted = true;
                            }
                            else
                            {
                                lastEmitted = false;
                            }
                        }
                        break;

                    case '\\':
                        if (lastEmitted) body.Add(l.Content);
                        break;
                }
            }

            if (body.Count == 0) continue;

            int oldStart, newStart;
            if (isReverse)
            {
                newStart = hunk.NewStart;
                oldStart = (newCount == 0 && oldCount > 0)
                    ? (hunk.NewStart == 0 ? 1 : hunk.NewStart + 1 + runningDelta)
                    : hunk.NewStart + runningDelta;
                runningDelta += oldCount - newCount;
            }
            else
            {
                oldStart = hunk.OldStart;
                newStart = (oldCount == 0 && newCount > 0)
                    ? (hunk.OldStart == 0 ? 1 : hunk.OldStart + 1 + runningDelta)
                    : hunk.OldStart + runningDelta;
                runningDelta += newCount - oldCount;
            }

            outHunks.Add($"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@");
            outHunks.AddRange(body);
        }

        if (outHunks.Count == 0) return null;

        var sb = new StringBuilder();
        foreach (var h in headerLines) sb.Append(h).Append('\n');
        foreach (var l in outHunks) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private static string[] SplitLines(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
            return lines[..^1];
        return lines;
    }

    private static bool TryParseHunkHeader(string header, out int oldStart, out int oldCount, out int newStart, out int newCount)
    {
        oldStart = oldCount = newStart = newCount = 0;
        var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !parts[1].StartsWith('-') || !parts[2].StartsWith('+')) return false;
        var oldNums = parts[1][1..].Split(',');
        var newNums = parts[2][1..].Split(',');
        if (!int.TryParse(oldNums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldStart)) return false;
        if (!int.TryParse(newNums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out newStart)) return false;
        oldCount = oldNums.Length > 1 && int.TryParse(oldNums[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var oc) ? oc : 1;
        newCount = newNums.Length > 1 && int.TryParse(newNums[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var nc) ? nc : 1;
        return true;
    }
}

public sealed partial class Repository
{
    public async Task ApplySelectedLinesAsync(
        Change change,
        IReadOnlySet<string> selectedLineKeys,
        bool discard,
        CancellationToken token = default)
    {
        if (change.Conflict || change.Code == '?' || selectedLineKeys.Count == 0) return;
        if (discard && change.Staged)
            throw new InvalidOperationException("已暂存文件请先取消暂存。 / Unstage staged changes before discarding.");

        var args = new List<string> { "diff", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/" };
        if (change.Staged) args.Add("--cached");
        args.Add("--");
        args.Add(change.Path);
        if (!string.IsNullOrEmpty(change.Original) && change.Original != change.Path)
            args.Add(change.Original);

        var rawDiff = await Git(args.ToArray(), token, limit: 4_000_000).ConfigureAwait(false);
        var action = discard
            ? LinePatchAction.Discard
            : change.Staged ? LinePatchAction.Unstage : LinePatchAction.Stage;
        var patch = DiffTools.BuildLinesPatchByKeys(rawDiff, selectedLineKeys, action);
        if (string.IsNullOrEmpty(patch)) return;

        var applyArgs = new List<string> { "apply", "--unidiff-zero", "--whitespace=nowarn" };
        if (!discard) applyArgs.Add("--cached");
        if (discard || change.Staged) applyArgs.Add("--reverse");
        applyArgs.Add("-");
        await Git(applyArgs.ToArray(), token, input: patch).ConfigureAwait(false);
    }
}
