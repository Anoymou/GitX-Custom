using System.Security.Cryptography;

namespace GitX.Client;

public enum FileSizeCategory
{
    Normal,
    LargeReadOnly,
    TooLarge
}

public sealed record WorkspaceTreeNode(
    string Name,
    string RelativePath,
    bool IsDirectory,
    long? Size,
    char? GitCode,
    bool IsIgnored,
    bool HasDirtyDescendant);

public sealed record WorkspaceFileContent(
    string RelativePath,
    string FullPath,
    string Text,
    TextFileEncoding Encoding,
    LineEndingStyle LineEnding,
    long ByteSize,
    bool IsBinary,
    FileSizeCategory SizeCategory,
    string ContentHash,
    DateTime LastWriteUtc);

public sealed record SaveFileResult(
    string RelativePath,
    long ByteSize,
    string ContentHash,
    DateTime LastWriteUtc,
    TextFileEncoding Encoding,
    LineEndingStyle LineEnding);

public sealed record ExternalFileStatus(
    bool Exists,
    bool ChangedExternally,
    string? DiskHash,
    DateTime? DiskLastWriteUtc);

public sealed record DiffTextPair(
    string RelativePath,
    string OriginalText,
    string ModifiedText,
    TextFileEncoding Encoding,
    LineEndingStyle LineEnding,
    bool IsBinary,
    FileSizeCategory SizeCategory,
    bool ModifiedExists,
    string? ModifiedHash,
    DateTime? ModifiedLastWriteUtc,
    bool CanEditModified);

public sealed class SelfSaveTracker
{
    private readonly object gate = new();
    private readonly Dictionary<string, (string Hash, DateTime SavedAtUtc)> recent = new(StringComparer.OrdinalIgnoreCase);

    public void Record(string fullPath, string contentHash)
    {
        var key = Path.GetFullPath(fullPath);
        lock (gate) recent[key] = (contentHash, DateTime.UtcNow);
    }

