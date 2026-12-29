using System.Text.Json;
using GitX.Client;

internal static class WindowsParityTests
{
    public static void Run(string root, Action<bool, string> check)
    {
        TestGroupRenameValidationAndPersistence(root, check);
        TestBranchSearchAndKeyboardNavigation(check);
        TestInterfaceLayoutModelAndPersistence(root, check);
    }

    private static void TestGroupRenameValidationAndPersistence(string root, Action<bool, string> check)
    {
        var dir = Path.Combine(root, ".git", "windows-parity-groups");
        Directory.CreateDirectory(dir);
        var stateFile = Path.Combine(dir, "workspace.json");

        var state = new WorkspaceState();
        state.AddGroup("Work");
        state.AddGroup("Tools");
        var repo = state.Remember(Path.Combine(root, "demo"));
        repo.Group = "Tools";
        state.CollapsedGroups.Add("Tools");

        check(state.HasGroup("work"), "HasGroup matches case-insensitively");
        check(state.HasGroup("  WORK  "), "HasGroup trims whitespace");
        check(state.HasGroup("work", excluding: "Tools"), "HasGroup keeps other groups when excluding");
        check(!state.HasGroup("tools", excluding: "Tools"), "HasGroup excludes the current group itself");
        check(!state.HasGroup("   "), "HasGroup ignores blank strings");

        check(state.TryRenameGroup("Tools", "   ") == GroupRenameOutcome.Empty
              && state.Groups.Contains("Tools"),
            "blank group rename target is rejected");

        check(state.TryRenameGroup("Tools", "  work  ") == GroupRenameOutcome.Duplicate
              && state.Groups.Count == 2
              && state.Groups.Contains("Work")
              && state.Groups.Contains("Tools")
              && repo.Group == "Tools"
              && state.CollapsedGroups.Contains("Tools"),
            "duplicate group rename is rejected without merging projects or collapsed state");

        check(state.TryRenameGroup("Tools", "Tools") == GroupRenameOutcome.Unchanged,
            "unchanged group name reports Unchanged");

        check(state.TryRenameGroup("Tools", "tools") == GroupRenameOutcome.Renamed
              && state.Groups.Contains("tools")
              && repo.Group == "tools"
              && state.CollapsedGroups.Contains("tools")
              && !state.CollapsedGroups.Contains("Tools"),
            "case-only rename on the same group succeeds and migrates metadata");

        check(state.TryRenameGroup("Work", "  Company Projects  ") == GroupRenameOutcome.Renamed,
            "valid rename trims surrounding whitespace");

        state.Save(stateFile);
        var reloaded = WorkspaceState.Load(stateFile);
        check(reloaded.Groups.Contains("Company Projects")
              && reloaded.Groups.Contains("tools")
              && reloaded.Projects.First().Group == "tools"
              && reloaded.CollapsedGroups.Contains("tools"),
            "renamed groups persist cleanly across save and load");
    }

