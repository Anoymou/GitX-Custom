using GitX.Client;

internal static class RepoAccentTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        TestDefaultPerRepositoryMode(check);
        TestFixedModeAndNormalization(check);
        TestLegacyJsonAndRoundTrip(root, check);
        TestPaletteNamesInBothLanguages(check);
        TestLiveStateTransitions(check);
    }

    private static void TestDefaultPerRepositoryMode(Action<bool, string> check)
    {
        var state = new WorkspaceState();
        check(state.RepoAccentMode == RepoAccent.PerRepositoryMode, "defaults to perRepository accent mode");
        check(state.FixedRepoAccentIndex == RepoAccent.DefaultFixedIndex, "defaults fixed accent index to cobalt blue (1)");
        check(state.ResolveRepoAccentIndex(0) == 0, "perRepository resolves index 0");
        check(state.ResolveRepoAccentIndex(5) == 5, "perRepository resolves index 5");
        check(state.ResolveRepoAccentIndex(-3) == 3, "perRepository normalizes negative index");
        check(state.ResolveRepoAccentIndex(11) == 3, "perRepository normalizes overflow index");
        check(RepoAccent.NormalizeIndex(int.MinValue) == 0, "NormalizeIndex handles int.MinValue safely");
    }

    private static void TestFixedModeAndNormalization(Action<bool, string> check)
    {
        var state = new WorkspaceState
        {
            RepoAccentMode = RepoAccent.FixedMode,
            FixedRepoAccentIndex = 10
        };
        check(state.ResolveRepoAccentIndex(0) == 2 && state.ResolveRepoAccentIndex(6) == 2,
            "fixed mode overrides all repository indices and normalizes overflow");
        check(state.ResolveRepoAccentIndex("Alpha") == state.ResolveRepoAccentIndex("Beta")
              && state.ResolveRepoAccentIndex("Alpha") == 2,
            "fixed mode resolves identical index for all repository names");

        state.FixedRepoAccentIndex = -5;
        check(state.ResolveRepoAccentIndex(0) == 5 && state.ResolveRepoAccentIndex(7) == 5,
            "fixed mode normalizes negative index");
    }

    private static void TestLegacyJsonAndRoundTrip(string root, Action<bool, string> check)
    {
        var dir = Path.Combine(root, ".git", "settings-repo-accent");
        Directory.CreateDirectory(dir);

        var legacyFile = Path.Combine(dir, "legacy.json");
        File.WriteAllText(legacyFile, "{}");
        var legacy = WorkspaceState.Load(legacyFile);
        check(legacy.RepoAccentMode == RepoAccent.PerRepositoryMode
              && legacy.FixedRepoAccentIndex == RepoAccent.DefaultFixedIndex,
            "legacy workspace.json defaults repo accent settings");

        legacy.SetFixedRepoAccentIndex(6);
        var savedFile = Path.Combine(dir, "saved.json");
        legacy.Save(savedFile);
        var reloaded = WorkspaceState.Load(savedFile);
        check(reloaded.RepoAccentMode == RepoAccent.FixedMode && reloaded.FixedRepoAccentIndex == 6,
            "workspace.json round-trips fixed repo accent settings");

        var outOfRangeFile = Path.Combine(dir, "out-of-range.json");
        File.WriteAllText(outOfRangeFile, """{"RepoAccentMode":"fixed","FixedRepoAccentIndex":-13}""");
        var outOfRange = WorkspaceState.Load(outOfRangeFile);
        check(outOfRange.RepoAccentMode == RepoAccent.FixedMode && outOfRange.FixedRepoAccentIndex == 5,
            "loading normalizes out-of-range FixedRepoAccentIndex");

        var invalidModeFile = Path.Combine(dir, "invalid-mode.json");
        File.WriteAllText(invalidModeFile, """{"RepoAccentMode":"unknown","FixedRepoAccentIndex":3}""");
        var invalidMode = WorkspaceState.Load(invalidModeFile);
        check(invalidMode.RepoAccentMode == RepoAccent.PerRepositoryMode,
            "loading normalizes invalid RepoAccentMode to perRepository");
    }

    private static void TestPaletteNamesInBothLanguages(Action<bool, string> check)
    {
        for (int idx = 0; idx < RepoAccent.PaletteCount; idx++)
        {
            var zh = RepoAccent.Name(idx, zh: true);
            var en = RepoAccent.Name(idx, zh: false);
            check(!string.IsNullOrEmpty(zh) && !string.IsNullOrEmpty(en) && zh != en,
                $"repo accent name {idx} is localized in Chinese and English");
        }
    }

    private static void TestLiveStateTransitions(Action<bool, string> check)
    {
        var state = new WorkspaceState();
        var hashA = RepoAccent.StableHashIndex("Alpha");
        var hashB = RepoAccent.StableHashIndex("Beta");
        check(state.ResolveRepoAccentIndex("Alpha") == hashA && state.ResolveRepoAccentIndex("Beta") == hashB,
            "initial state resolves per-repo hashed accent indices");

        state.SetFixedRepoAccentIndex(12);
        check(state.RepoAccentMode == RepoAccent.FixedMode && state.FixedRepoAccentIndex == 4,
            "SetFixedRepoAccentIndex enables fixed mode and normalizes index");
        check(state.ResolveRepoAccentIndex("Alpha") == 4 && state.ResolveRepoAccentIndex("Beta") == 4,
            "fixed mode applies normalized index to all repositories");

        state.SetRepoAccentMode(RepoAccent.PerRepositoryMode);
        check(state.RepoAccentMode == RepoAccent.PerRepositoryMode
              && state.ResolveRepoAccentIndex("Alpha") == hashA
              && state.ResolveRepoAccentIndex("Beta") == hashB,
            "switching back to perRepository restores individual repository colors");
    }
}