    public bool WasRecentlySaved(string fullPath, string? diskHash = null, TimeSpan? window = null)
    {
        var key = Path.GetFullPath(fullPath);
        var maxAge = window ?? TimeSpan.FromSeconds(4);
        lock (gate)
        {
            if (!recent.TryGetValue(key, out var entry)) return false;
            if (DateTime.UtcNow - entry.SavedAtUtc > maxAge)
            {
                recent.Remove(key);
                return false;
            }
            return diskHash == null || string.Equals(entry.Hash, diskHash, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public static class WorkspaceFileService
{
    public const long EditableMaxBytes = 2L * 1024 * 1024;    // 2 MB
    public const long PreviewMaxBytes = 10L * 1024 * 1024;    // 10 MB

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return "";
        var normalized = relativePath.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        normalized = normalized.Trim('/');
        return normalized;
    }

    public static string ResolveSafeFullPath(string repoRoot, string relativePath, bool allowEmpty = false)
    {
        if (string.IsNullOrWhiteSpace(repoRoot))
            throw new ArgumentException("仓库根目录无效。 / Repository root is invalid.");

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var normalized = NormalizeRelativePath(relativePath);
        if (normalized.Length == 0)
        {
            if (allowEmpty) return rootFull;
            throw new InvalidOperationException("文件路径不能为空。 / File path cannot be empty.");
        }

        if (Path.IsPathRooted(relativePath) || normalized.Contains(':'))
            throw new InvalidOperationException("仅允许仓库内相对路径。 / Only repository-relative paths are allowed.");

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
                throw new InvalidOperationException("路径不能包含向上跳转片段。 / Path traversal segments are not allowed.");
        }

        if (string.Equals(segments[0], ".git", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不允许直接修改 .git 目录。 / Direct access to .git metadata is blocked.");

        var combined = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
        var rootWithSep = rootFull + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, PathComparison))
            throw new InvalidOperationException("目标路径超出仓库范围。 / Target path is outside the repository.");

        // Guard against symlink / junction escape if the file or any ancestor exists on disk
        ValidateNoSymlinkEscape(rootFull, combined);
        return combined;
    }

    private static void ValidateNoSymlinkEscape(string rootFull, string candidateFull)
    {
        var rootWithSep = rootFull + Path.DirectorySeparatorChar;
        string? cursor = candidateFull;
        while (!string.IsNullOrEmpty(cursor) && cursor.Length > rootFull.Length)
        {
            if (File.Exists(cursor) || Directory.Exists(cursor))
            {
                try
                {
                    FileSystemInfo info = Directory.Exists(cursor)
                        ? new DirectoryInfo(cursor)
                        : new FileInfo(cursor);
                    var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved != null)
                    {
                        var targetFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(resolved.FullName));
                        if (!string.Equals(targetFull, rootFull, PathComparison)
                            && !targetFull.StartsWith(rootWithSep, PathComparison))
                        {
                            throw new InvalidOperationException("不允许通过符号链接访问仓库外路径。 / Symlink target escapes the repository root.");
                        }
                    }
                }
                catch (InvalidOperationException) { throw; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            cursor = Path.GetDirectoryName(cursor);
        }
    }

    public static string ToRepoRelativePath(string repoRoot, string fullPath)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var rel = Path.GetRelativePath(rootFull, Path.GetFullPath(fullPath));
        return rel.Replace('\\', '/');
    }

    public static string ComputeHash(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static FileSizeCategory ClassifySize(long byteSize) =>
        byteSize > PreviewMaxBytes ? FileSizeCategory.TooLarge
        : byteSize > EditableMaxBytes ? FileSizeCategory.LargeReadOnly
        : FileSizeCategory.Normal;

    public static WorkspaceTreeNode[] ListDirectory(
        string repoRoot,
        string relativeDir,
        IReadOnlyDictionary<string, char>? statusMap = null,
        IReadOnlySet<string>? ignoredPaths = null,
        bool showIgnored = false)
    {
        var dirFull = ResolveSafeFullPath(repoRoot, relativeDir, allowEmpty: true);
        if (!Directory.Exists(dirFull)) return [];

        var normDir = NormalizeRelativePath(relativeDir);
        var dirNodes = new List<WorkspaceTreeNode>();
        var fileNodes = new List<WorkspaceTreeNode>();

        IEnumerable<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(dirFull); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (string.IsNullOrEmpty(name) || string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
                continue;

            bool isDir = Directory.Exists(entry);
            var relPath = normDir.Length == 0 ? name : $"{normDir}/{name}";
            bool isIgnored = ignoredPaths != null && (ignoredPaths.Contains(relPath) || ignoredPaths.Contains(relPath + "/"));
            if (isIgnored && !showIgnored) continue;

            if (isDir)
            {
                string prefix = relPath + "/";
                bool hasDirty = statusMap != null && statusMap.Keys.Any(k => k.StartsWith(prefix, PathComparison));
                dirNodes.Add(new WorkspaceTreeNode(name, relPath, true, null, null, isIgnored, hasDirty));
            }
            else
            {
                long? size = null;
                try { size = new FileInfo(entry).Length; } catch { }
                char? code = statusMap != null && statusMap.TryGetValue(relPath, out var c) ? c : null;
                fileNodes.Add(new WorkspaceTreeNode(name, relPath, false, size, code, isIgnored, false));
            }
        }

        dirNodes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        fileNodes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return [.. dirNodes, .. fileNodes];
    }

    public static async Task<WorkspaceFileContent> ReadWorkspaceFileAsync(
        string repoRoot,
        string relativePath,
        TextFileEncoding? forceEncoding = null,
        CancellationToken token = default)
    {
        var normRel = NormalizeRelativePath(relativePath);
        var fullPath = ResolveSafeFullPath(repoRoot, normRel);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"文件不存在：{normRel}", fullPath);

        var info = new FileInfo(fullPath);
        long size = info.Length;
        DateTime lastWriteUtc = info.LastWriteTimeUtc;
        var category = ClassifySize(size);
        if (category == FileSizeCategory.TooLarge)
        {
            return new WorkspaceFileContent(normRel, fullPath, "", TextFileEncoding.Utf8, LineEndingStyle.Lf,
                size, false, FileSizeCategory.TooLarge, "", lastWriteUtc);
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, token).ConfigureAwait(false);
        string hash = ComputeHash(bytes);
        if (TextEncodingHelper.IsBinary(bytes))
        {
            return new WorkspaceFileContent(normRel, fullPath, "", TextFileEncoding.Utf8, LineEndingStyle.Lf,
                bytes.Length, true, category, hash, lastWriteUtc);
        }

        var decoded = TextEncodingHelper.Decode(bytes, forceEncoding);
        return new WorkspaceFileContent(normRel, fullPath, decoded.Text, decoded.Encoding, decoded.LineEnding,
            bytes.Length, false, category, hash, lastWriteUtc);
    }

    public static async Task<SaveFileResult> SaveWorkspaceFileAsync(
        string repoRoot,
        string relativePath,
        string text,
        TextFileEncoding encoding,
        LineEndingStyle lineEnding,
        CancellationToken token = default)
    {
        var normRel = NormalizeRelativePath(relativePath);
        var fullPath = ResolveSafeFullPath(repoRoot, normRel);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        var bytes = TextEncodingHelper.Encode(text, encoding, lineEnding);
        var hash = ComputeHash(bytes);
        var tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, token).ConfigureAwait(false);
            File.Move(tmp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        var lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
        return new SaveFileResult(normRel, bytes.Length, hash, lastWriteUtc, encoding, lineEnding);
    }

    public static async Task<ExternalFileStatus> CheckExternalModificationAsync(
        string repoRoot,
        string relativePath,
        string knownHash,
        DateTime knownLastWriteUtc,
        CancellationToken token = default)
    {
        var fullPath = ResolveSafeFullPath(repoRoot, relativePath);
        if (!File.Exists(fullPath))
            return new ExternalFileStatus(false, true, null, null);

        var info = new FileInfo(fullPath);
        if (info.LastWriteTimeUtc == knownLastWriteUtc && knownHash.Length > 0)
            return new ExternalFileStatus(true, false, knownHash, info.LastWriteTimeUtc);

        if (info.Length > PreviewMaxBytes)
            return new ExternalFileStatus(true, true, null, info.LastWriteTimeUtc);

        var bytes = await File.ReadAllBytesAsync(fullPath, token).ConfigureAwait(false);
        var diskHash = ComputeHash(bytes);
        bool changed = !string.Equals(diskHash, knownHash, StringComparison.OrdinalIgnoreCase);
        return new ExternalFileStatus(true, changed, diskHash, info.LastWriteTimeUtc);
    }

    public static async Task CreateFileAsync(
        string repoRoot,
        string relativePath,
        string initialContent = "",
        TextFileEncoding encoding = TextFileEncoding.Utf8,
        LineEndingStyle lineEnding = LineEndingStyle.Lf,
        CancellationToken token = default)
    {
        var fullPath = ResolveSafeFullPath(repoRoot, relativePath);
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException($"路径已存在：{relativePath} / Path already exists.");
        await SaveWorkspaceFileAsync(repoRoot, relativePath, initialContent, encoding, lineEnding, token).ConfigureAwait(false);
    }

    public static void CreateDirectory(string repoRoot, string relativePath)
    {
        var fullPath = ResolveSafeFullPath(repoRoot, relativePath);
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
            throw new IOException($"路径已存在：{relativePath} / Path already exists.");
        Directory.CreateDirectory(fullPath);
    }

    public static void RenamePath(string repoRoot, string oldRelativePath, string newRelativePath)
    {
        var oldFull = ResolveSafeFullPath(repoRoot, oldRelativePath);
        var newFull = ResolveSafeFullPath(repoRoot, newRelativePath);
        bool isDir = Directory.Exists(oldFull);
        bool isFile = File.Exists(oldFull);
        if (!isDir && !isFile)
            throw new FileNotFoundException($"源路径不存在：{oldRelativePath}", oldFull);

        bool sameCaseInsensitive = string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(oldFull, newFull, StringComparison.Ordinal))
            return;

        if (!sameCaseInsensitive && (File.Exists(newFull) || Directory.Exists(newFull)))
            throw new IOException($"目标路径已存在：{newRelativePath} / Target path already exists.");

        var parent = Path.GetDirectoryName(newFull);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        if (sameCaseInsensitive)
        {
            var tempFull = oldFull + ".gitx-rename-" + Guid.NewGuid().ToString("N");
            if (isDir)
            {
                Directory.Move(oldFull, tempFull);
                Directory.Move(tempFull, newFull);
            }
            else
            {
                File.Move(oldFull, tempFull);
                File.Move(tempFull, newFull);
            }
            return;
        }

        if (isDir) Directory.Move(oldFull, newFull);
        else File.Move(oldFull, newFull);
    }