    private static void TestBranchSearchAndKeyboardNavigation(Action<bool, string> check)
    {
        static BranchRef MakeBranch(string name, string? remote = null, bool current = false) =>
            new(
                remote == null ? $"refs/heads/{name}" : $"refs/remotes/{remote}/{name}",
                name,
                remote,
                "0123456789abcdef0123456789abcdef01234567",
                "subject",
                null,
                current);

        var main = MakeBranch("main", current: true);
        var localFeat = MakeBranch("feat/Demo");
        var other = MakeBranch("chore/cleanup");
        var remoteFeat = MakeBranch("feat/demo", remote: "origin");
        var catalog = new BranchCatalog(["origin"], [localFeat, main, other], [remoteFeat]);

        var filtered = BranchSearch.Filter(catalog, "  AT/DEMO ");
        check(filtered.Local.SequenceEqual([localFeat]) && filtered.Remote.SequenceEqual([remoteFeat]),
            "BranchSearch.Filter trims, ignores case, and splits local/remote groups");

        var qualified = BranchSearch.Filter(catalog, "origin/");
        check(qualified.Local.Length == 0 && qualified.Remote.SequenceEqual([remoteFeat]),
            "BranchSearch.Filter matches remote prefix labels");

        var empty = BranchSearch.Filter(catalog, "missing");
        check(empty.Local.Length == 0 && empty.Remote.Length == 0,
            "BranchSearch.Filter returns empty arrays when nothing matches");

        var cleared = BranchSearch.Filter(catalog, "");
        check(cleared.Local.SequenceEqual([main, localFeat, other]) && cleared.Remote.SequenceEqual([remoteFeat]),
            "BranchSearch.Filter keeps current local branch first and preserves group ordering");

        BranchRef[] matches = [main, localFeat, remoteFeat];
        check(BranchSearch.SubmitTarget(matches, "", null) == null,
            "SubmitTarget does nothing on empty query with no highlight");
        check(BranchSearch.SubmitTarget(matches, "   ", localFeat.FullRef) == localFeat,
            "SubmitTarget uses highlighted item even when query is blank");
        check(BranchSearch.SubmitTarget(matches, "feat", null) == main,
            "SubmitTarget defaults to first match for non-empty query");
        check(BranchSearch.SubmitTarget(matches, "feat", remoteFeat.FullRef) == remoteFeat,
            "SubmitTarget prefers explicit highlight over first match");
        check(BranchSearch.SubmitTarget(matches, "feat", "refs/heads/stale") == main,
            "SubmitTarget falls back to first match when highlight is stale on non-empty query");
        check(BranchSearch.SubmitTarget(matches, "", "refs/heads/stale") == null,
            "SubmitTarget returns null when highlight is stale on empty query");
        check(BranchSearch.SubmitTarget([], "missing", null) == null,
            "SubmitTarget returns null for empty match list");

        check(BranchSearch.StepHighlight([], null, 1) == null,
            "StepHighlight returns null for empty list");
        check(BranchSearch.StepHighlight(matches, null, 1) == main.FullRef,
            "StepHighlight selects first item when stepping down from none");
        check(BranchSearch.StepHighlight(matches, null, -1) == remoteFeat.FullRef,
            "StepHighlight selects last item when stepping up from none");
        check(BranchSearch.StepHighlight(matches, main.FullRef, 1) == localFeat.FullRef,
            "StepHighlight advances down");
        check(BranchSearch.StepHighlight(matches, main.FullRef, -1) == main.FullRef,
            "StepHighlight clamps at top boundary");
        check(BranchSearch.StepHighlight(matches, remoteFeat.FullRef, 1) == remoteFeat.FullRef,
            "StepHighlight clamps at bottom boundary");
        check(BranchSearch.StepHighlight(matches, remoteFeat.FullRef, -1) == localFeat.FullRef,
            "StepHighlight advances up");
    }

