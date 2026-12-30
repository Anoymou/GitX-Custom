using System.Text;
using GitX.Client;

internal static class FileServiceTests
{
    public static async Task Run(string root, Repository repo, Action<bool, string> check)
    {
        TestAppIdentityIsolation(check);
        TestEncodingAndLineEndings(check);
        TestSafePathGuards(root, check);
        await TestReadSaveAndExternalModificationAsync(root, check);
        await TestFileManagementAndTreeAsync(root, repo, check);
        TestConflictMarkersAndFuzzySearch(check);
        TestPureCSharpGitParsers(check);
    }

    private static void TestPureCSharpGitParsers(Action<bool, string> check)
    {
        const string sampleDiff = """
            diff --git a/src/app.cs b/src/app.cs
            index 1111111..2222222 100644
            --- a/src/app.cs
            +++ b/src/app.cs
            @@ -1,3 +1,3 @@
             line1
            -old2
            +new2
             line3
            """;
        var lines = GitParsers.ParseDiff(sampleDiff);
        check(lines.Length == 6
              && lines[0] == new DiffLine("file", "src/app.cs", null, null)
              && lines[1].Kind == "hunk"
              && lines[2] == new DiffLine("context", "line1", 1, 1)
              && lines[3] == new DiffLine("deletion", "old2", 2, null)
              && lines[4] == new DiffLine("addition", "new2", null, 2)
              && lines[5] == new DiffLine("context", "line3", 3, 3),
            "GitParsers.ParseDiff matches GitXBridge diff output");

        // 2-commit merge history (7 NUL-delimited fields per commit)
        string rawHistory =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\0aaaaaaa\0bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb cccccccccccccccccccccccccccccccccccccccc\0Alice\01700000000\0Merge branch\0HEAD -> main\0" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\0bbbbbbb\0\0Bob\01699999900\0Base\0\0";
        var commits = GitParsers.ParseHistory(rawHistory);
        check(commits.Length == 2
              && commits[0].Lane == 0
              && commits[0].Outgoing.Length == 2
              && commits[0].Refs?.SequenceEqual(["HEAD -> main"]) == true
              && commits[1].Lane == 0
              && commits[1].Incoming.Length == 1,
            "GitParsers.ParseHistory lays out merge lanes and refs identically to GitXBridge");
    }

    private static void TestAppIdentityIsolation(Action<bool, string> check)
    {
        check(AppIdentity.DataFolderName == "GitX-Custom"
              && !string.Equals(AppIdentity.DataFolderName, AppIdentity.UpstreamDataFolderName, StringComparison.OrdinalIgnoreCase)
              && !AppIdentity.AutoCheckUpstreamUpdatesByDefault,
            "AppIdentity isolates custom data directory and disables upstream auto-update by default");

        var state = new WorkspaceState();
        check(!state.CheckUpdates && state.UseMonacoDiff,
            "WorkspaceState defaults respect isolated update and Monaco editor settings");
    }

