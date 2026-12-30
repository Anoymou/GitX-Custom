using System.Globalization;

namespace GitX.Client;

/// <summary>
/// Pure C# in-process implementation of GitX's unified diff parser and topological commit graph
/// layout (ported directly from GitX.Bridge / DiffParser.swift / CommitGraphLayout.swift).
/// Eliminates the external GitXBridge.exe process spawn and the ~100 MB Swift Windows runtime.
/// </summary>
public static class GitParsers
{
    public static DiffLine[] ParseDiff(string raw, int maxLines = 6000)
    {
        if (string.IsNullOrEmpty(raw)) return [];

        string text = raw.Replace("\r\n", "\n", StringComparison.Ordinal);
        string[] rawLines = text.Split('\n');

        var rows = new List<DiffLine>();

        string? currentOldPath = null;
        string? currentNewPath = null;
        bool currentIsTruncated = false;
        var currentHunks = new List<(string Header, List<DiffLine> Lines)>();
        var currentRawLines = new List<string>();

        string? hunkHeader = null;
        int oldCursor = 0;
        int newCursor = 0;
        var hunkLines = new List<DiffLine>();
        int totalParsedLines = 0;

        void FlushHunk()
        {
            if (hunkHeader == null) return;
            currentHunks.Add((hunkHeader, [.. hunkLines]));
            hunkHeader = null;
            hunkLines.Clear();
        }

        void FlushFile()
        {
            FlushHunk();
            string? resolvedPath = currentNewPath ?? currentOldPath;
            if (resolvedPath != null)
            {
                rows.Add(new DiffLine("file", resolvedPath, null, null));
                if (currentIsTruncated)
                    rows.Add(new DiffLine("truncated", "…", null, null));

                if (currentHunks.Count == 0)
                {
                    foreach (var rawLine in currentRawLines)
                    {
                        if (rawLine.Length > 0)
                            rows.Add(new DiffLine("meta", rawLine, null, null));
                    }
                }
                else
                {
                    foreach (var (header, lines) in currentHunks)
                    {
                        rows.Add(new DiffLine("hunk", header, null, null));
                        rows.AddRange(lines);
                    }
                }
            }

            currentOldPath = null;
            currentNewPath = null;
            currentIsTruncated = false;
            currentHunks.Clear();
            currentRawLines.Clear();
        }

        for (int idx = 0; idx < rawLines.Length; idx++)
        {
            string line = rawLines[idx];
            if (idx == rawLines.Length - 1 && line.Length == 0)
                continue;

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                FlushFile();
                currentRawLines.Add(line);
                (currentOldPath, currentNewPath) = ParseGitHeaderPaths(line);
                continue;
            }

            if (totalParsedLines >= maxLines)
            {
                currentIsTruncated = true;
                continue;
            }

            currentRawLines.Add(line);

            if (line.StartsWith("Binary files ", StringComparison.Ordinal)
                || line.StartsWith("GIT binary patch", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal) && hunkHeader == null)
            {
                string path = StripDiffPrefix(line[4..], "a/");
                if (path != "/dev/null") currentOldPath = path;
                continue;
            }

            if (line.StartsWith("+++ ", StringComparison.Ordinal) && hunkHeader == null)
            {
                string path = StripDiffPrefix(line[4..], "b/");
                if (path != "/dev/null") currentNewPath = path;
                continue;
            }

            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                FlushHunk();
                hunkHeader = line;
                if (TryParseHunkHeader(line, out int os, out int ns))
                {
                    oldCursor = os;
                    newCursor = ns;
                }
                continue;
            }

            if (hunkHeader == null) continue;

