using System.Diagnostics;
using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private enum MergeBadgeStyle
    {
        Branch,
        Compact,
        Graph,
        Rail
    }

    private Dictionary<string, BranchMerge> mergeByBranch = new(StringComparer.Ordinal);
    private VirtualMergeLayout mergeLayout = VirtualMergeLayout.Empty;
    private bool mergeInsightsLoading;
    private bool mergeRefreshPending;
    private bool mergeInsightsOffline;
    private bool revealHiddenMergedBranches;
    private int mergeInsightsGeneration;
    private CancellationTokenSource? mergeInsightsCts;
    private BranchCatalog? cachedBranchCatalog;
    private Worktree[] cachedWorktrees = [];
    private string? cachedOriginUrl;

    private static Color VirtualMergeTint(bool dark) =>
        dark ? Color.FromArgb(255, 0x22, 0xD3, 0xEE) : Color.FromArgb(255, 0x08, 0x7F, 0x86);

    private void ResetMergeInsights()
    {
        mergeInsightsCts?.Cancel();
        mergeInsightsCts = null;
        mergeRefreshPending = false;
        mergeInsightsGeneration++;
        mergeByBranch = new Dictionary<string, BranchMerge>(StringComparer.Ordinal);
        mergeLayout = VirtualMergeLayout.Empty;
        mergeInsightsLoading = false;
        mergeInsightsOffline = false;
        revealHiddenMergedBranches = false;
        cachedBranchCatalog = null;
        cachedWorktrees = [];
        cachedOriginUrl = null;
    }

    private async Task LoadMergeInsightsAsync(Repository currentRepo, bool forceRefresh = false,
        BranchSnapshot? branches = null, bool background = false)
    {
        if (currentRepo != repo || lifetime.IsCancellationRequested) return;
        // Let a foreground analysis finish, then read the latest refs once.
        if (background && mergeInsightsLoading)
        {
            mergeRefreshPending = true;
            return;
        }
        mergeRefreshPending = false;
        mergeInsightsCts?.Cancel();
        mergeInsightsCts = null;
        int token = ++mergeInsightsGeneration;

        if (!State.MergeDisplay.Enabled)
        {
            mergeLayout = VirtualMergeLayout.Empty;
            mergeInsightsLoading = false;
            mergeInsightsOffline = false;
            if (repo == currentRepo) ApplyMergeInsights(new(StringComparer.Ordinal));
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        mergeInsightsCts = cts;
        var ct = cts.Token;
        bool wasOffline = mergeInsightsOffline;
        bool wasLoading = mergeInsightsLoading;
        mergeInsightsLoading = !background;
        if (wasLoading != mergeInsightsLoading) DrawBranchesView();

        try
        {
            var catalog = branches?.Catalog ?? await currentRepo.Branches(ct);
            var trees = branches?.Trees ?? await currentRepo.Worktrees(ct);
            var origin = await currentRepo.OriginUrl(ct);
            if (ct.IsCancellationRequested || repo != currentRepo || mergeInsightsGeneration != token) return;

            cachedBranchCatalog = catalog;
            cachedWorktrees = trees;
            cachedOriginUrl = origin;

            var native = await currentRepo.NativeMergedBranches(catalog, ct);
            if (ct.IsCancellationRequested || repo != currentRepo || mergeInsightsGeneration != token) return;

            if (State.MergeDisplay.Github && GitHubProject.Parse(origin) is { } project)
            {
                // Keep existing PR badges while the next analysis is in flight.
                if (mergeByBranch.Count == 0) ApplyMergeInsights(native);
                var response = await GitHubMergeRecords.Shared.LoadAsync(project, forceRefresh, ct);
                if (ct.IsCancellationRequested || repo != currentRepo || mergeInsightsGeneration != token) return;

                var analyzed = await currentRepo.AnalyzeMergedBranches(catalog, response.Records, native, ct);
                if (ct.IsCancellationRequested || repo != currentRepo || mergeInsightsGeneration != token) return;

                mergeInsightsOffline = response.Offline;
                ApplyMergeInsights(analyzed);
            }
            else
            {
                mergeInsightsOffline = false;
                ApplyMergeInsights(native);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (mergeInsightsGeneration == token && repo == currentRepo)
                mergeInsightsOffline = true;
        }
        finally
        {
            if (mergeInsightsGeneration == token)
            {
                mergeInsightsCts = null;
                mergeInsightsLoading = false;
                if (repo == currentRepo && (!background || wasOffline != mergeInsightsOffline))
                    DrawBranchesView();
                if (mergeRefreshPending && !ct.IsCancellationRequested && repo == currentRepo)
                    _ = LoadMergeInsightsAsync(currentRepo, background: true);
            }
        }
    }

    private void ApplyMergeInsights(Dictionary<string, BranchMerge> next)
    {
        if (next.Count == mergeByBranch.Count && next.All(p => mergeByBranch.GetValueOrDefault(p.Key) == p.Value))
            return;
        mergeByBranch = next;
        RefreshMergeInsightViews();
    }

    private void RefreshMergeInsightViews()
    {
        if (repo == null || topMode != "workspace") return;
        if (branchDrawerVisible && branchSnapshot != null) DrawBranchDrawer(repo, branchSnapshot);
        if (workspaceTab == "branches") DrawBranchesView();
        else if (workspaceTab == "history") Populate(preserveDetails: true);
    }

    private void OnMergeDisplayOptionsChanged(bool reloadInsights)
    {
        revealHiddenMergedBranches = false;
        if (repo == null) return;
        RefreshMergeInsightViews();
        if (reloadInsights) _ = LoadMergeInsightsAsync(repo);
    }

    private static string MergeStateTitle(BranchMerge info) => info.State switch
    {
        BranchMergeState.Merged => info.Record == null ? T("已包含", "Included") : T("已合并", "Merged"),
        BranchMergeState.Advanced => T("合并后有新提交", "New commits since merge"),
        _ => T("待核实", "Unverified")
    };

    private string MergeBadgeSummary(BranchMerge info, MergeBadgeStyle style)
    {
        var parts = new List<string>();
        if (style == MergeBadgeStyle.Branch) parts.Add(MergeStateTitle(info));
        if (State.MergeDisplay.Methods && info.Method is not (BranchMergeMethod.Unspecified or BranchMergeMethod.Native))
            parts.Add(info.MethodLabel);
        if (State.MergeDisplay.Numbers && info.Record is { } pr)
            parts.Add($"#{pr.Number}");
        return parts.Count == 0 ? MergeStateTitle(info) : string.Join(" · ", parts);
    }

    private string MergeBadgeHint(BranchMerge info)
    {
        if (info.Record is not { } pr)
            return T($"Git 已确认此分支的提交包含在 {info.Target} 中",
                $"Git confirms this branch is reachable from {info.Target}");

        var lines = new List<string>
        {
            $"{MergeStateTitle(info)} · {info.MethodLabel} #{pr.Number}",
            $"{pr.Source} → {pr.Target}",
            $"{pr.Head[..7]} → {pr.Result[..7]}"
        };
        if (info.CommitCount is { } count)
            lines.Add(T($"原始提交数 {count}", $"Original commits {count}"));
        if (info.IsVirtual && State.MergeDisplay.Lines)
            lines.Add(T("虚线表示 PR 关联，点击查看详情", "Dashed PR link · click for details"));
        return string.Join("\n", lines);
    }

    private static string MergeStateGlyph(BranchMergeState state) => state switch
    {
        BranchMergeState.Merged => "\uE930",
        BranchMergeState.Advanced => "\uE74A",
        _ => "\uE897"
    };

    private string MergeAdvice(BranchMerge info, string? branchName)
    {
        var name = branchName ?? info.Record?.Source;
        if (info.State != BranchMergeState.Merged || string.IsNullOrEmpty(name))
            return T("请保留分支，先检查未合并的工作。", "Keep the branch and review the outstanding work.");

        if (cachedWorktrees.Any(t => t.Occupies(name)))
            return T("工作树仍在使用该分支。清理前请检查工作树状态和本地提交。",
                "A worktree uses this branch. Review its changes and local commits before cleanup.");

        return T("如已完成开发，可在核对本地提交与工作树后手动清理。",
            "If finished, review local commits and worktrees before manual cleanup.");
    }

    private FrameworkElement BuildMergeBadge(BranchMerge info, MergeBadgeStyle style, string? branchName = null, double? railHeight = null)
    {
        var dark = IsDark;
        var hint = MergeBadgeHint(info);
        var tint = info.State == BranchMergeState.Merged
            ? VirtualMergeTint(dark)
            : Color.FromArgb(255, 0xF5, 0x9E, 0x0B);

        var flyout = new Flyout();
        flyout.Opening += (_, _) => flyout.Content = BuildMergeDetailsContent(info, branchName, flyout);
        flyout.Closed += (_, _) => flyout.Content = null;

        Button btn;
        switch (style)
        {
            case MergeBadgeStyle.Rail:
                double h = railHeight ?? UI.HistoryRowHeight;
                btn = new Button
                {
                    Width = 12,
                    Height = h,
                    Padding = new Thickness(0),
                    Background = GitXPalette.TransparentBrush,
                    BorderThickness = new Thickness(0),
                    Content = new Border { Width = 12, Height = h, Background = GitXPalette.TransparentBrush }
                };
                break;

            case MergeBadgeStyle.Compact:
                var iconColor = info.State == BranchMergeState.Merged
                    ? GitXPalette.ChangeColor('A', dark)
                    : Color.FromArgb(255, 0xF5, 0x9E, 0x0B);
                btn = new Button
                {
                    Padding = new Thickness(3, 1, 3, 1),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(6),
                    Background = GitXPalette.TransparentBrush,
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new FontIcon
                    {
                        Glyph = MergeStateGlyph(info.State),
                        FontSize = 11,
                        Foreground = GitXPalette.GetBrush(iconColor)
                    }
                };
                break;

            default:
                var bg = Color.FromArgb(dark ? (byte)46 : (byte)26, tint.R, tint.G, tint.B);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new FontIcon
                {
                    Glyph = MergeStateGlyph(info.State),
                    FontSize = 10,
                    Foreground = GitXPalette.GetBrush(tint),
                    VerticalAlignment = VerticalAlignment.Center
                });
                row.Children.Add(new TextBlock
                {
                    Text = MergeBadgeSummary(info, style),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = GitXPalette.GetBrush(tint),
                    VerticalAlignment = VerticalAlignment.Center
                });
                btn = new Button
                {
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    MinWidth = 0,
                    MinHeight = 0,
                    CornerRadius = new CornerRadius(6),
                    Background = GitXPalette.GetBrush(bg),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = row
                };
                break;
        }

        btn.Flyout = flyout;
        ToolTipService.SetToolTip(btn, hint);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, hint);
        return btn;
    }

    private UIElement BuildMergeDetailsContent(BranchMerge info, string? branchName, Flyout flyout)
    {
        var dark = IsDark;
        var tint = info.State == BranchMergeState.Merged
            ? VirtualMergeTint(dark)
            : Color.FromArgb(255, 0xF5, 0x9E, 0x0B);

        var stack = new StackPanel { Spacing = 8, Width = 310 };
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new FontIcon
        {
            Glyph = MergeStateGlyph(info.State),
            FontSize = 14,
            Foreground = GitXPalette.GetBrush(tint),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Text = MergeStateTitle(info),
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = GitXPalette.TextPrimary(dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(header);

        if (info.Record is { } pr)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"{pr.Source} → {pr.Target}",
                FontFamily = GitXPalette.MonoFont,
                FontSize = 12,
                Foreground = GitXPalette.TextPrimary(dark),
                TextWrapping = TextWrapping.Wrap
            });
            var date = pr.MergedAt.Length >= 10 ? pr.MergedAt[..10] : pr.MergedAt;
            stack.Children.Add(new TextBlock
            {
                Text = $"{info.MethodLabel} #{pr.Number}  ·  {date}",
                FontSize = 12,
                Foreground = GitXPalette.TextPrimary(dark)
            });
            if (info.CommitCount is { } count)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = T($"合并时包含 {count} 个提交", $"Original commits: {count}"),
                    FontSize = 11.5,
                    Foreground = GitXPalette.TextSecondary(dark)
                });
            }
            stack.Children.Add(new TextBlock
            {
                Text = $"{pr.Head[..10]} → {pr.Result[..10]}",
                FontFamily = GitXPalette.MonoFont,
                FontSize = 11.5,
                Foreground = GitXPalette.TextPrimary(dark),
                IsTextSelectionEnabled = true
            });
            if (info.IsVirtual && State.MergeDisplay.Lines)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = T("虚线连接 PR 来源和合并结果，不改变 Git 父子关系。",
                        "The dashed line links the PR head and result without changing Git ancestry."),
                    FontSize = 11.5,
                    Foreground = GitXPalette.TextSecondary(dark),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            else if (info.State == BranchMergeState.Unverified)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = T("当前分支或目标历史与 PR 记录无法核对。请先抓取并检查分支。",
                        "The branch or target history could not be verified. Fetch and review the refs."),
                    FontSize = 11.5,
                    Foreground = GitXPalette.TextSecondary(dark),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            if (mergeInsightsOffline)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = T("正在使用本地缓存的 PR 记录", "Using cached PR data"),
                    FontSize = 11,
                    Foreground = GitXPalette.TextSecondary(dark)
                });
            }

            var actions = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 2, 0, 0) };
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var openBtn = new Button
            {
                Content = T("查看 PR", "Open PR"),
                FontSize = 11.5,
                Padding = new Thickness(8, 3, 8, 3),
                CornerRadius = new CornerRadius(6),
                Background = GitXPalette.TransparentBrush,
                Foreground = GitXPalette.AccentBrush(dark),
                BorderThickness = new Thickness(0)
            };
            openBtn.Click += (_, _) =>
            {
                if (pr.Url.StartsWith("https://github.com/", StringComparison.Ordinal))
                {
                    try { Process.Start(new ProcessStartInfo(pr.Url) { UseShellExecute = true }); }
                    catch (Exception ex) { Notice.Text = ex.Message; }
                }
            };
            actions.Children.Add(openBtn);

            if (info.State != BranchMergeState.Unverified)
            {
                var compareBtn = new Button
                {
                    Content = T("查看代码差异", "Compare Changes"),
                    FontSize = 11.5,
                    Padding = new Thickness(10, 4, 10, 4),
                    CornerRadius = new CornerRadius(7),
                    Background = GitXPalette.PillBrush(dark),
                    BorderThickness = new Thickness(0)
                };
                compareBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await Execute(() => ShowCompareResult(
                        new CompareEndpoint("commit", pr.Head, pr.Head[..10]),
                        new CompareEndpoint("commit", pr.Result, pr.Result[..10]),
                        false));
                };
                Grid.SetColumn(compareBtn, 2);
                actions.Children.Add(compareBtn);
            }
            stack.Children.Add(actions);
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = MergeBadgeHint(info),
                FontSize = 12,
                Foreground = GitXPalette.TextPrimary(dark),
                TextWrapping = TextWrapping.Wrap
            });
        }

        stack.Children.Add(new Border
        {
            Height = 1,
            Background = GitXPalette.BorderBrush(dark),
            Margin = new Thickness(0, 2, 0, 2)
        });
        stack.Children.Add(new TextBlock
        {
            Text = MergeAdvice(info, branchName),
            FontSize = 11.5,
            Foreground = GitXPalette.TextSecondary(dark),
            TextWrapping = TextWrapping.Wrap
        });

        return stack;
    }
}