    private static void TestEncodingAndLineEndings(Action<bool, string> check)
    {
        const string sample = "第一行 Hello\n第二行 World\n";

        // UTF-8 no BOM + LF roundtrip
        var utf8Lf = TextEncodingHelper.Encode(sample, TextFileEncoding.Utf8, LineEndingStyle.Lf);
        var decUtf8 = TextEncodingHelper.Decode(utf8Lf);
        check(decUtf8.Encoding == TextFileEncoding.Utf8
              && decUtf8.LineEnding == LineEndingStyle.Lf
              && decUtf8.Text == "第一行 Hello\n第二行 World\n",
            "UTF-8 LF roundtrips cleanly without BOM");

        // UTF-8 BOM + CRLF roundtrip
        var utf8BomCrLf = TextEncodingHelper.Encode(sample, TextFileEncoding.Utf8Bom, LineEndingStyle.CrLf);
        check(utf8BomCrLf.Length >= 3 && utf8BomCrLf[0] == 0xEF && utf8BomCrLf[1] == 0xBB && utf8BomCrLf[2] == 0xBF,
            "UTF-8 BOM writes standard EF BB BF preamble");
        var decBom = TextEncodingHelper.Decode(utf8BomCrLf);
        check(decBom.Encoding == TextFileEncoding.Utf8Bom
              && decBom.LineEnding == LineEndingStyle.CrLf
              && decBom.Text == "第一行 Hello\r\n第二行 World\r\n",
            "UTF-8 BOM CRLF preserves encoding and CRLF");

        // GB18030 detection & roundtrip
        var gbBytes = TextEncodingHelper.Encode(sample, TextFileEncoding.Gb18030, LineEndingStyle.CrLf);
        var decGb = TextEncodingHelper.Decode(gbBytes);
        check(decGb.Encoding == TextFileEncoding.Gb18030
              && decGb.LineEnding == LineEndingStyle.CrLf
              && decGb.Text == "第一行 Hello\r\n第二行 World\r\n",
            "GB18030 non-UTF8 Chinese bytes are auto-detected and decoded losslessly");

        // UTF-16 LE should NOT be misclassified as binary despite NUL bytes
        var utf16Bytes = TextEncodingHelper.Encode("abc\n123", TextFileEncoding.Utf16Le, LineEndingStyle.Lf);
        check(!TextEncodingHelper.IsBinary(utf16Bytes), "UTF-16 LE text with BOM is not flagged as binary");
        var decUtf16 = TextEncodingHelper.Decode(utf16Bytes);
        check(decUtf16.Encoding == TextFileEncoding.Utf16Le && decUtf16.Text == "abc\n123",
            "UTF-16 LE roundtrips cleanly");

        // True binary detection
        check(TextEncodingHelper.IsBinary([0x89, 0x50, 0x4E, 0x47, 0x00, 0x0D, 0x0A]),
            "binary header containing NUL bytes is detected as binary");

        // Mixed line ending detection & conversion
        check(TextEncodingHelper.DetectLineEnding("a\r\nb\nc") == LineEndingStyle.Mixed,
            "mixed LF and CRLF is detected as Mixed");
        check(TextEncodingHelper.NormalizeLineEndings("a\r\nb\rc\n", LineEndingStyle.Lf) == "a\nb\nc\n",
            "NormalizeLineEndings converts CRLF/CR cleanly to LF");
    }

    private static void TestSafePathGuards(string root, Action<bool, string> check)
    {
        bool Throws(Action action)
        {
            try { action(); return false; }
            catch (Exception) { return true; }
        }

        check(Throws(() => WorkspaceFileService.ResolveSafeFullPath(root, "../outside.txt")),
            "blocks parent directory traversal");
        check(Throws(() => WorkspaceFileService.ResolveSafeFullPath(root, ".git/config")),
            "blocks direct .git metadata access");
        check(Throws(() => WorkspaceFileService.ResolveSafeFullPath(root, Path.Combine(Path.GetTempPath(), "abs.txt"))),
            "blocks absolute paths outside repo");
        check(WorkspaceFileService.ResolveSafeFullPath(root, "sub/file.txt")
            .EndsWith(Path.Combine("sub", "file.txt"), StringComparison.OrdinalIgnoreCase),
            "allows clean repo-relative nested paths");
    }