            totalParsedLines++;
            if (line.StartsWith('+'))
            {
                hunkLines.Add(new DiffLine("addition", line[1..], null, newCursor));
                newCursor++;
            }
            else if (line.StartsWith('-'))
            {
                hunkLines.Add(new DiffLine("deletion", line[1..], oldCursor, null));
                oldCursor++;
            }
            else if (line.StartsWith(' '))
            {
                hunkLines.Add(new DiffLine("context", line[1..], oldCursor, newCursor));
                oldCursor++;
                newCursor++;
            }
            else if (line.StartsWith('\\'))
            {
                hunkLines.Add(new DiffLine("meta", line, null, null));
            }
            else
            {
                hunkLines.Add(new DiffLine("context", line, oldCursor, newCursor));
                oldCursor++;
                newCursor++;
            }
        }

        FlushFile();

        if (rows.Count == 0)
        {
            foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                rows.Add(new DiffLine("meta", rawLine, null, null));
        }

        return [.. rows];
    }

    public static Commit[] ParseHistory(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return [];

        string[] parts = raw.Split('\0');
        if (parts.Length == 0 || parts[^1].Length != 0 || (parts.Length - 1) % 7 != 0)
            throw new InvalidDataException("Malformed git history stream.");

        int count = (parts.Length - 1) / 7;
        var parsedCommits = new (string Hash, string ShortHash, string[] Parents, string Author, long Timestamp, string Subject, string[] Refs)[count];

        for (int c = 0; c < count; c++)
        {
            int i = c * 7;
            if (!double.TryParse(parts[i + 4], NumberStyles.Float, CultureInfo.InvariantCulture, out double time)
                || !double.IsFinite(time) || Math.Abs(time) >= 1e15)
            {
                throw new InvalidDataException("Malformed commit timestamp.");
            }

            string[] parents = parts[i + 2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] refs = parts[i + 6]
                .Split(',')
                .Select(r => r.Trim())
                .Where(r => r.Length > 0)
                .ToArray();

            parsedCommits[c] = (parts[i], parts[i + 1], parents, parts[i + 3], (long)time, parts[i + 5], refs);
        }

        var activeLanes = new List<string?>();
        var laneColors = new List<int>();
        int nextColor = 0;
        var rows = new Commit[count];

        int AllocateColor()
        {
            int color = nextColor % 8;
            nextColor++;
            return color;
        }

        int EnsureColor(int lane)
        {
            while (laneColors.Count <= lane)
                laneColors.Add(AllocateColor());
            return laneColors[lane];
        }

        int FindFreeLane()
        {
            for (int idx = 0; idx < activeLanes.Count; idx++)
                if (activeLanes[idx] == null) return idx;
            activeLanes.Add(null);
            laneColors.Add(AllocateColor());
            return activeLanes.Count - 1;
        }

        for (int c = 0; c < count; c++)
        {
            var item = parsedCommits[c];
            var incoming = new List<Edge>();
            var outgoing = new List<Edge>();
            var passThrough = new List<Edge>();

            var matchingLanes = new List<int>();
            for (int idx = 0; idx < activeLanes.Count; idx++)
            {
                if (string.Equals(activeLanes[idx], item.Hash, StringComparison.Ordinal))
                    matchingLanes.Add(idx);
            }

            int commitLane;
            int commitColor;
            if (matchingLanes.Count > 0)
            {
                commitLane = matchingLanes[0];
                commitColor = EnsureColor(commitLane);
                foreach (int mLane in matchingLanes)
                {
                    incoming.Add(new Edge(mLane, commitLane, EnsureColor(mLane)));
                    activeLanes[mLane] = null;
                }
            }
            else
            {
                commitLane = FindFreeLane();
                commitColor = EnsureColor(commitLane);
                laneColors[commitLane] = commitColor;
            }

            for (int idx = 0; idx < activeLanes.Count; idx++)
            {
                if (activeLanes[idx] != null && idx != commitLane)
                    passThrough.Add(new Edge(idx, idx, EnsureColor(idx)));
            }

            if (item.Parents.Length > 0)
            {
                string firstParent = item.Parents[0];
                int existingLane = activeLanes.FindIndex(h => string.Equals(h, firstParent, StringComparison.Ordinal));
                if (existingLane >= 0)
                {
                    outgoing.Add(new Edge(commitLane, existingLane, commitColor));
                }
                else
                {
                    activeLanes[commitLane] = firstParent;
                    laneColors[commitLane] = commitColor;
                    outgoing.Add(new Edge(commitLane, commitLane, commitColor));
                }

                for (int p = 1; p < item.Parents.Length; p++)
                {
                    string extraParent = item.Parents[p];
                    int extraExisting = activeLanes.FindIndex(h => string.Equals(h, extraParent, StringComparison.Ordinal));
                    if (extraExisting >= 0)
                    {
                        outgoing.Add(new Edge(commitLane, extraExisting, EnsureColor(extraExisting)));
                    }
                    else
                    {
                        int newLane = FindFreeLane();
                        int newColor = AllocateColor();
                        activeLanes[newLane] = extraParent;
                        laneColors[newLane] = newColor;
                        outgoing.Add(new Edge(commitLane, newLane, newColor));
                    }
                }
            }

            while (activeLanes.Count > 0 && activeLanes[^1] == null)
            {
                activeLanes.RemoveAt(activeLanes.Count - 1);
                if (laneColors.Count > 0)
                    laneColors.RemoveAt(laneColors.Count - 1);
            }

            rows[c] = new Commit(
                item.Hash,
                item.ShortHash,
                item.Subject,
                item.Author,
                item.Timestamp,
                commitLane,
                commitColor,
                [.. incoming],
                [.. outgoing],
                [.. passThrough],
                item.Refs);
        }

        return rows;
    }

    private static (string? Old, string? New) ParseGitHeaderPaths(string line)
    {
        string rest = line["diff --git ".Length..];
        int splitIdx = rest.IndexOf(' ');
        if (splitIdx < 0) return (null, rest);
        return (
            StripDiffPrefix(rest[..splitIdx], "a/"),
            StripDiffPrefix(rest[(splitIdx + 1)..], "b/")
        );
    }

    private static string StripDiffPrefix(string path, string prefix)
    {
        string cleaned = path.Trim('"');
        if (cleaned.StartsWith(prefix, StringComparison.Ordinal))
            cleaned = cleaned[prefix.Length..];
        return cleaned;
    }

    private static bool TryParseHunkHeader(string header, out int oldStart, out int newStart)
    {
        oldStart = newStart = 0;
        string[] parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[1].Length < 2 || parts[2].Length < 2) return false;
        string oldPart = parts[1][1..];
        string newPart = parts[2][1..];
        string[] oldNums = oldPart.Split(',');
        string[] newNums = newPart.Split(',');
        return int.TryParse(oldNums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out oldStart)
            && int.TryParse(newNums[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out newStart);
    }
}