    private static void TestInterfaceLayoutModelAndPersistence(string root, Action<bool, string> check)
    {
        var dir = Path.Combine(root, ".git", "windows-parity-layout");
        Directory.CreateDirectory(dir);

        foreach (var json in new[] { "{}", """{"Layout":{"Preset":"future"},"Theme":"Dark"}""" })
        {
            var decoded = JsonSerializer.Deserialize<WorkspaceState>(json) ?? new();
            decoded.Layout.Normalize();
            check(decoded.Layout.Preset == InterfaceLayout.StandardPreset
                  && InterfaceLayout.AllMetrics.All(m => decoded.Layout.Get(m) == 100)
                  && Math.Abs(decoded.Layout.Title(16) - 16) < 0.001
                  && Math.Abs(decoded.Layout.Body(12) - 12) < 0.001
                  && Math.Abs(decoded.Layout.DetailGap(2.5) - 2.5) < 0.001
                  && Math.Abs(decoded.Layout.HistoryRowHeight - 36) < 0.001
                  && Math.Abs(decoded.Layout.CodeRowHeight - 22) < 0.001,
                "default and unknown layout presets preserve existing Windows measurements");
        }

        var layout = new InterfaceLayout();
        string[] orderedPresets =
        [
            InterfaceLayout.SmallPreset,
            InterfaceLayout.MediumPreset,
            InterfaceLayout.StandardPreset,
            InterfaceLayout.LargePreset
        ];
        foreach (var metric in InterfaceLayout.AllMetrics)
        {
            var values = orderedPresets.Select(p =>
            {
                layout.SelectPreset(p);
                return layout.Get(metric);
            }).ToArray();
            check(values.SequenceEqual(values.OrderBy(v => v)) && values.Distinct().Count() == 4,
                $"layout presets strictly increase for {metric}");
        }

        var fromSmall = new InterfaceLayout();
        fromSmall.SelectPreset(InterfaceLayout.SmallPreset);
        var baseline = fromSmall.Clone();
        fromSmall.SelectPreset(InterfaceLayout.CustomPreset);
        check(InterfaceLayout.AllMetrics.All(m => fromSmall.Get(m) == baseline.Get(m)),
            "entering custom copies the current preset values");
        fromSmall.Set(LayoutMetric.Body, 109);
        fromSmall.SelectPreset(InterfaceLayout.LargePreset);
        fromSmall.SelectPreset(InterfaceLayout.CustomPreset);
        check(fromSmall.Get(LayoutMetric.Body) == 109
              && fromSmall.Get(LayoutMetric.RowGap) == baseline.Get(LayoutMetric.RowGap),
            "custom edits survive switching to another preset and back");

        var compact = new InterfaceLayout();
        compact.Set(LayoutMetric.Subject, 85);
        compact.Set(LayoutMetric.HistoryGap, 50);
        check(compact.SubjectSize < 12.5
              && compact.HistoryRowHeight < 36
              && Math.Abs(compact.Detail(11) - 11) < 0.001
              && Math.Abs(compact.Body(12) - 12) < 0.001
              && Math.Abs(compact.Row(6) - 6) < 0.001
              && Math.Abs(compact.CodeRowHeight - 22) < 0.001,
            "commit subject and history spacing adjust independently of other metrics");

        var malformed = JsonSerializer.Deserialize<InterfaceLayout>(
            """{"Preset":"custom","Custom":{"subject":999,"historyGap":-5,"code":800,"codeGap":0,"unknown":123}}""")!;
        malformed.Normalize();
        check(malformed.Get(LayoutMetric.Subject) == 125
              && malformed.Get(LayoutMetric.HistoryGap) == 40
              && malformed.Get(LayoutMetric.Detail) == 100
              && !malformed.Custom.ContainsKey("unknown")
              && malformed.HistoryRowHeight >= malformed.SubjectSize * 1.5
              && malformed.CodeRowHeight >= malformed.CodeSize * 1.35,
            "malformed layout scales are clamped and keep rows tall enough for large text");

        var stateFile = Path.Combine(dir, "workspace-layout.json");
        var state = new WorkspaceState();
        state.Layout.Set(LayoutMetric.Detail, 90);
        state.Layout.Set(LayoutMetric.DetailGap, 58);
        state.Layout.SelectPreset(InterfaceLayout.MediumPreset);
        state.Save(stateFile);
        var restored = WorkspaceState.Load(stateFile);
        check(restored.Layout.Preset == InterfaceLayout.MediumPreset,
            "persisted layout restores active preset");
        restored.Layout.SelectPreset(InterfaceLayout.CustomPreset);
        check(restored.Layout.Get(LayoutMetric.Detail) == 90
              && restored.Layout.Get(LayoutMetric.DetailGap) == 58,
            "persisted layout restores custom values after switching presets");

        foreach (var preset in InterfaceLayout.Presets)
        {
            var zh = InterfaceLayout.PresetTitle(preset, zh: true);
            var en = InterfaceLayout.PresetTitle(preset, zh: false);
            check(!string.IsNullOrEmpty(zh) && !string.IsNullOrEmpty(en) && zh != en,
                $"layout preset {preset} is localized");
        }
        foreach (var metric in InterfaceLayout.AllMetrics)
        {
            var zh = InterfaceLayout.MetricTitle(metric, zh: true);
            var en = InterfaceLayout.MetricTitle(metric, zh: false);
            check(!string.IsNullOrEmpty(zh) && !string.IsNullOrEmpty(en) && zh != en,
                $"layout metric {metric} is localized");
        }
    }
}