    private static async Task TestReadSaveAndExternalModificationAsync(string root, Action<bool, string> check)
    {
        const string rel = "editor-test-dir/gbk-sample.txt";
        var saved = await WorkspaceFileService.SaveWorkspaceFileAsync(
            root, rel, "你好\nGitX", TextFileEncoding.Gb18030, LineEndingStyle.CrLf);
        var read = await WorkspaceFileService.ReadWorkspaceFileAsync(root, rel);
        check(read.Encoding == TextFileEncoding.Gb18030
              && read.LineEnding == LineEndingStyle.CrLf
              && read.Text == "你好\r\nGitX"
              && read.ContentHash == saved.ContentHash,
            "SaveWorkspaceFileAsync & ReadWorkspaceFileAsync preserve GB18030 + CRLF and hash");

        var tracker = new SelfSaveTracker();
        tracker.Record(read.FullPath, saved.ContentHash);
        check(tracker.WasRecentlySaved(read.FullPath, saved.ContentHash),
            "SelfSaveTracker recognizes matching recent in-app save");

        var unchanged = await WorkspaceFileService.CheckExternalModificationAsync(
            root, rel, read.ContentHash, read.LastWriteUtc);
        check(unchanged.Exists && !unchanged.ChangedExternally,
            "CheckExternalModificationAsync reports unchanged before external edit");

        await File.WriteAllTextAsync(read.FullPath, "modified externally\n", new UTF8Encoding(false));
        var modified = await WorkspaceFileService.CheckExternalModificationAsync(
            root, rel, read.ContentHash, read.LastWriteUtc);
        check(modified.Exists && modified.ChangedExternally && modified.DiskHash != read.ContentHash,
            "CheckExternalModificationAsync detects external disk edit");

        WorkspaceFileService.DeletePath(root, "editor-test-dir");
        check(!Directory.Exists(Path.Combine(root, "editor-test-dir")),
            "DeletePath cleans up test directory safely");
    }

    private static async Task TestFileManagementAndTreeAsync(string root, Repository repo, Action<bool, string> check)
    {
        WorkspaceFileService.CreateDirectory(root, "fs-tree-test");
        await WorkspaceFileService.CreateFileAsync(root, "fs-tree-test/alpha.md", "# Title\n");
        WorkspaceFileService.RenamePath(root, "fs-tree-test/alpha.md", "fs-tree-test/beta.md");

        var snap = await repo.Status(CancellationToken.None);
        var statusMap = WorkspaceFileService.BuildStatusMap(snap);
        var rootNodes = WorkspaceFileService.ListDirectory(root, "", statusMap);
        var dirNode = rootNodes.FirstOrDefault(n => n.IsDirectory && n.Name == "fs-tree-test");
        check(dirNode != null && dirNode.HasDirtyDescendant,
            "ListDirectory bubbles dirty status to ancestor directories");

        var childNodes = WorkspaceFileService.ListDirectory(root, "fs-tree-test", statusMap);
        check(childNodes.Length == 1 && childNodes[0].Name == "beta.md" && childNodes[0].GitCode == '?',
            "RenamePath & ListDirectory reflect untracked file status");

        var change = snap.Changes.First(c => WorkspaceFileService.NormalizeRelativePath(c.Path) == "fs-tree-test/beta.md");
        var diffPair = await repo.ReadDiffPairForChangeAsync(change);
        check(diffPair.OriginalText == "" && diffPair.ModifiedText == "# Title\n" && diffPair.CanEditModified,
            "ReadDiffPairForChangeAsync builds editable diff pair for untracked working tree file");

        WorkspaceFileService.DeletePath(root, "fs-tree-test");
    }

    private static void TestConflictMarkersAndFuzzySearch(Action<bool, string> check)
    {
        var markers = WorkspaceFileService.FindConflictMarkerLines("ok\n<<<<<<< HEAD\na\n=======\nb\n>>>>>>> main\n");
        check(markers.SequenceEqual([2, 4, 6]),
            "FindConflictMarkerLines locates all unresolved conflict markers accurately");

        var matches = WorkspaceFileService.FuzzyFilterPaths(
            ["src/App/MainWindow.xaml.cs", "src/Client/WorkspaceFileService.cs", "README.md"],
            "wfs");
        check(matches.Length == 1 && matches[0] == "src/Client/WorkspaceFileService.cs",
            "FuzzyFilterPaths matches subsequence queries accurately");
    }
}