    public static void DeletePath(string repoRoot, string relativePath)
    {
        var fullPath = ResolveSafeFullPath(repoRoot, relativePath);
        if (Directory.Exists(fullPath))
        {
            Directory.Delete(fullPath, recursive: true);
        }
        else if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
        }
    }

    public static int[] FindConflictMarkerLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var lines = new List<int>();
        int lineNumber = 1;
        int start = 0;
        while (start <= text.Length)
        {
            int end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var span = text.AsSpan(start, end - start);
            if (span.EndsWith("\r")) span = span[..^1];
            if (span.StartsWith("<<<<<<<") || span.StartsWith("=======")
                || span.StartsWith(">>>>>>>") || span.StartsWith("|||||||"))
            {
                lines.Add(lineNumber);
            }
            if (end >= text.Length) break;
            start = end + 1;
            lineNumber++;
        }
        return [.. lines];
    }

    public static Dictionary<string, char> BuildStatusMap(Snapshot? snapshot)
    {
        var map = new Dictionary<string, char>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (snapshot == null) return map;
        foreach (var change in snapshot.Changes)
        {
            var norm = NormalizeRelativePath(change.Path);
            if (!map.TryGetValue(norm, out var existing))
            {
                map[norm] = change.Code;
            }
            else if (change.Conflict)
            {
                map[norm] = 'U';
            }
            else if (existing == '?' && change.Code != '?')
            {
                map[norm] = change.Code;
            }
        }
        return map;
    }

    public static string[] FuzzyFilterPaths(IEnumerable<string> paths, string query, int limit = 200)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0) return paths.Take(limit).ToArray();

        var scored = new List<(string Path, int Score)>();
        foreach (var p in paths)
        {
            int score = ScorePathMatch(p, q);
            if (score > 0) scored.Add((p, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Path.Length)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .Select(x => x.Path)
            .ToArray();
    }

    private static int ScorePathMatch(string path, string query)
    {
        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, query, StringComparison.OrdinalIgnoreCase)) return 1000;
        if (fileName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 800;
        if (fileName.Contains(query, StringComparison.OrdinalIgnoreCase)) return 600;
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase)) return 400;

        // Subsequence fuzzy match
        int qi = 0;
        int consecutive = 0;
        int score = 0;
        for (int pi = 0; pi < path.Length && qi < query.Length; pi++)
        {
            if (char.ToLowerInvariant(path[pi]) == char.ToLowerInvariant(query[qi]))
            {
                qi++;
                consecutive++;
                score += 10 + consecutive * 4;
                if (pi == 0 || path[pi - 1] is '/' or '\\' or '_' or '-' or '.') score += 15;
            }
            else
            {
                consecutive = 0;
            }
        }
        return qi == query.Length ? Math.Max(1, score) : 0;
    }
}

