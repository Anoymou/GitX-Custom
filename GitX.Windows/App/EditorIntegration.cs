using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private readonly SelfSaveTracker selfSaveTracker = new();

    private FileEditorHost? changesEditorHost;
    private FileEditorHost? commitEditorHost;

    private bool changesMonacoEditMode;
    private bool changesFullCodeMode;
    private bool changesForceNativeLineStaging;
    private string changesRichPreviewMode = "code"; // "code" | "split" | "preview"
    private DiffTextPair? currentChangeDiffPair;
    private TextFileEncoding? changesForcedEncoding;
    private TextFileEncoding currentChangeEncoding = TextFileEncoding.Utf8;
    private LineEndingStyle currentChangeLineEnding = LineEndingStyle.Lf;
    private long currentChangeByteSize;
    private (int Line, int Col, int Sel, int Lines) changesCursor = (1, 1, 0, 0);
    private int changesDiffHunkCount;

    private string commitRichPreviewMode = "code";
    private string? currentCommitPreviewPath;
    private bool currentCommitPreviewIsTree;
    private (int Line, int Col, int Sel, int Lines) commitCursor = (1, 1, 0, 0);

    private bool ShouldUseMonacoForChanges =>
        State.UseMonacoDiff
        && !changesForceNativeLineStaging
        && (changesEditorHost == null || changesEditorHost.IsAvailable);

    private bool ShouldUseMonacoForCommit =>
        State.UseMonacoDiff
        && (commitEditorHost == null || commitEditorHost.IsAvailable);

    private FileEditorHost GetOrCreateChangesEditorHost()
    {
        if (changesEditorHost != null) return changesEditorHost;
        changesEditorHost = new FileEditorHost(
            () => IsDark,
            () => Assistant.IsChineseLanguage(State.Language),
            () => State.Layout);
        changesEditorHost.DirtyChanged += dirty =>
        {
            DispatcherQueue.TryEnqueue(() => UpdateChangesEditorChrome());
        };
        changesEditorHost.CursorChanged += (line, col, sel, count) =>
        {
            changesCursor = (line, col, sel, count);
            DispatcherQueue.TryEnqueue(() => RenderChangesEditorStatusBar());
        };
        changesEditorHost.SaveRequested += content =>
        {
            DispatcherQueue.TryEnqueue(() => _ = SaveChangesEditorContentAsync(content));
        };
        changesEditorHost.ShortcutRequested += action =>
        {
            DispatcherQueue.TryEnqueue(() => HandleEditorShortcut(action, fromChanges: true));
        };
        changesEditorHost.LinkOpenRequested += href =>
        {
            DispatcherQueue.TryEnqueue(() => HandlePreviewLinkOpen(href, selectedChange?.Path));
        };
        changesEditorHost.DiffChangeCountUpdated += count =>
        {
            changesDiffHunkCount = count;
            DispatcherQueue.TryEnqueue(() => RenderChangesEditorStatusBar());
        };
        changesEditorHost.ToastRequested += (msg, _) =>
        {
            DispatcherQueue.TryEnqueue(() => Notice.Text = msg);
        };
        ChangesMonacoHost.Children.Clear();
        ChangesMonacoHost.Children.Add(changesEditorHost.Root);
        return changesEditorHost;
    }

    private FileEditorHost GetOrCreateCommitEditorHost()
    {
        if (commitEditorHost != null) return commitEditorHost;
        commitEditorHost = new FileEditorHost(
            () => IsDark,
            () => Assistant.IsChineseLanguage(State.Language),
            () => State.Layout);
        commitEditorHost.CursorChanged += (line, col, sel, count) =>
        {
            commitCursor = (line, col, sel, count);
            DispatcherQueue.TryEnqueue(() => RenderCommitEditorStatusBar());
        };
        commitEditorHost.ShortcutRequested += action =>
        {
            DispatcherQueue.TryEnqueue(() => HandleEditorShortcut(action, fromChanges: false));
        };
        commitEditorHost.LinkOpenRequested += href =>
        {
            DispatcherQueue.TryEnqueue(() => HandlePreviewLinkOpen(href, currentCommitPreviewPath));
        };
        CommitMonacoHost.Children.Clear();
        CommitMonacoHost.Children.Add(commitEditorHost.Root);
        return commitEditorHost;
    }

    private void DisposeAllEditorHosts()
    {
        changesEditorHost?.Dispose();
        changesEditorHost = null;
        commitEditorHost?.Dispose();
        commitEditorHost = null;
        filesEditorHost?.Dispose();
        filesEditorHost = null;
    }

    private void SyncAllEditorHostConfigurations()
    {
        changesEditorHost?.ApplyConfiguration(State);
        commitEditorHost?.ApplyConfiguration(State);
        filesEditorHost?.ApplyConfiguration(State);
    }

    private void SuspendInactiveEditorHosts()
    {
        bool showChanges = topMode == "workspace" && workspaceTab == "changes";
        bool showHistory = topMode == "workspace" && workspaceTab == "history";
        bool showFiles = topMode == "workspace" && workspaceTab == "files";

        if (!showChanges && changesEditorHost is { IsInitialized: true })
            _ = changesEditorHost.ClearAndSuspendAsync();
        if (!showHistory && commitEditorHost is { IsInitialized: true })
            _ = commitEditorHost.ClearAndSuspendAsync();
        if (!showFiles && filesEditorHost is { IsInitialized: true })
            _ = filesEditorHost.ClearAndSuspendAsync();
    }

    private void HandleEditorShortcut(string action, bool fromChanges)
    {
        switch (action)
        {
            case "quickOpen":
                _ = Execute(OpenQuickFilePickerAsync);
                break;
            case "toggleEdit":
                if (fromChanges && topMode == "workspace" && workspaceTab == "changes")
                    ChangesEditToggleClicked(this, new RoutedEventArgs());
                break;
            case "closeFileTab":
                if (topMode == "workspace" && workspaceTab == "files" && activeFileTab != null)
                    _ = CloseFileTabAsync(activeFileTab);
                break;
        }
    }

    private void HandlePreviewLinkOpen(string href, string? sourceRelativePath)
    {
        if (string.IsNullOrWhiteSpace(href)) return;
        if (href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            try { OpenExternalUrl(href); } catch { }
            return;
        }
        if (repo == null) return;
        try
        {
            string baseDir = "";
            if (!string.IsNullOrEmpty(sourceRelativePath))
            {
                var norm = WorkspaceFileService.NormalizeRelativePath(sourceRelativePath);
                int slash = norm.LastIndexOf('/');
                if (slash > 0) baseDir = norm[..slash];
            }
            string candidate = baseDir.Length > 0 ? $"{baseDir}/{href}" : href;
            string full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, candidate);
            if (File.Exists(full))
            {
                string rel = WorkspaceFileService.ToRepoRelativePath(repo.Root, full);
                _ = OpenFileInFilesTabAsync(rel);
            }
        }
        catch { }
    }

    private void InitializeEditorMenus()
    {
        ChangesEditorOptionsBtn.Flyout = LazyMenu(m => PopulateEditorOptionsMenu(
            m,
            changesEditorHost,
            isDiff: !changesFullCodeMode,
            isEditable: changesMonacoEditMode && (currentChangeDiffPair?.CanEditModified ?? false),
            filePath: selectedChange?.Path,
            includeNativeDiffSwitch: true));

        CommitEditorOptionsBtn.Flyout = LazyMenu(m => PopulateEditorOptionsMenu(
            m,
            commitEditorHost,
            isDiff: !currentCommitPreviewIsTree,
            isEditable: false,
            filePath: currentCommitPreviewPath,
            includeNativeDiffSwitch: true));

        FilesEditorOptionsBtn.Flyout = LazyMenu(m => PopulateEditorOptionsMenu(
            m,
            filesEditorHost,
            isDiff: false,
            isEditable: activeFileTab != null && !activeFileTab.IsReadOnly && !activeFileTab.IsBinary && !activeFileTab.IsImage,
            filePath: activeFileTab?.RelativePath,
            includeNativeDiffSwitch: false));
    }

    private void PopulateEditorOptionsMenu(
        MenuFlyout menu,
        FileEditorHost? host,
        bool isDiff,
        bool isEditable,
        string? filePath,
        bool includeNativeDiffSwitch)
    {
        if (host is { IsInitialized: true })
        {
            Entry(menu, T("页内查找 (Ctrl+F)", "Find (Ctrl+F)"), () => { host.RunAction("find"); return Task.CompletedTask; });
            if (isEditable)
                Entry(menu, T("查找并替换 (Ctrl+H)", "Replace (Ctrl+H)"), () => { host.RunAction("replace"); return Task.CompletedTask; });
            Entry(menu, T("跳转到行 (Ctrl+G)", "Go to Line (Ctrl+G)"), () => { host.RunAction("gotoLine"); return Task.CompletedTask; });
            menu.Items.Add(new MenuFlyoutSeparator());
            Entry(menu, T("上一处变更", "Previous Change"), () => { host.RunAction("prevChange"); return Task.CompletedTask; });
            Entry(menu, T("下一处变更", "Next Change"), () => { host.RunAction("nextChange"); return Task.CompletedTask; });

            if (isEditable && FileEditorHost.IsStructuredDataFile(filePath))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                Entry(menu, T("格式化文档", "Format Document"), () => { host.RunAction("formatDoc"); return Task.CompletedTask; });
                if (FileEditorHost.IsJsonFile(filePath))
                    Entry(menu, T("压缩 JSON", "Minify JSON"), () => { host.RunAction("minifyJson"); return Task.CompletedTask; });
            }
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        void AddToggle(string zh, string en, bool current, Action<bool> setter)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = T(zh, en),
                IsChecked = current
            };
            item.Click += (_, _) =>
            {
                setter(item.IsChecked);
                Save();
                SyncAllEditorHostConfigurations();
            };
            menu.Items.Add(item);
        }

        AddToggle("自动换行 (Word Wrap)", "Word Wrap", State.EditorWordWrap, v => State.EditorWordWrap = v);
        AddToggle("显示空白字符", "Show Whitespace", State.EditorShowWhitespace, v => State.EditorShowWhitespace = v);
        if (isDiff)
        {
            AddToggle("忽略行首尾空白差异 (-w)", "Ignore Trim Whitespace", State.EditorIgnoreTrimWhitespace, v => State.EditorIgnoreTrimWhitespace = v);
            AddToggle("折叠未改动上下文", "Collapse Unchanged Regions", State.EditorHideUnchangedRegions, v => State.EditorHideUnchangedRegions = v);
        }
        AddToggle("显示代码缩略图 (Minimap)", "Show Minimap", State.EditorMinimap, v => State.EditorMinimap = v);

        if (includeNativeDiffSwitch)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var monacoToggle = new ToggleMenuFlyoutItem
            {
                Text = T("启用语法高亮编辑器 (Monaco)", "Use Syntax-Highlighted Editor (Monaco)"),
                IsChecked = State.UseMonacoDiff
            };
            monacoToggle.Click += (_, _) =>
            {
                State.UseMonacoDiff = monacoToggle.IsChecked;
                changesForceNativeLineStaging = false;
                Save();
                if (workspaceTab == "changes") ShowSelection();
                else if (workspaceTab == "history" && CommitFilesList.SelectedItem != null)
                    CommitFileSelected(CommitFilesList, null!);
            };
            menu.Items.Add(monacoToggle);
        }
    }

    private void LocalizeEditorChrome()
    {
        TabFilesBtn.Content = T("文件", "Files");
        QuickOpenFileBtn.Content = T("快速打开 Ctrl+P", "Quick Open Ctrl+P");
        ToolTipService.SetToolTip(QuickOpenFileBtn, T("模糊搜索并打开仓库中的任意文件 (Ctrl+P)", "Fuzzy search and open any repository file (Ctrl+P)"));

        ChangesModeCodeBtn.Content = T("源码", "Code");
        ChangesModeSplitBtn.Content = T("分屏", "Split");
        ChangesModePreviewBtn.Content = T("预览", "Preview");
        CommitModeCodeBtn.Content = T("源码", "Code");
        CommitModeSplitBtn.Content = T("分屏", "Split");
        CommitModePreviewBtn.Content = T("预览", "Preview");
        FilesModeCodeBtn.Content = T("源码", "Code");
        FilesModeSplitBtn.Content = T("分屏", "Split");
        FilesModePreviewBtn.Content = T("预览", "Preview");

        ChangesSaveBtn.Content = T("保存 Ctrl+S", "Save Ctrl+S");
        FilesSaveBtn.Content = T("保存 Ctrl+S", "Save Ctrl+S");
        FilesFindBtn.Content = T("查找", "Find");
        FilesHistoryBtn.Content = T("历史", "History");
        FilesBlameBtn.Content = "Blame";
        FilesTreeTitle.Text = T("仓库文件", "Repository Files");
        FilesTreeFilter.PlaceholderText = T("筛选文件名或路径…", "Filter files or paths…");
        ToolTipService.SetToolTip(FilesNewFileBtn, T("新建文件", "New file"));
        ToolTipService.SetToolTip(FilesNewFolderBtn, T("新建文件夹", "New folder"));
        ToolTipService.SetToolTip(FilesShowIgnoredBtn, T("显示/隐藏被 .gitignore 忽略的文件", "Show/hide ignored files"));
        ToolTipService.SetToolTip(FilesRefreshTreeBtn, T("刷新文件树", "Refresh file tree"));
        ToolTipService.SetToolTip(ChangesEditorOptionsBtn, T("编辑器选项（查找、换行、空白符等）", "Editor options (Find, Wrap, Whitespace…)"));
        ToolTipService.SetToolTip(CommitEditorOptionsBtn, T("查看器选项", "Viewer options"));
        ToolTipService.SetToolTip(FilesEditorOptionsBtn, T("编辑器选项", "Editor options"));

        UpdateChangesEditorChrome();
        UpdateCommitPreviewModeButtons();
        UpdateFilesToolbarState();
    }

    private void StyleRichPreviewTogglePair(Button codeBtn, Button splitBtn, Button previewBtn, string activeMode)
    {
        var dark = IsDark;
        void StyleOne(Button btn, bool active)
        {
            btn.Background = active ? GitXPalette.CardBrush(dark) : GitXPalette.TransparentBrush;
            btn.Foreground = active ? GitXPalette.TextPrimary(dark) : GitXPalette.TextSecondary(dark);
            btn.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
        StyleOne(codeBtn, activeMode == "code");
        StyleOne(splitBtn, activeMode == "split");
        StyleOne(previewBtn, activeMode == "preview");
    }

    private void UpdateChangesEditorChrome()
    {
        var dark = IsDark;
        var change = selectedChange;
        bool hasFile = change != null && currentChangeDiffPair != null && !currentChangeDiffPair.IsBinary && currentChangeDiffPair.SizeCategory != FileSizeCategory.TooLarge;
        bool useMonaco = ShouldUseMonacoForChanges && hasFile;
        bool canLineStage = changesViewMode == "staging" && change != null && !change.Conflict && change.Code != '?';

        ChangesEditorOptionsBtn.Visibility = useMonaco ? Visibility.Visible : Visibility.Collapsed;
        ChangesEditorStatusBar.Visibility = useMonaco ? Visibility.Visible : Visibility.Collapsed;

        if (canLineStage && State.UseMonacoDiff && (changesEditorHost == null || changesEditorHost.IsAvailable))
        {
            ChangesLineStageModeBtn.Visibility = Visibility.Visible;
            ChangesLineStageModeBtn.Content = changesForceNativeLineStaging
                ? T("返回高亮 Diff", "Monaco Diff")
                : T("逐行暂存", "Line Stage");
            ChangesLineStageModeBtn.Background = changesForceNativeLineStaging
                ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark);
            ChangesLineStageModeBtn.Foreground = changesForceNativeLineStaging
                ? GitXPalette.AccentBrush(dark) : GitXPalette.TextPrimary(dark);
        }
        else
        {
            ChangesLineStageModeBtn.Visibility = Visibility.Collapsed;
        }

        if (useMonaco && currentChangeDiffPair != null)
        {
            bool canEdit = currentChangeDiffPair.CanEditModified;
            bool isStaged = change!.Staged;
            ChangesEditToggleBtn.Visibility = (canEdit || isStaged) ? Visibility.Visible : Visibility.Collapsed;
            ChangesEditToggleBtn.Content = changesMonacoEditMode
                ? T("结束编辑", "Done Editing")
                : isStaged
                    ? T("编辑工作区", "Edit Worktree")
                    : T("编辑", "Edit");
            ChangesEditToggleBtn.Background = changesMonacoEditMode
                ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark);
            ChangesEditToggleBtn.Foreground = changesMonacoEditMode
                ? GitXPalette.AccentBrush(dark) : GitXPalette.TextPrimary(dark);

            ChangesFullCodeBtn.Visibility = currentChangeDiffPair.ModifiedExists ? Visibility.Visible : Visibility.Collapsed;
            ChangesFullCodeBtn.Content = changesFullCodeMode ? T("返回 Diff", "Back to Diff") : T("完整源码", "Full File");
            ChangesFullCodeBtn.Background = changesFullCodeMode
                ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark);
            ChangesFullCodeBtn.Foreground = changesFullCodeMode
                ? GitXPalette.AccentBrush(dark) : GitXPalette.TextPrimary(dark);

            bool isDirty = changesEditorHost?.IsDirty ?? false;
            ChangesSaveBtn.Visibility = (changesMonacoEditMode && isDirty) ? Visibility.Visible : Visibility.Collapsed;
            DiffStyleToggle.Visibility = changesFullCodeMode ? Visibility.Collapsed : Visibility.Visible;

            bool supportsRich = changesFullCodeMode && FileEditorHost.SupportsRichPreview(change.Path);
            ChangesRichPreviewToggle.Visibility = supportsRich ? Visibility.Visible : Visibility.Collapsed;
            if (supportsRich)
                StyleRichPreviewTogglePair(ChangesModeCodeBtn, ChangesModeSplitBtn, ChangesModePreviewBtn, changesRichPreviewMode);

            RenderChangesEditorStatusBar();
        }
        else
        {
            ChangesEditToggleBtn.Visibility = Visibility.Collapsed;
            ChangesFullCodeBtn.Visibility = Visibility.Collapsed;
            ChangesSaveBtn.Visibility = Visibility.Collapsed;
            ChangesRichPreviewToggle.Visibility = Visibility.Collapsed;
            ChangesEditorNoticeBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderChangesEditorStatusBar()
    {
        if (!ShouldUseMonacoForChanges || currentChangeDiffPair == null || selectedChange == null)
        {
            ChangesEditorStatusBar.Visibility = Visibility.Collapsed;
            return;
        }
        ChangesEditorStatusBar.Visibility = Visibility.Visible;
        ChangesEditorStatusBar.Child = BuildEditorStatusBarContent(
            relativePath: selectedChange.Path,
            encoding: currentChangeEncoding,
            lineEnding: currentChangeLineEnding,
            byteSize: currentChangeByteSize,
            cursor: changesCursor,
            readOnly: !changesMonacoEditMode || !currentChangeDiffPair.CanEditModified,
            isDirty: changesEditorHost?.IsDirty ?? false,
            changeHunkCount: changesFullCodeMode ? null : changesDiffHunkCount,
            onGotoLine: () => changesEditorHost?.RunAction("gotoLine"),
            onReopenEncoding: enc => _ = ReopenChangeWithEncodingAsync(enc),
            onSaveEncoding: enc => _ = ConvertChangeEncodingOrEolAsync(enc, currentChangeLineEnding),
            onConvertLineEnding: eol => _ = ConvertChangeEncodingOrEolAsync(currentChangeEncoding, eol));
    }

    private void RenderCommitEditorStatusBar()
    {
        if (!ShouldUseMonacoForCommit || string.IsNullOrEmpty(currentCommitPreviewPath))
        {
            CommitEditorStatusBar.Visibility = Visibility.Collapsed;
            return;
        }
        CommitEditorStatusBar.Visibility = Visibility.Visible;
        CommitEditorStatusBar.Child = BuildEditorStatusBarContent(
            relativePath: currentCommitPreviewPath,
            encoding: TextFileEncoding.Utf8,
            lineEnding: LineEndingStyle.Lf,
            byteSize: 0,
            cursor: commitCursor,
            readOnly: true,
            isDirty: false,
            changeHunkCount: null,
            onGotoLine: () => commitEditorHost?.RunAction("gotoLine"),
            onReopenEncoding: null,
            onSaveEncoding: null,
            onConvertLineEnding: null);
    }

    private Grid BuildEditorStatusBarContent(
        string relativePath,
        TextFileEncoding encoding,
        LineEndingStyle lineEnding,
        long byteSize,
        (int Line, int Col, int Sel, int Lines) cursor,
        bool readOnly,
        bool isDirty,
        int? changeHunkCount,
        Action? onGotoLine,
        Action<TextFileEncoding>? onReopenEncoding,
        Action<TextFileEncoding>? onSaveEncoding,
        Action<LineEndingStyle>? onConvertLineEnding)
    {
        var dark = IsDark;
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (isDirty)
        {
            left.Children.Add(GitXPalette.CreatePillBadge(
                T("● 未保存", "● Unsaved"),
                Color.FromArgb(255, 0xD9, 0x77, 0x06),
                Color.FromArgb(30, 0xF5, 0x9E, 0x0B), 10));
        }
        else if (readOnly)
        {
            left.Children.Add(new TextBlock
            {
                Text = T("只读", "Read-only"),
                FontSize = 10.5,
                Foreground = GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            left.Children.Add(GitXPalette.CreatePillBadge(
                T("可编辑", "Editable"),
                GitXPalette.ChangeColor('A', dark),
                GitXPalette.ChangeSoftBrush('A', dark).Color, 10));
        }

        if (changeHunkCount.HasValue && changeHunkCount.Value > 0)
        {
            left.Children.Add(new TextBlock
            {
                Text = T($"{changeHunkCount.Value} 处变更", $"{changeHunkCount.Value} change(s)"),
                FontSize = 10.5,
                Foreground = GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (byteSize > 0)
        {
            left.Children.Add(new TextBlock
            {
                Text = FormatBytes(byteSize),
                FontSize = 10.5,
                Foreground = GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        grid.Children.Add(left);

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        Button MakeStatusChip(string label, MenuFlyout? flyout = null, Action? click = null)
        {
            var btn = new Button
            {
                Content = label,
                FontSize = 10.5,
                FontFamily = GitXPalette.MonoFont,
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(5),
                Background = GitXPalette.TransparentBrush,
                Foreground = GitXPalette.TextSecondary(dark),
                BorderThickness = new Thickness(0),
                Flyout = flyout
            };
            if (click != null) btn.Click += (_, _) => click();
            return btn;
        }

        string selPart = cursor.Sel > 0 ? T($" ({cursor.Sel} 选中)", $" ({cursor.Sel} sel)") : "";
        right.Children.Add(MakeStatusChip(
            T($"行 {cursor.Line}, 列 {cursor.Col}{selPart}", $"Ln {cursor.Line}, Col {cursor.Col}{selPart}"),
            click: onGotoLine));

        // Encoding menu
        MenuFlyout? encFlyout = null;
        if (onReopenEncoding != null || onSaveEncoding != null)
        {
            encFlyout = new MenuFlyout();
            var encodings = new[]
            {
                TextFileEncoding.Utf8, TextFileEncoding.Utf8Bom,
                TextFileEncoding.Gb18030, TextFileEncoding.Utf16Le, TextFileEncoding.Utf16Be
            };
            if (onReopenEncoding != null)
            {
                var sub = new MenuFlyoutSubItem { Text = T("按编码重新读取", "Reopen with Encoding") };
                foreach (var enc in encodings)
                {
                    var captured = enc;
                    var mi = new MenuFlyoutItem { Text = TextEncodingHelper.DisplayName(captured) };
                    mi.Click += (_, _) => onReopenEncoding(captured);
                    sub.Items.Add(mi);
                }
                encFlyout.Items.Add(sub);
            }
            if (onSaveEncoding != null && !readOnly)
            {
                var sub = new MenuFlyoutSubItem { Text = T("转换编码并保存", "Convert Encoding & Save") };
                foreach (var enc in encodings)
                {
                    var captured = enc;
                    var mi = new MenuFlyoutItem { Text = TextEncodingHelper.DisplayName(captured) };
                    mi.Click += (_, _) => onSaveEncoding(captured);
                    sub.Items.Add(mi);
                }
                encFlyout.Items.Add(sub);
            }
        }
        right.Children.Add(MakeStatusChip(TextEncodingHelper.DisplayName(encoding), flyout: encFlyout));

        // Line Ending menu
        MenuFlyout? eolFlyout = null;
        if (onConvertLineEnding != null && !readOnly)
        {
            eolFlyout = new MenuFlyout();
            foreach (var eol in new[] { LineEndingStyle.Lf, LineEndingStyle.CrLf, LineEndingStyle.Cr })
            {
                var captured = eol;
                var mi = new MenuFlyoutItem { Text = T($"转换为 {TextEncodingHelper.DisplayName(captured)} 并保存", $"Convert to {TextEncodingHelper.DisplayName(captured)} & Save") };
                mi.Click += (_, _) => onConvertLineEnding(captured);
                eolFlyout.Items.Add(mi);
            }
        }
        right.Children.Add(MakeStatusChip(TextEncodingHelper.DisplayName(lineEnding), flyout: eolFlyout));

        string ext = Path.GetExtension(relativePath).TrimStart('.').ToUpperInvariant();
        if (ext.Length > 0)
        {
            right.Children.Add(new TextBlock
            {
                Text = ext,
                FontSize = 10.5,
                FontFamily = GitXPalette.MonoFont,
                Foreground = GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 2, 0)
            });
        }

        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        return grid;
    }

    private void SetChangesNoticeBanner(string? text, bool isWarning, string? actionLabel = null, Func<Task>? onAction = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            ChangesEditorNoticeBanner.Visibility = Visibility.Collapsed;
            ChangesEditorNoticeBanner.Child = null;
            return;
        }
        var dark = IsDark;
        var tint = isWarning ? Color.FromArgb(255, 0xD9, 0x77, 0x06) : GitXPalette.AccentBrush(dark).Color;
        ChangesEditorNoticeBanner.Background = GitXPalette.GetBrush(Color.FromArgb(dark ? (byte)36 : (byte)22, tint.R, tint.G, tint.B));
        ChangesEditorNoticeBanner.BorderBrush = GitXPalette.GetBrush(Color.FromArgb(dark ? (byte)90 : (byte)64, tint.R, tint.G, tint.B));

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            Foreground = GitXPalette.TextPrimary(dark),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(actionLabel) && onAction != null)
        {
            var btn = new Button
            {
                Content = actionLabel,
                FontSize = 11,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 3, 9, 3),
                Background = GitXPalette.AccentSoftBrush(dark),
                Foreground = GitXPalette.AccentBrush(dark),
                BorderThickness = new Thickness(0)
            };
            btn.Click += async (_, _) => await Execute(onAction);
            Grid.SetColumn(btn, 1);
            row.Children.Add(btn);
        }
        ChangesEditorNoticeBanner.Child = row;
        ChangesEditorNoticeBanner.Visibility = Visibility.Visible;
    }

    private async Task<bool> TryLoadChangeInMonacoAsync(Change change, bool refreshing, CancellationToken token)
    {
        if (repo == null || !ShouldUseMonacoForChanges) return false;

        // Do not clobber user's unsaved edits during a background refresh.
        if (refreshing && changesMonacoEditMode && (changesEditorHost?.IsDirty ?? false)
            && currentChangeDiffPair != null
            && string.Equals(currentChangeDiffPair.RelativePath, WorkspaceFileService.NormalizeRelativePath(change.Path), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var pair = await repo.ReadDiffPairForChangeAsync(change, changesForcedEncoding, token);
        token.ThrowIfCancellationRequested();

        if (pair.IsBinary || pair.SizeCategory == FileSizeCategory.TooLarge)
        {
            currentChangeDiffPair = pair;
            ChangesMonacoHost.Visibility = Visibility.Collapsed;
            ChangesEditorStatusBar.Visibility = Visibility.Collapsed;
            if (pair.SizeCategory == FileSizeCategory.TooLarge)
            {
                PreviewHint.Text = T(
                    "文件体积超过 10 MB，已阻止在内置编辑器中加载，请在外部编辑器中打开。",
                    "File exceeds 10 MB and was skipped in the built-in editor. Open in an external editor instead.");
                UpdateChangesEditorChrome();
                return true;
            }
            return false; // Let native diff show binary metadata message cleanly
        }

        // Preserve edit state across same-file refreshes; reset when switching to another file.
        bool sameFile = currentChangeDiffPair != null
            && string.Equals(currentChangeDiffPair.RelativePath, pair.RelativePath, StringComparison.OrdinalIgnoreCase);
        if (!sameFile)
        {
            changesMonacoEditMode = false;
            changesFullCodeMode = false;
            changesRichPreviewMode = "code";
            changesForcedEncoding = null;
        }
        if (!pair.CanEditModified) changesMonacoEditMode = false;

        currentChangeDiffPair = pair;
        currentChangeEncoding = pair.Encoding;
        currentChangeLineEnding = pair.LineEnding;
        try
        {
            var full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, pair.RelativePath);
            currentChangeByteSize = File.Exists(full) ? new FileInfo(full).Length : 0;
        }
        catch { currentChangeByteSize = 0; }

        var host = GetOrCreateChangesEditorHost();
        bool loaded;
        if (changesFullCodeMode)
        {
            loaded = await host.LoadCodeAsync(
                repo.Root,
                pair.RelativePath,
                pair.ModifiedText,
                pair.OriginalText,
                readOnly: !changesMonacoEditMode || !pair.CanEditModified,
                state: State,
                previewMode: changesRichPreviewMode,
                token: token);
        }
        else
        {
            loaded = await host.LoadDiffAsync(
                repo.Root,
                pair.RelativePath,
                pair.OriginalText,
                pair.ModifiedText,
                editable: changesMonacoEditMode && pair.CanEditModified,
                sideBySide: IsSideBySideDiff,
                state: State,
                token: token);
        }

        if (!loaded) return false; // Graceful fallback to native diff

        DiffScroll.Visibility = Visibility.Collapsed;
        SideBySideDiffHost.Visibility = Visibility.Collapsed;
        LineSelectionBar.Visibility = Visibility.Collapsed;
        PreviewHint.Text = "";
        ChangesMonacoHost.Visibility = Visibility.Visible;

        if (pair.SizeCategory == FileSizeCategory.LargeReadOnly)
        {
            SetChangesNoticeBanner(
                T("大文件（>2 MB）当前以只读高亮模式打开以保证流畅度。", "Large file (>2 MB) opened in read-only mode for smooth performance."),
                isWarning: true);
        }
        else if (change.Staged)
        {
            SetChangesNoticeBanner(
                T("当前查看的是已暂存（Index）差异；如需修改请编辑工作区文件。", "Viewing staged (index) diff. Edit the working tree file to make changes."),
                isWarning: false,
                actionLabel: T("打开工作区文件编辑", "Edit Working Copy"),
                onAction: () => OpenFileInFilesTabAsync(pair.RelativePath));
        }
        else if (change.Conflict)
        {
            SetChangesNoticeBanner(
                T("此文件存在合并冲突，建议使用冲突解决器逐块处理。", "This file has merge conflicts. Use the Conflict Resolver to merge safely."),
                isWarning: true,
                actionLabel: T("打开冲突解决器", "Resolve Conflicts"),
                onAction: ResolveBlocks);
        }
        else
        {
            SetChangesNoticeBanner(null, false);
        }

        UpdateChangesEditorChrome();
        return true;
    }

    private async Task<bool> ConfirmDiscardChangesEditorIfDirtyAsync()
    {
        if (changesEditorHost == null || !changesEditorHost.IsDirty || selectedChange == null)
            return true;
        var choice = await PromptUnsavedChoiceAsync(selectedChange.Path);
        if (choice == UnsavedActionChoice.Cancel) return false;
        if (choice == UnsavedActionChoice.Save)
        {
            var content = await changesEditorHost.RequestContentAsync(lifetime.Token);
            if (content != null) await SaveChangesEditorContentAsync(content);
        }
        return true;
    }

    private async Task SaveChangesEditorContentAsync(string content)
    {
        if (repo == null || selectedChange == null || currentChangeDiffPair == null) return;
        if (!currentChangeDiffPair.CanEditModified) return;
        try
        {
            var rel = currentChangeDiffPair.RelativePath;
            var full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, rel);
            var saved = await WorkspaceFileService.SaveWorkspaceFileAsync(
                repo.Root, rel, content, currentChangeEncoding, currentChangeLineEnding, lifetime.Token);
            selfSaveTracker.Record(full, saved.ContentHash);
            currentChangeByteSize = saved.ByteSize;
            currentChangeDiffPair = currentChangeDiffPair with
            {
                ModifiedText = content,
                ModifiedHash = saved.ContentHash,
                ModifiedLastWriteUtc = saved.LastWriteUtc
            };
            changesEditorHost?.MarkSaved();
            UpdateChangesEditorChrome();
            Notice.Text = T(
                $"已保存 {rel} ({TextEncodingHelper.DisplayName(saved.Encoding)} · {TextEncodingHelper.DisplayName(saved.LineEnding)})",
                $"Saved {rel} ({TextEncodingHelper.DisplayName(saved.Encoding)} · {TextEncodingHelper.DisplayName(saved.LineEnding)})");
            QueueRefresh();
        }
        catch (Exception ex)
        {
            Notice.Text = T($"保存失败：{ex.Message}", $"Save failed: {ex.Message}");
        }
    }

    private async Task ReopenChangeWithEncodingAsync(TextFileEncoding encoding)
    {
        if (selectedChange == null) return;
        if (changesEditorHost is { IsDirty: true })
        {
            if (!await Ask(T("放弃未保存修改并切换编码？", "Discard unsaved changes and reopen?"), Note(selectedChange.Path), T("重新读取", "Reopen")))
                return;
        }
        changesForcedEncoding = encoding;
        ShowSelection();
    }

    private async Task ConvertChangeEncodingOrEolAsync(TextFileEncoding encoding, LineEndingStyle lineEnding)
    {
        if (changesEditorHost == null || currentChangeDiffPair == null || !currentChangeDiffPair.CanEditModified) return;
        var text = await changesEditorHost.RequestContentAsync(lifetime.Token);
        if (text == null) return;
        currentChangeEncoding = encoding;
        currentChangeLineEnding = lineEnding;
        await SaveChangesEditorContentAsync(text);
    }

    private async void ChangesEditToggleClicked(object sender, RoutedEventArgs args)
    {
        if (selectedChange == null || currentChangeDiffPair == null) return;
        if (selectedChange.Staged)
        {
            await OpenFileInFilesTabAsync(currentChangeDiffPair.RelativePath);
            return;
        }
        if (!currentChangeDiffPair.CanEditModified) return;
        if (changesMonacoEditMode && (changesEditorHost?.IsDirty ?? false))
        {
            await ConfirmDiscardChangesEditorIfDirtyAsync();
        }
        changesMonacoEditMode = !changesMonacoEditMode;
        changesEditorHost?.SetReadOnly(!changesMonacoEditMode);
        if (changesMonacoEditMode) changesEditorHost?.RunAction("focus");
        UpdateChangesEditorChrome();
    }

    private async void ChangesFullCodeClicked(object sender, RoutedEventArgs args)
    {
        if (selectedChange == null || currentChangeDiffPair == null) return;
        if (changesEditorHost is { IsDirty: true })
            await ConfirmDiscardChangesEditorIfDirtyAsync();
        changesFullCodeMode = !changesFullCodeMode;
        changesRichPreviewMode = "code";
        ShowSelection();
    }

    private async void ChangesSaveClicked(object sender, RoutedEventArgs args)
    {
        if (changesEditorHost == null) return;
        var content = await changesEditorHost.RequestContentAsync(lifetime.Token);
        if (content != null) await SaveChangesEditorContentAsync(content);
    }

    private async void ChangesLineStageModeClicked(object sender, RoutedEventArgs args)
    {
        if (changesEditorHost is { IsDirty: true })
            await ConfirmDiscardChangesEditorIfDirtyAsync();
        changesForceNativeLineStaging = !changesForceNativeLineStaging;
        if (changesForceNativeLineStaging)
        {
            changesMonacoEditMode = false;
            changesFullCodeMode = false;
            ChangesMonacoHost.Visibility = Visibility.Collapsed;
            ChangesEditorStatusBar.Visibility = Visibility.Collapsed;
            ChangesEditorNoticeBanner.Visibility = Visibility.Collapsed;
        }
        ShowSelection();
    }

    private void ChangesPreviewModeCodeClicked(object sender, RoutedEventArgs args) => SetChangesRichPreviewMode("code");
    private void ChangesPreviewModeSplitClicked(object sender, RoutedEventArgs args) => SetChangesRichPreviewMode("split");
    private void ChangesPreviewModePreviewClicked(object sender, RoutedEventArgs args) => SetChangesRichPreviewMode("preview");

    private void SetChangesRichPreviewMode(string mode)
    {
        changesRichPreviewMode = mode;
        changesEditorHost?.SetPreviewMode(mode);
        StyleRichPreviewTogglePair(ChangesModeCodeBtn, ChangesModeSplitBtn, ChangesModePreviewBtn, mode);
    }

    private void CommitPreviewModeCodeClicked(object sender, RoutedEventArgs args) => SetCommitRichPreviewMode("code");
    private void CommitPreviewModeSplitClicked(object sender, RoutedEventArgs args) => SetCommitRichPreviewMode("split");
    private void CommitPreviewModePreviewClicked(object sender, RoutedEventArgs args) => SetCommitRichPreviewMode("preview");

    private void SetCommitRichPreviewMode(string mode)
    {
        commitRichPreviewMode = mode;
        commitEditorHost?.SetPreviewMode(mode);
        UpdateCommitPreviewModeButtons();
    }

    private void UpdateCommitPreviewModeButtons()
    {
        bool supportsRich = currentCommitPreviewIsTree
            && ShouldUseMonacoForCommit
            && FileEditorHost.SupportsRichPreview(currentCommitPreviewPath);
        CommitRichPreviewToggle.Visibility = supportsRich ? Visibility.Visible : Visibility.Collapsed;
        if (supportsRich)
            StyleRichPreviewTogglePair(CommitModeCodeBtn, CommitModeSplitBtn, CommitModePreviewBtn, commitRichPreviewMode);
    }

    private async Task<bool> TryLoadCommitFileInMonacoAsync(string commitHash, CompareFile cf, CancellationToken token)
    {
        if (repo == null || !ShouldUseMonacoForCommit) return false;
        var change = new Change(cf.Path, cf.OldPath, cf.Status.Length > 0 ? cf.Status[0] : 'M', false);
        var pair = await repo.ReadDiffPairForCommitFileAsync(commitHash, change, token);
        token.ThrowIfCancellationRequested();
        if (pair.IsBinary || pair.SizeCategory == FileSizeCategory.TooLarge) return false;

        currentCommitPreviewPath = pair.RelativePath;
        currentCommitPreviewIsTree = false;
        commitRichPreviewMode = "code";

        var host = GetOrCreateCommitEditorHost();
        bool loaded = await host.LoadDiffAsync(
            repo.Root,
            pair.RelativePath,
            pair.OriginalText,
            pair.ModifiedText,
            editable: false,
            sideBySide: IsSideBySideDiff,
            state: State,
            token: token);
        if (!loaded) return false;

        CommitDiffScroll.Visibility = Visibility.Collapsed;
        CommitSideBySideHost.Visibility = Visibility.Collapsed;
        CommitDiffHint.Text = "";
        CommitMonacoHost.Visibility = Visibility.Visible;
        CommitEditorOptionsBtn.Visibility = Visibility.Visible;
        CommitDiffStyleToggle.Visibility = Visibility.Visible;
        UpdateCommitPreviewModeButtons();
        RenderCommitEditorStatusBar();
        return true;
    }

    private async Task<bool> TryLoadCommitTreeBlobInMonacoAsync(string commitHash, TreeEntry te, CancellationToken token)
    {
        if (repo == null || !ShouldUseMonacoForCommit) return false;
        var blob = await repo.ReadFileAt(commitHash, te.Path, token: token);
        token.ThrowIfCancellationRequested();
        CommitDiffTitle.Text = $"{te.Path}  ({FormatBytes(blob.ByteSize)})";
        if (blob.IsBinary) return false;

        currentCommitPreviewPath = WorkspaceFileService.NormalizeRelativePath(te.Path);
        currentCommitPreviewIsTree = true;
        commitRichPreviewMode = FileEditorHost.SupportsRichPreview(currentCommitPreviewPath) ? "code" : "code";

        var host = GetOrCreateCommitEditorHost();
        bool loaded = await host.LoadCodeAsync(
            repo.Root,
            currentCommitPreviewPath,
            blob.Text,
            originalContent: null,
            readOnly: true,
            state: State,
            previewMode: commitRichPreviewMode,
            token: token);
        if (!loaded) return false;

        CommitDiffScroll.Visibility = Visibility.Collapsed;
        CommitSideBySideHost.Visibility = Visibility.Collapsed;
        CommitDiffHint.Text = "";
        CommitMonacoHost.Visibility = Visibility.Visible;
        CommitEditorOptionsBtn.Visibility = Visibility.Visible;
        CommitDiffStyleToggle.Visibility = Visibility.Collapsed;
        UpdateCommitPreviewModeButtons();
        RenderCommitEditorStatusBar();
        return true;
    }
}
