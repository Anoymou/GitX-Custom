using GitX.Client;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private readonly HashSet<string> selectedDiffLineKeys = new(StringComparer.Ordinal);
    private readonly HashSet<Border> wiredUnifiedBorders = [];
    private DiffLine[] currentChangeDiffLines = [];
    private DiffLine[] currentCommitDiffLines = [];
    private bool unifiedEventsWired;
    private bool currentUnifiedInteractive;
    private Change? currentUnifiedChange;
    private Action? refreshSideBySideHighlights;
    private ScrollViewer? changeSplitScroll;

    private bool IsSideBySideDiff => string.Equals(State.DiffStyle, "sideBySide", StringComparison.OrdinalIgnoreCase);

    private void ToggleDiffStyle(string style)
    {
        if (State.DiffStyle == style) return;
        State.DiffStyle = style;
        selectedDiffLineKeys.Clear();
        Save();
        if (changesEditorHost is { IsInitialized: true } && ShouldUseMonacoForChanges && !changesFullCodeMode)
            changesEditorHost.SetDiffSideBySide(IsSideBySideDiff);
        else
            RenderCurrentChangeDiffSurface();

        if (commitEditorHost is { IsInitialized: true } && ShouldUseMonacoForCommit && !currentCommitPreviewIsTree)
            commitEditorHost.SetDiffSideBySide(IsSideBySideDiff);
        else
            RenderCurrentCommitDiffSurface();

        UpdateDiffStyleButtons();
    }

    private void UpdateDiffStyleButtons()
    {
        var dark = IsDark;
        bool sbs = IsSideBySideDiff;
        void StylePair(Button unifiedBtn, Button sbsBtn)
        {
            unifiedBtn.Content = T("统一视图", "Unified");
            sbsBtn.Content = T("左右分栏", "Side-by-Side");
            unifiedBtn.Background = !sbs ? GitXPalette.CardBrush(dark) : GitXPalette.TransparentBrush;
            unifiedBtn.Foreground = !sbs ? GitXPalette.TextPrimary(dark) : GitXPalette.TextSecondary(dark);
            unifiedBtn.FontWeight = !sbs ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            sbsBtn.Background = sbs ? GitXPalette.CardBrush(dark) : GitXPalette.TransparentBrush;
            sbsBtn.Foreground = sbs ? GitXPalette.TextPrimary(dark) : GitXPalette.TextSecondary(dark);
            sbsBtn.FontWeight = sbs ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
        StylePair(DiffUnifiedBtn, DiffSideBySideBtn);
        StylePair(CommitDiffUnifiedBtn, CommitDiffSideBySideBtn);
    }

    private void DiffUnifiedClicked(object sender, RoutedEventArgs args) => ToggleDiffStyle("unified");
    private void DiffSideBySideClicked(object sender, RoutedEventArgs args) => ToggleDiffStyle("sideBySide");

    private void UpdateLineSelectionBar()
    {
        var change = selectedChange;
        bool canAct = changesViewMode == "staging"
            && change != null
            && !change.Conflict
            && change.Code != '?'
            && selectedDiffLineKeys.Count > 0;

        if (!canAct || change == null)
        {
            LineSelectionBar.Visibility = Visibility.Collapsed;
            LineSelectionBar.Child = null;
            return;
        }

        var dark = IsDark;
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = T($"已选 {selectedDiffLineKeys.Count} 行变更", $"{selectedDiffLineKeys.Count} changed line(s) selected"),
            FontSize = 11.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = GitXPalette.AccentBrush(dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(label);

        if (change.Staged)
        {
            var unstageBtn = new Button
            {
                Content = T("取消暂存选中行", "Unstage Lines"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11,
                Background = GitXPalette.GetBrush(Color.FromArgb(dark ? (byte)46 : (byte)28, 0xF5, 0x9E, 0x0B)),
                Foreground = GitXPalette.GetBrush(Color.FromArgb(255, 0xD9, 0x77, 0x06)),
                BorderThickness = new Thickness(0)
            };
            unstageBtn.Click += async (_, _) => await ApplySelectedLinesUiAsync(change, discard: false);
            Grid.SetColumn(unstageBtn, 2);
            row.Children.Add(unstageBtn);
        }
        else
        {
            var discardBtn = new Button
            {
                Content = T("回滚选中行", "Discard Lines"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11,
                Background = GitXPalette.ChangeSoftBrush('U', dark),
                Foreground = GitXPalette.ChangeBrush('U', dark),
                BorderThickness = new Thickness(0)
            };
            discardBtn.Click += async (_, _) => await ApplySelectedLinesUiAsync(change, discard: true);
            Grid.SetColumn(discardBtn, 1);
            row.Children.Add(discardBtn);

            var stageBtn = new Button
            {
                Content = T("暂存选中行", "Stage Lines"),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 11,
                Background = GitXPalette.ChangeSoftBrush('A', dark),
                Foreground = GitXPalette.ChangeBrush('A', dark),
                BorderThickness = new Thickness(0)
            };
            stageBtn.Click += async (_, _) => await ApplySelectedLinesUiAsync(change, discard: false);
            Grid.SetColumn(stageBtn, 2);
            row.Children.Add(stageBtn);
        }

        var clearBtn = new Button
        {
            Content = "×",
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 12,
            Background = GitXPalette.PillBrush(dark),
            BorderThickness = new Thickness(0)
        };
        clearBtn.Click += (_, _) =>
        {
            selectedDiffLineKeys.Clear();
            UpdateLineSelectionBar();
            if (IsSideBySideDiff && refreshSideBySideHighlights != null)
                refreshSideBySideHighlights();
            else
                RefreshUnifiedVisibleSelection();
        };
        Grid.SetColumn(clearBtn, 3);
        row.Children.Add(clearBtn);

        LineSelectionBar.Background = GitXPalette.AccentSoftBrush(dark);
        LineSelectionBar.BorderBrush = GitXPalette.AccentBrush(dark);
        LineSelectionBar.BorderThickness = new Thickness(0, 0, 0, 1);
        LineSelectionBar.Padding = new Thickness(10, 6, 10, 6);
        LineSelectionBar.Child = row;
        LineSelectionBar.Visibility = Visibility.Visible;
    }

    private async Task ApplySelectedLinesUiAsync(Change change, bool discard, HashSet<string>? explicitKeys = null)
    {
        if (repo == null) return;
        var keys = explicitKeys ?? selectedDiffLineKeys.ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return;
        if (discard)
        {
            bool confirmed = await Ask(
                T($"确认回滚选中的 {keys.Count} 行变更？", $"Discard {keys.Count} selected line(s)?"),
                Note(change.Path + "\n" + T("此操作将永久丢弃工作区中选中的修改行。", "Selected line changes will be permanently discarded from the working tree.")),
                T("确认回滚", "Discard Lines"));
            if (!confirmed) return;
        }
        selectedDiffLineKeys.Clear();
        await Execute(async () =>
        {
            await repo.ApplySelectedLinesAsync(change, keys, discard, lifetime.Token);
            await Load(repo);
        });
    }

    private void RenderCurrentChangeDiffSurface()
    {
        UpdateLineSelectionBar();
        var lines = currentChangeDiffLines;
        var change = selectedChange;
        if (lines.Length == 0 || change == null)
        {
            currentUnifiedInteractive = false;
            currentUnifiedChange = null;
            refreshSideBySideHighlights = null;
            changeSplitScroll = null;
            Lines.ItemsSource = null;
            SideBySideDiffHost.Children.Clear();
            SideBySideDiffHost.Visibility = Visibility.Collapsed;
            DiffScroll.Visibility = Visibility.Collapsed;
            return;
        }

        bool isInteractive = changesViewMode == "staging" && !change.Conflict && change.Code != '?';
        currentUnifiedInteractive = isInteractive;
        currentUnifiedChange = change;

        if (IsSideBySideDiff)
        {
            DiffScroll.Visibility = Visibility.Collapsed;
            SideBySideDiffHost.Visibility = Visibility.Visible;
            SideBySideDiffHost.Children.Clear();
            SideBySideDiffHost.Children.Add(BuildSideBySideDiffGrid(
                lines,
                isInteractive,
                selectedDiffLineKeys,
                onToggleKey: key =>
                {
                    if (!selectedDiffLineKeys.Add(key)) selectedDiffLineKeys.Remove(key);
                    UpdateLineSelectionBar();
                    refreshSideBySideHighlights?.Invoke();
                },
                onContextAction: (targetChange, keys, discard) => ApplySelectedLinesUiAsync(targetChange, discard, keys),
                activeChange: change));
        }
        else
        {
            refreshSideBySideHighlights = null;
            changeSplitScroll = null;
            EnsureUnifiedDiffEvents();
            SideBySideDiffHost.Visibility = Visibility.Collapsed;
            SideBySideDiffHost.Children.Clear();
            DiffScroll.Visibility = Visibility.Visible;
            Lines.ItemsSource = lines.Select(l => new LineItem(l)).ToArray();
        }
    }

    private void RenderCurrentCommitDiffSurface()
    {
        var lines = currentCommitDiffLines;
        if (lines.Length == 0)
        {
            CommitDiffLines.ItemsSource = null;
            CommitSideBySideHost.Children.Clear();
            CommitSideBySideHost.Visibility = Visibility.Collapsed;
            CommitDiffScroll.Visibility = Visibility.Collapsed;
            return;
        }

        if (IsSideBySideDiff)
        {
            CommitDiffScroll.Visibility = Visibility.Collapsed;
            CommitSideBySideHost.Visibility = Visibility.Visible;
            CommitSideBySideHost.Children.Clear();
            CommitSideBySideHost.Children.Add(BuildSideBySideDiffGrid(lines, interactive: false, selectedKeys: null, null, null, null));
        }
        else
        {
            CommitSideBySideHost.Visibility = Visibility.Collapsed;
            CommitSideBySideHost.Children.Clear();
            CommitDiffScroll.Visibility = Visibility.Visible;
            CommitDiffLines.ItemsSource = lines.Select(l => new LineItem(l)).ToArray();
        }
    }

    private void EnsureUnifiedDiffEvents()
    {
        if (unifiedEventsWired) return;
        unifiedEventsWired = true;
        Lines.ElementPrepared += (_, args) =>
        {
            if (args.Element is not Border border) return;
            WireUnifiedBorderOnce(border);
            ApplyUnifiedElementStyle(border, args.Index);
        };
        Lines.ElementClearing += (_, args) =>
        {
            if (args.Element is Border border) border.Tag = null;
        };
    }

    private void WireUnifiedBorderOnce(Border border)
    {
        if (!wiredUnifiedBorders.Add(border)) return;
        border.Tapped += (_, _) =>
        {
            if (!currentUnifiedInteractive || border.Tag is not int idx) return;
            if (idx < 0 || idx >= currentChangeDiffLines.Length) return;
            var line = currentChangeDiffLines[idx];
            if (!DiffTools.IsChangeLine(line)) return;
            var key = DiffTools.LineKey(line);
            if (!selectedDiffLineKeys.Add(key)) selectedDiffLineKeys.Remove(key);
            UpdateLineSelectionBar();
            ApplyUnifiedElementStyle(border, idx);
        };
        border.ContextFlyout = LazyMenu(m =>
        {
            if (!currentUnifiedInteractive || currentUnifiedChange is not Change change || border.Tag is not int idx) return;
            if (idx < 0 || idx >= currentChangeDiffLines.Length) return;
            var line = currentChangeDiffLines[idx];
            if (DiffTools.IsChangeLine(line))
            {
                var key = DiffTools.LineKey(line);
                if (!selectedDiffLineKeys.Contains(key))
                {
                    selectedDiffLineKeys.Add(key);
                    UpdateLineSelectionBar();
                    ApplyUnifiedElementStyle(border, idx);
                }
                if (change.Staged)
                {
                    Entry(m, T($"取消暂存选中行 ({selectedDiffLineKeys.Count})", $"Unstage Selected ({selectedDiffLineKeys.Count})"),
                        () => ApplySelectedLinesUiAsync(change, discard: false));
                }
                else
                {
                    Entry(m, T($"暂存选中行 ({selectedDiffLineKeys.Count})", $"Stage Selected ({selectedDiffLineKeys.Count})"),
                        () => ApplySelectedLinesUiAsync(change, discard: false));
                    Entry(m, T($"回滚选中行 ({selectedDiffLineKeys.Count})", $"Discard Selected ({selectedDiffLineKeys.Count})"),
                        () => ApplySelectedLinesUiAsync(change, discard: true));
                }
                m.Items.Add(new MenuFlyoutSeparator());
            }
            Entry(m, T("复制此行内容", "Copy line"), () =>
            {
                var pkg = new DataPackage();
                pkg.SetText(line.Text);
                Clipboard.SetContent(pkg);
                return Task.CompletedTask;
            });
        });
    }

    private void ApplyUnifiedElementStyle(Border border, int index)
    {
        border.Tag = index;
        if (index < 0 || index >= currentChangeDiffLines.Length) return;
        var line = currentChangeDiffLines[index];
        var dark = IsDark;
        bool isChange = currentUnifiedInteractive && DiffTools.IsChangeLine(line);
        bool isSelected = isChange && selectedDiffLineKeys.Contains(DiffTools.LineKey(line));
        border.Background = isSelected
            ? GitXPalette.AccentSoftBrush(dark)
            : new LineItem(line).Fill ?? GitXPalette.TransparentBrush;
        border.BorderBrush = isSelected ? GitXPalette.AccentBrush(dark) : GitXPalette.TransparentBrush;
        border.BorderThickness = isSelected ? new Thickness(2, 0, 0, 0) : new Thickness(0);
        if (border.Child is TextBlock tb)
            tb.IsTextSelectionEnabled = !isChange;
    }

    private void RefreshUnifiedVisibleSelection()
    {
        for (int i = 0; i < currentChangeDiffLines.Length; i++)
        {
            if (Lines.TryGetElement(i) is Border border)
                ApplyUnifiedElementStyle(border, i);
        }
    }

    /// <summary>
    /// Builds a three-pane synchronized side-by-side diff control:
    /// Left code pane (scrollable X/Y, vertical bar hidden) | Fixed 88px dual line-number gutter | Right code pane (primary scrollbars).
    /// </summary>
    private Grid BuildSideBySideDiffGrid(
        DiffLine[] lines,
        bool interactive,
        HashSet<string>? selectedKeys,
        Action<string>? onToggleKey,
        Func<Change, HashSet<string>, bool, Task>? onContextAction,
        Change? activeChange)
    {
        var dark = IsDark;
        var rows = DiffTools.BuildSideBySide(lines);

        var addedBg = GitXPalette.GetBrush(Color.FromArgb(44, 16, 185, 129));
        var removedBg = GitXPalette.GetBrush(Color.FromArgb(44, 239, 68, 68));
        var headerBg = GitXPalette.GetBrush(Color.FromArgb(30, 59, 130, 246));
        var emptyBg = GitXPalette.GetBrush(dark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(10, 0, 0, 0));
        var selectedBg = GitXPalette.AccentSoftBrush(dark);
        var dividerBrush = GitXPalette.BorderBrush(dark);

        var leftPanel = new StackPanel();
        var gutterPanel = new StackPanel();
        var rightPanel = new StackPanel();
        var highlightUpdaters = new List<Action>();

        double rowHeight = UI.CodeRowHeight;
        double codeFont = UI.CodeSize;
        double gutterFont = Math.Max(9.0, Math.Round(codeFont - 1.0, 1));
        double headerHeight = Math.Max(rowHeight + 4.0, UI.Detail(11.5) + 12.0);

        foreach (var row in rows)
        {
            if (row.IsHeader)
            {
                var headerText = row.Left?.Text ?? row.Right?.Text ?? "";
                if (row.Left?.Kind == "truncated") headerText = T("仅显示前 6000 行", "Showing the first 6,000 lines");
                leftPanel.Children.Add(new Border
                {
                    Height = headerHeight, Background = headerBg, Padding = new Thickness(8, 0, 8, 0),
                    Child = new TextBlock { Text = headerText, FontFamily = GitXPalette.MonoFont, FontSize = Math.Max(9.5, Math.Round(codeFont - 0.5, 1)), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GitXPalette.TextSecondary(dark), VerticalAlignment = VerticalAlignment.Center }
                });
                gutterPanel.Children.Add(new Border { Height = headerHeight, Background = headerBg });
                rightPanel.Children.Add(new Border { Height = headerHeight, Background = headerBg });
                continue;
            }

            bool leftSelected = interactive && selectedKeys != null && row.Left?.Kind == "deletion" && selectedKeys.Contains(DiffTools.LineKey(row.Left));
            bool rightSelected = interactive && selectedKeys != null && row.Right?.Kind == "addition" && selectedKeys.Contains(DiffTools.LineKey(row.Right));

            Brush SideBg(DiffLine? l, bool sel) => l == null ? emptyBg
                : sel ? selectedBg
                : l.Kind switch { "addition" => addedBg, "deletion" => removedBg, _ => GitXPalette.TransparentBrush };

            // Left code cell
            var leftPrefix = row.Left == null ? "" : row.Left.Kind == "deletion" ? "− " : "  ";
            var leftBorder = new Border
            {
                Height = rowHeight,
                Background = SideBg(row.Left, leftSelected),
                Padding = new Thickness(6, 0, 14, 0),
                Child = new TextBlock
                {
                    Text = row.Left == null ? "" : leftPrefix + row.Left.Text,
                    FontFamily = GitXPalette.MonoFont,
                    FontSize = codeFont,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextSelectionEnabled = !interactive
                }
            };

            // Center fixed dual line-number gutter cell
            var gutterRow = new Grid { Height = rowHeight };
            gutterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gutterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            gutterRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var leftNumBorder = new Border
            {
                Background = SideBg(row.Left, leftSelected),
                Padding = new Thickness(0, 0, 5, 0),
                Child = new TextBlock
                {
                    Text = row.Left?.Old?.ToString() ?? "",
                    FontFamily = GitXPalette.MonoFont, FontSize = gutterFont,
                    Foreground = GitXPalette.TextSecondary(dark),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            gutterRow.Children.Add(leftNumBorder);
            var centerLine = new Border { Background = dividerBrush };
            Grid.SetColumn(centerLine, 1);
            gutterRow.Children.Add(centerLine);
            var rightNum = new Border
            {
                Background = SideBg(row.Right, rightSelected),
                Padding = new Thickness(0, 0, 5, 0),
                Child = new TextBlock
                {
                    Text = row.Right?.New?.ToString() ?? "",
                    FontFamily = GitXPalette.MonoFont, FontSize = gutterFont,
                    Foreground = GitXPalette.TextSecondary(dark),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(rightNum, 2);
            gutterRow.Children.Add(rightNum);

            // Right code cell
            var rightPrefix = row.Right == null ? "" : row.Right.Kind == "addition" ? "+ " : "  ";
            var rightBorder = new Border
            {
                Height = rowHeight,
                Background = SideBg(row.Right, rightSelected),
                Padding = new Thickness(6, 0, 14, 0),
                Child = new TextBlock
                {
                    Text = row.Right == null ? "" : rightPrefix + row.Right.Text,
                    FontFamily = GitXPalette.MonoFont,
                    FontSize = codeFont,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextSelectionEnabled = !interactive
                }
            };

            if (interactive && selectedKeys != null && row.IsChangeRow)
            {
                var capturedLeft = row.Left;
                var capturedRight = row.Right;
                highlightUpdaters.Add(() =>
                {
                    bool lSel = capturedLeft?.Kind == "deletion" && selectedKeys.Contains(DiffTools.LineKey(capturedLeft));
                    bool rSel = capturedRight?.Kind == "addition" && selectedKeys.Contains(DiffTools.LineKey(capturedRight));
                    leftBorder.Background = SideBg(capturedLeft, lSel);
                    leftNumBorder.Background = SideBg(capturedLeft, lSel);
                    rightBorder.Background = SideBg(capturedRight, rSel);
                    rightNum.Background = SideBg(capturedRight, rSel);
                });
            }

            if (interactive && onToggleKey != null && activeChange != null && row.IsChangeRow)
            {
                var capturedRow = row;
                void ToggleRow()
                {
                    if (capturedRow.Left?.Kind == "deletion") onToggleKey(DiffTools.LineKey(capturedRow.Left));
                    if (capturedRow.Right?.Kind == "addition") onToggleKey(DiffTools.LineKey(capturedRow.Right));
                }
                leftBorder.Tapped += (_, _) => ToggleRow();
                gutterRow.Tapped += (_, _) => ToggleRow();
                rightBorder.Tapped += (_, _) => ToggleRow();

                var menu = LazyMenu(m =>
                {
                    if (onContextAction == null || selectedKeys == null) return;
                    var keys = new HashSet<string>(selectedKeys, StringComparer.Ordinal);
                    if (capturedRow.Left?.Kind == "deletion") keys.Add(DiffTools.LineKey(capturedRow.Left));
                    if (capturedRow.Right?.Kind == "addition") keys.Add(DiffTools.LineKey(capturedRow.Right));
                    if (activeChange.Staged)
                        Entry(m, T($"取消暂存选中行 ({keys.Count})", $"Unstage Selected ({keys.Count})"), () => onContextAction(activeChange, keys, false));
                    else
                    {
                        Entry(m, T($"暂存选中行 ({keys.Count})", $"Stage Selected ({keys.Count})"), () => onContextAction(activeChange, keys, false));
                        Entry(m, T($"回滚选中行 ({keys.Count})", $"Discard Selected ({keys.Count})"), () => onContextAction(activeChange, keys, true));
                    }
                    if (capturedRow.Left?.Kind == "deletion" && capturedRow.Right?.Kind == "addition")
                    {
                        m.Items.Add(new MenuFlyoutSeparator());
                        var delKey = DiffTools.LineKey(capturedRow.Left);
                        var addKey = DiffTools.LineKey(capturedRow.Right);
                        Entry(m, activeChange.Staged ? T("仅取消暂存左侧删除行", "Unstage Deletion Only") : T("仅暂存左侧删除行", "Stage Deletion Only"),
                            () => { selectedKeys.Clear(); selectedKeys.Add(delKey); return onContextAction(activeChange, [delKey], false); });
                        Entry(m, activeChange.Staged ? T("仅取消暂存右侧新增行", "Unstage Addition Only") : T("仅暂存右侧新增行", "Stage Addition Only"),
                            () => { selectedKeys.Clear(); selectedKeys.Add(addKey); return onContextAction(activeChange, [addKey], false); });
                    }
                    m.Items.Add(new MenuFlyoutSeparator());
                    if (capturedRow.Right != null)
                        Entry(m, T("复制新版行内容", "Copy New Line"), () =>
                        {
                            var pkg = new DataPackage(); pkg.SetText(capturedRow.Right.Text); Clipboard.SetContent(pkg); return Task.CompletedTask;
                        });
                    if (capturedRow.Left != null)
                        Entry(m, T("复制旧版行内容", "Copy Old Line"), () =>
                        {
                            var pkg = new DataPackage(); pkg.SetText(capturedRow.Left.Text); Clipboard.SetContent(pkg); return Task.CompletedTask;
                        });
                });
                leftBorder.ContextFlyout = menu;
                rightBorder.ContextFlyout = menu;
            }

            leftPanel.Children.Add(leftBorder);
            gutterPanel.Children.Add(gutterRow);
            rightPanel.Children.Add(rightBorder);
        }

        if (interactive)
        {
            refreshSideBySideHighlights = () =>
            {
                foreach (var update in highlightUpdaters) update();
            };
        }

        var leftScroll = new ScrollViewer
        {
            Content = leftPanel,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
        };
        var gutterScroll = new ScrollViewer
        {
            Content = gutterPanel,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden
        };
        var rightScroll = new ScrollViewer
        {
            Content = rightPanel,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        bool syncing = false;
        void SyncFrom(ScrollViewer source, bool syncX)
        {
            if (syncing) return;
            syncing = true;
            try
            {
                double y = source.VerticalOffset;
                double x = source.HorizontalOffset;
                if (!ReferenceEquals(source, leftScroll))
                    leftScroll.ChangeView(syncX ? x : null, y, null, true);
                if (!ReferenceEquals(source, gutterScroll))
                    gutterScroll.ChangeView(null, y, null, true);
                if (!ReferenceEquals(source, rightScroll))
                    rightScroll.ChangeView(syncX ? x : null, y, null, true);
            }
            finally { syncing = false; }
        }
        leftScroll.ViewChanged += (_, _) => SyncFrom(leftScroll, syncX: true);
        gutterScroll.ViewChanged += (_, _) => SyncFrom(gutterScroll, syncX: false);
        rightScroll.ViewChanged += (_, _) => SyncFrom(rightScroll, syncX: true);

        // A same-file refresh replaces all three panes. Restore the primary pane
        // once it has a viewport and let the usual synchronization move the others.
        if (activeChange != null)
        {
            if (changeSplitScroll is { } previous)
            {
                double x = previous.HorizontalOffset, y = previous.VerticalOffset;
                void RestoreOffset(object sender, SizeChangedEventArgs args)
                {
                    if (args.NewSize.Height <= 0) return;
                    rightScroll.SizeChanged -= RestoreOffset;
                    rightScroll.ChangeView(x, y, null, true);
                }
                if (x > 0 || y > 0) rightScroll.SizeChanged += RestoreOffset;
            }
            changeSplitScroll = rightScroll;
        }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var div1 = new Border { Background = dividerBrush };
        var div2 = new Border { Background = dividerBrush };

        Grid.SetColumn(leftScroll, 0);
        Grid.SetColumn(div1, 1);
        Grid.SetColumn(gutterScroll, 2);
        Grid.SetColumn(div2, 3);
        Grid.SetColumn(rightScroll, 4);

        grid.Children.Add(leftScroll);
        grid.Children.Add(div1);
        grid.Children.Add(gutterScroll);
        grid.Children.Add(div2);
        grid.Children.Add(rightScroll);
        return grid;
    }
}