public sealed partial class Repository
{
    public async Task<string?> ReadBlobTextOrNullAsync(
        string objectSpec,
        TextFileEncoding? forceEncoding = null,
        int maxBytes = (int)WorkspaceFileService.PreviewMaxBytes,
        CancellationToken token = default)
    {
        try
        {
            var (data, _) = await Commands.RunBytes(git, Root,
                ["--no-pager", "-c", "core.quotePath=false", "show", objectSpec], token, maxBytes).ConfigureAwait(false);
            if (TextEncodingHelper.IsBinary(data)) return null;
            return TextEncodingHelper.Decode(data, forceEncoding).Text;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task<DiffTextPair> ReadDiffPairForChangeAsync(
        Change change,
        TextFileEncoding? forceEncoding = null,
        CancellationToken token = default)
    {
        var rel = WorkspaceFileService.NormalizeRelativePath(change.Path);
        var origRel = string.IsNullOrEmpty(change.Original) ? rel : WorkspaceFileService.NormalizeRelativePath(change.Original);

        if (change.Staged)
        {
            string originalText = change.Code == 'A'
                ? ""
                : (await ReadBlobTextOrNullAsync($"HEAD:{origRel}", forceEncoding, token: token).ConfigureAwait(false) ?? "");

            if (change.Code == 'D')
            {
                return new DiffTextPair(rel, originalText, "", TextFileEncoding.Utf8,
                    TextEncodingHelper.DetectLineEnding(originalText), false, FileSizeCategory.Normal,
                    false, null, null, false);
            }

            try
            {
                var (modBytes, _) = await Commands.RunBytes(git, Root,
                    ["--no-pager", "-c", "core.quotePath=false", "show", $":0:{rel}"], token,
                    (int)WorkspaceFileService.PreviewMaxBytes).ConfigureAwait(false);
                if (TextEncodingHelper.IsBinary(modBytes))
                {
                    return new DiffTextPair(rel, "", "", TextFileEncoding.Utf8, LineEndingStyle.Lf,
                        true, WorkspaceFileService.ClassifySize(modBytes.Length), true, null, null, false);
                }
                var decoded = TextEncodingHelper.Decode(modBytes, forceEncoding);
                return new DiffTextPair(rel, originalText, decoded.Text, decoded.Encoding, decoded.LineEnding,
                    false, WorkspaceFileService.ClassifySize(modBytes.Length), true,
                    WorkspaceFileService.ComputeHash(modBytes), null, false);
            }
            catch (IOException)
            {
                return new DiffTextPair(rel, originalText, "", TextFileEncoding.Utf8, LineEndingStyle.Lf,
                    false, FileSizeCategory.Normal, false, null, null, false);
            }
        }

        // Unstaged or untracked change: Original = index (fallback HEAD), Modified = working tree
        string baselineText = "";
        if (change.Code != '?')
        {
            baselineText = await ReadBlobTextOrNullAsync($":0:{origRel}", forceEncoding, token: token).ConfigureAwait(false)
                ?? await ReadBlobTextOrNullAsync($"HEAD:{origRel}", forceEncoding, token: token).ConfigureAwait(false)
                ?? "";
        }

        string fullPath = WorkspaceFileService.ResolveSafeFullPath(Root, rel);
        if (!File.Exists(fullPath))
        {
            return new DiffTextPair(rel, baselineText, "", TextFileEncoding.Utf8,
                TextEncodingHelper.DetectLineEnding(baselineText), false, FileSizeCategory.Normal,
                false, null, null, false);
        }

        var working = await WorkspaceFileService.ReadWorkspaceFileAsync(Root, rel, forceEncoding, token).ConfigureAwait(false);
        bool canEdit = !change.Conflict && !working.IsBinary && working.SizeCategory == FileSizeCategory.Normal;
        return new DiffTextPair(rel, baselineText, working.Text, working.Encoding, working.LineEnding,
            working.IsBinary, working.SizeCategory, true, working.ContentHash, working.LastWriteUtc, canEdit);
    }

    public async Task<DiffTextPair> ReadDiffPairForCommitFileAsync(
        string commitHash,
        Change fileChange,
        CancellationToken token = default)
    {
        ValidateRevision(commitHash);
        var rel = WorkspaceFileService.NormalizeRelativePath(fileChange.Path);
        var origRel = string.IsNullOrEmpty(fileChange.Original) ? rel : WorkspaceFileService.NormalizeRelativePath(fileChange.Original);

        string originalText = fileChange.Code == 'A'
            ? ""
            : (await ReadBlobTextOrNullAsync($"{commitHash}^:{origRel}", token: token).ConfigureAwait(false) ?? "");

        if (fileChange.Code == 'D')
        {
            return new DiffTextPair(rel, originalText, "", TextFileEncoding.Utf8,
                TextEncodingHelper.DetectLineEnding(originalText), false, FileSizeCategory.Normal,
                false, null, null, false);
        }

        var modFile = await ReadFileAt(commitHash, rel, token: token).ConfigureAwait(false);
        if (modFile.IsBinary)
        {
            return new DiffTextPair(rel, "", "", TextFileEncoding.Utf8, LineEndingStyle.Lf,
                true, WorkspaceFileService.ClassifySize(modFile.ByteSize), true, null, null, false);
        }
        return new DiffTextPair(rel, originalText, modFile.Text, TextFileEncoding.Utf8,
            TextEncodingHelper.DetectLineEnding(modFile.Text), false,
            WorkspaceFileService.ClassifySize(modFile.ByteSize), true, null, null, false);
    }

    public async Task<string[]> ListWorkspaceFilesAsync(bool includeIgnored = false, CancellationToken token = default)
    {
        var args = includeIgnored
            ? new[] { "ls-files", "--cached", "--others", "-z" }
            : new[] { "ls-files", "--cached", "--others", "--exclude-standard", "-z" };
        try
        {
            var raw = await Git(args, token, limit: 16_000_000).ConfigureAwait(false);
            return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(WorkspaceFileService.NormalizeRelativePath)
                .Where(p => p.Length > 0 && !p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (IOException)
        {
            return [];
        }
    }

    public async Task<HashSet<string>> GetIgnoredPathsInDirectoryAsync(string relativeDir, CancellationToken token = default)
    {
        var result = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        try
        {
            var norm = WorkspaceFileService.NormalizeRelativePath(relativeDir);
            var args = norm.Length == 0
                ? new[] { "--no-optional-locks", "status", "--ignored=matching", "--porcelain", "-z" }
                : new[] { "--no-optional-locks", "status", "--ignored=matching", "--porcelain", "-z", "--", norm };
            var raw = await Git(args, token, limit: 8_000_000).ConfigureAwait(false);
            foreach (var entry in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (entry.Length > 3 && entry[0] == '!' && entry[1] == '!')
                {
                    var p = WorkspaceFileService.NormalizeRelativePath(entry[3..]);
                    if (p.Length > 0) result.Add(p);
                }
            }
        }
        catch (IOException) { }
        return result;
    }
}
