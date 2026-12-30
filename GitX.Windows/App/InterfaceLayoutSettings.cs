using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private InterfaceLayout UI => State.Layout;

    private void ApplyChromeTypography()
    {
        var layout = UI;
        RepoName.FontSize = layout.Title(16);
        RepoPath.FontSize = layout.Detail(11);
        RepoBranchText.FontSize = layout.Detail(11);
        RepoStatusText.FontSize = layout.Detail(11);

        SidebarFilter.FontSize = layout.Body(12);
        GlobalOverviewLabel.FontSize = layout.Body(12);
        GlobalStatsLabel.FontSize = layout.Body(12);
        OverviewCountText.FontSize = layout.Detail(10);
        SidebarGroups.Spacing = layout.Row(4);

        DashboardHost.Spacing = layout.Section(14);
        StatsHost.Spacing = layout.Section(14);
        BranchesHost.Spacing = layout.Section(12);
        RepoStatsHost.Spacing = layout.Section(14);
        BranchDrawerHost.Spacing = layout.Row(6);

        Workspace.RowSpacing = layout.Section(12);
        ChangesListHost.Spacing = layout.Row(8);
        Filter.FontSize = layout.Body(12);
        EmptyList.FontSize = layout.Body(13);
        ComposerTitle.FontSize = layout.Body(12);
        Message.FontSize = layout.Body(12);

        PreviewTitle.FontSize = layout.Title(13);
        PreviewHint.FontSize = layout.Body(13);

        HistoryFilter.FontSize = layout.Body(12);
        ColGraph.FontSize = layout.Detail(11);
        ColDesc.FontSize = layout.Detail(11);
        ColHash.FontSize = layout.Detail(11);
        ColAuthor.FontSize = layout.Detail(11);
        ColTime.FontSize = layout.Detail(11);

        CommitDetailSubject.FontSize = layout.Title(13);
        CommitDetailMeta.FontSize = layout.Detail(11);
        CommitDiffTitle.FontSize = layout.Title(12.5);
        CommitDiffHint.FontSize = layout.Body(12);

        Notice.FontSize = layout.Detail(11);
    }

    private void ApplyInterfaceLayout()
    {
        GitXPalette.ConfigureLayout(State.Layout);
        ApplyChromeTypography();
        SyncAllEditorHostConfigurations();
        RenderSidebar();
        if (tabs.Count > 0) DrawTabs();

        if (topMode == "dashboard" && State.ShowGlobalOverview)
        {
            RenderDashboard();
        }
        else if (topMode == "stats" && State.ShowGlobalStats)
        {
            _ = LoadStatsInto(StatsHost, true);
        }
        else if (topMode == "empty")
        {
            RenderEmptyView();
        }
        else if (topMode == "workspace" && repo != null)
        {
            if (branchDrawerVisible && branchSnapshot != null)
                DrawBranchDrawer(repo, branchSnapshot);
            if (workspaceTab == "branches")
            {
                DrawBranchesView();
            }
            else if (workspaceTab == "stats")
            {
                _ = LoadStatsInto(RepoStatsHost, false);
            }
            else if (workspaceTab == "history")
            {
                Populate(preserveDetails: true);
                foreach (var item in CommitFilesList.Items.OfType<ListViewItem>())
                {
                    if (item.Tag is CompareFile file)
                    {
                        item.Content = CommitFileRow(file);
                    }
                    else if (item.Tag is TreeEntry entry)
                    {
                        var size = entry.Size.HasValue ? $" ({FormatBytes(entry.Size.Value)})" : "";
                        item.Content = new TextBlock
                        {
                            Text = entry.Path + size,
                            FontSize = UI.Body(11.5),
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                    }
                }
                if (CommitFilesList.SelectedItem != null && currentCommitDiffLines.Length > 0)
                    RenderCurrentCommitDiffSurface();
            }
            else
            {
                RenderChangesList();
                if (currentChangeDiffLines.Length > 0)
                    RenderCurrentChangeDiffSurface();
            }
        }
    }

    private UIElement[] BuildInterfaceLayoutSettingsCards(Action scheduleApply, Action commitNow)
    {
        var dark = IsDark;
        bool zh = Assistant.IsChineseLanguage(State.Language);
        bool syncingControls = false;

        // Live preview elements updated in-place while dragging sliders.
        var presetHost = new Border();
        var previewLeft = new StackPanel();
        var previewTitleText = new TextBlock
        {
            Text = T("文件变更", "Changes"),
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = GitXPalette.TextPrimary(dark),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var previewFileText = new TextBlock
        {
            Text = "BranchList.cs",
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = GitXPalette.TextPrimary(dark),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var previewDirText = new TextBlock
        {
            Text = "Views / Branches",
            Foreground = GitXPalette.TextSecondary(dark),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var previewFileStack = new StackPanel { Children = { previewFileText, previewDirText } };
        var previewFileCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = GitXPalette.PillBrush(dark),
            Child = previewFileStack
        };
        previewLeft.Children.Add(previewTitleText);
        previewLeft.Children.Add(previewFileCard);

        var previewCommitText = new TextBlock
        {
            Text = T("优化分支搜索", "Improve branch search"),
            Foreground = GitXPalette.TextPrimary(dark),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        var previewCommitRow = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = GitXPalette.AccentSoftBrush(dark),
            Padding = new Thickness(9, 0, 9, 0),
            Child = previewCommitText
        };
        var previewDelText = new TextBlock
        {
            Text = "- showAll()",
            FontFamily = GitXPalette.MonoFont,
            Foreground = GitXPalette.ChangeBrush('U', dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        var previewAddText = new TextBlock
        {
            Text = "+ filter(query)",
            FontFamily = GitXPalette.MonoFont,
            Foreground = GitXPalette.ChangeBrush('A', dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        var previewDelRow = new Border { Padding = new Thickness(9, 0, 9, 0), Child = previewDelText };
        var previewAddRow = new Border { Padding = new Thickness(9, 0, 9, 0), Child = previewAddText };
        var previewRight = new StackPanel
        {
            Children = { previewCommitRow, previewDelRow, previewAddRow }
        };

        var previewGrid = new Grid { ColumnSpacing = 14, Height = 116, Padding = new Thickness(4, 2, 4, 2) };
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        previewGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        previewLeft.VerticalAlignment = VerticalAlignment.Center;
        previewRight.VerticalAlignment = VerticalAlignment.Center;
        previewGrid.Children.Add(previewLeft);
        var divider = new Border { Width = 1, Height = 78, Background = GitXPalette.BorderBrush(dark), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(divider, 1);
        previewGrid.Children.Add(divider);
        Grid.SetColumn(previewRight, 2);
        previewGrid.Children.Add(previewRight);

        var metricControls = new Dictionary<LayoutMetric, (Slider Slider, TextBlock ValueText, Button ResetBtn)>();

        void RefreshPreviewAndControls()
        {
            var layout = UI;
            presetHost.Child = SheetSegmentedControl(
                InterfaceLayout.Presets.Select(p => (p, InterfaceLayout.PresetTitle(p, zh))),
                InterfaceLayout.NormalizePreset(layout.Preset),
                nextPreset =>
                {
                    State.Layout.SelectPreset(nextPreset);
                    RefreshPreviewAndControls();
                    commitNow();
                },
                fullWidth: true);

            previewLeft.Spacing = layout.Section(5);
            previewTitleText.FontSize = layout.Title(14);
            previewFileStack.Spacing = layout.DetailGap(3);
            previewFileText.FontSize = layout.Body(12);
            previewDirText.FontSize = layout.Detail(11);
            previewFileCard.Padding = new Thickness(9, Math.Max(0, layout.Row(5)), 9, Math.Max(0, layout.Row(5)));

            previewCommitText.FontSize = layout.Subject(12);
            previewCommitRow.Height = layout.HistoryRowHeight;
            previewDelText.FontSize = layout.CodeSize;
            previewAddText.FontSize = layout.CodeSize;
            previewDelRow.Height = layout.CodeRowHeight;
            previewAddRow.Height = layout.CodeRowHeight;

            syncingControls = true;
            try
            {
                foreach (var (metric, (slider, valueText, resetBtn)) in metricControls)
                {
                    int val = layout.Get(metric);
                    slider.Value = val;
                    valueText.Text = $"{val}%";
                    valueText.Foreground = val == 100 ? GitXPalette.TextSecondary(dark) : GitXPalette.AccentBrush(dark);
                    resetBtn.IsEnabled = val != 100;
                }
            }
            finally { syncingControls = false; }
        }

        var presetStack = new StackPanel { Spacing = 10 };
        presetStack.Children.Add(presetHost);
        presetStack.Children.Add(previewGrid);
        var presetCard = new Border
        {
            Background = GitXPalette.CardBrush(dark),
            BorderBrush = GitXPalette.CardBorderBrush(dark),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12, 14, 12),
            Child = presetStack
        };

        var tuneStack = new StackPanel { Spacing = 10 };
        var tuneHeader = new Grid();
        tuneHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tuneHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tuneHeader.Children.Add(new TextBlock
        {
            Text = T("精细调整", "Fine-tune"),
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = GitXPalette.TextPrimary(dark),
            VerticalAlignment = VerticalAlignment.Center
        });
        var tuneHint = new TextBlock
        {
            Text = T("调节后自动保存为自定义", "Adjustments are saved as Custom"),
            FontSize = 11,
            Foreground = GitXPalette.TextSecondary(dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(tuneHint, 1);
        tuneHeader.Children.Add(tuneHint);
        tuneStack.Children.Add(tuneHeader);

        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int rowIndex = 0; rowIndex < InterfaceLayout.MetricPairs.Length; rowIndex++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var (fontMetric, spacingMetric) = InterfaceLayout.MetricPairs[rowIndex];

            StackPanel MakeMetricSlider(LayoutMetric metric)
            {
                var (min, max) = InterfaceLayout.Range(metric);
                string title = InterfaceLayout.MetricTitle(metric, zh);
                var header = new Grid { ColumnSpacing = 6 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                header.Children.Add(new TextBlock
                {
                    Text = title,
                    FontSize = 12,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = GitXPalette.TextPrimary(dark),
                    VerticalAlignment = VerticalAlignment.Center
                });

                var valueText = new TextBlock
                {
                    FontSize = 11,
                    FontFamily = GitXPalette.MonoFont,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(valueText, 1);
                header.Children.Add(valueText);

                var resetBtn = new Button
                {
                    Content = new FontIcon { Glyph = "\uE777", FontSize = 10.5 },
                    Width = 22,
                    Height = 20,
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    Background = GitXPalette.TransparentBrush,
                    BorderThickness = new Thickness(0)
                };
                ToolTipService.SetToolTip(resetBtn, T($"恢复{title}至 100%", $"Reset {title} to 100%"));
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(resetBtn, T($"恢复{title}", $"Reset {title}"));
                resetBtn.Click += (_, _) =>
                {
                    State.Layout.Set(metric, 100);
                    RefreshPreviewAndControls();
                    commitNow();
                };
                Grid.SetColumn(resetBtn, 2);
                header.Children.Add(resetBtn);

                var slider = new Slider
                {
                    Minimum = min,
                    Maximum = max,
                    StepFrequency = 1,
                    IsThumbToolTipEnabled = false,
                    Margin = new Thickness(0, -2, 0, -2)
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, title);
                slider.ValueChanged += (_, e) =>
                {
                    if (syncingControls) return;
                    State.Layout.Set(metric, (int)Math.Round(e.NewValue));
                    RefreshPreviewAndControls();
                    scheduleApply();
                };

                metricControls[metric] = (slider, valueText, resetBtn);
                return new StackPanel { Spacing = 1, Children = { header, slider } };
            }

            var leftCell = MakeMetricSlider(fontMetric);
            Grid.SetRow(leftCell, rowIndex);
            Grid.SetColumn(leftCell, 0);
            grid.Children.Add(leftCell);

            var rightCell = MakeMetricSlider(spacingMetric);
            Grid.SetRow(rightCell, rowIndex);
            Grid.SetColumn(rightCell, 1);
            grid.Children.Add(rightCell);
        }

        tuneStack.Children.Add(grid);
        var tuneCard = new Border
        {
            Background = GitXPalette.CardBrush(dark),
            BorderBrush = GitXPalette.CardBorderBrush(dark),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 12, 14, 12),
            Child = tuneStack
        };

        RefreshPreviewAndControls();
        return [presetCard, tuneCard];
    }
}
