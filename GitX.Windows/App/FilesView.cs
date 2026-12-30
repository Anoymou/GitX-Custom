using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private enum UnsavedActionChoice { Save, Discard, Cancel }

    private sealed class OpenFileTab
    {
        public required string RelativePath { get; set; }
        public string FileName => Path.GetFileName(RelativePath);
        public bool IsDirty { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsBinary { get; set; }
        public bool IsImage { get; set; }
        public FileSizeCategory SizeCategory { get; set; } = FileSizeCategory.Normal;
        public TextFileEncoding Encoding { get; set; } = TextFileEncoding.Utf8;
        public LineEndingStyle LineEnding { get; set; } = LineEndingStyle.Lf;
        public long ByteSize { get; set; }
        public string DiskHash { get; set; } = "";
        public DateTime DiskLastWriteUtc { get; set; }
        public string? CachedContent { get; set; }
        public string? BaselineHeadText { get; set; }
        public string PreviewMode { get; set; } = "code"; // "code" | "split" | "preview"
        public bool HasExternalConflict { get; set; }
        public bool DeletedExternally { get; set; }
    }

    private FileEditorHost? filesEditorHost;
    private readonly List<OpenFileTab> openFileTabs = [];
    private OpenFileTab? activeFileTab;
    private readonly HashSet<string> expandedFileFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> ignoredDirCache = new(StringComparer.OrdinalIgnoreCase);
    private string[]? cachedRepoFilePaths;
    private bool filesShowIgnored;
    private CancellationTokenSource? filesLoadCts;
    private (int Line, int Col, int Sel, int Lines) filesCursor = (1, 1, 0, 0);

    // Resizable splitter state for FilesTreeCol
    private bool draggingFilesSplitter;
    private double filesSplitterStartX;
    private double filesSplitterStartWidth;

    private FileEditorHost GetOrCreateFilesEditorHost()
    {
        if (filesEditorHost != null) return filesEditorHost;
        filesEditorHost = new FileEditorHost(
            () => IsDark,
            () => Assistant.IsChineseLanguage(State.Language),
            () => State.Layout);
        filesEditorHost.DirtyChanged += dirty =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (activeFileTab == null) return;
                if (activeFileTab.IsDirty != dirty)
                {
                    activeFileTab.IsDirty = dirty;
                    RenderFileTabsBar();
                }
                UpdateFilesToolbarState();
            });
        };
        filesEditorHost.CursorChanged += (line, col, sel, count) =>
        {
            filesCursor = (line, col, sel, count);
            DispatcherQueue.TryEnqueue(() => RenderFilesStatusBar());
        };
        filesEditorHost.SaveRequested += content =>
        {
            DispatcherQueue.TryEnqueue(() => _ = SaveActiveFileTabAsync(content));
        };
        filesEditorHost.ShortcutRequested += action =>
        {
            DispatcherQueue.TryEnqueue(() => HandleEditorShortcut(action, fromChanges: false));
        };
        filesEditorHost.LinkOpenRequested += href =>
        {
            DispatcherQueue.TryEnqueue(() => HandlePreviewLinkOpen(href, activeFileTab?.RelativePath));
        };
        filesEditorHost.ToastRequested += (msg, _) =>
        {
            DispatcherQueue.TryEnqueue(() => Notice.Text = msg);
        };
        FilesMonacoHost.Children.Clear();
        FilesMonacoHost.Children.Add(filesEditorHost.Root);
        return filesEditorHost;
    }

    private void ResetFilesViewForRepoSwitch()
    {
        filesLoadCts?.Cancel();
        filesLoadCts = null;
        openFileTabs.Clear();
        activeFileTab = null;
        expandedFileFolders.Clear();
        ignoredDirCache.Clear();
        cachedRepoFilePaths = null;
        FilesTreeFilter.Text = "";
        FilesTreeHost.Children.Clear();
        FilesTabsHost.Children.Clear();
        FilesImageHost.Child = null;
        FilesImageHost.Visibility = Visibility.Collapsed;
        FilesMonacoHost.Visibility = Visibility.Collapsed;
        FilesExternalBanner.Visibility = Visibility.Collapsed;
        FilesEditorStatusBar.Visibility = Visibility.Collapsed;
        FilesEmptyHint.Text = T("从左侧选择文件，或按 Ctrl+P 快速打开任意文件", "Select a file from the tree or press Ctrl+P to quick-open");
        FilesEmptyHint.Visibility = Visibility.Visible;
        if (filesEditorHost is { IsInitialized: true })
            _ = filesEditorHost.ClearAndSuspendAsync();
        if (repo != null)
            FilesTreeCol.Width = new GridLength(ActiveProject.EffectiveFilesTreeWidth());
    }

    private async Task<UnsavedActionChoice> PromptUnsavedChoiceAsync(string displayName)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            RequestedTheme = Shell.RequestedTheme,
            Title = T("保存未保存的更改？", "Save unsaved changes?"),
            Content = Note(T($"文件「{displayName}」有未保存的修改。", $"File \"{displayName}\" has unsaved changes.")),
            PrimaryButtonText = T("保存", "Save"),
            SecondaryButtonText = T("放弃更改", "Discard"),
            CloseButtonText = T("取消", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => UnsavedActionChoice.Save,
            ContentDialogResult.Secondary => UnsavedActionChoice.Discard,
            _ => UnsavedActionChoice.Cancel
        };
    }

    private bool HasAnyUnsavedEditorChanges() =>
        (changesEditorHost?.IsDirty ?? false) || openFileTabs.Any(t => t.IsDirty);

    private async Task<bool> ConfirmBeforeLeavingCurrentRepoAsync()
    {
        if (changesEditorHost is { IsDirty: true } && selectedChange != null)
        {
            var choice = await PromptUnsavedChoiceAsync(selectedChange.Path);
            if (choice == UnsavedActionChoice.Cancel) return false;
            if (choice == UnsavedActionChoice.Save)
            {
                var text = await changesEditorHost.RequestContentAsync(lifetime.Token);
                if (text != null) await SaveChangesEditorContentAsync(text);
            }
        }

        if (activeFileTab is { IsDirty: true } && filesEditorHost != null)
        {
            var currentText = await filesEditorHost.RequestContentAsync(lifetime.Token);
            if (currentText != null) activeFileTab.CachedContent = currentText;
        }

        foreach (var dirtyTab in openFileTabs.Where(t => t.IsDirty).ToArray())
        {
            var choice = await PromptUnsavedChoiceAsync(dirtyTab.RelativePath);
            if (choice == UnsavedActionChoice.Cancel) return false;
            if (choice == UnsavedActionChoice.Save && dirtyTab.CachedContent != null && repo != null)
            {
                var saved = await WorkspaceFileService.SaveWorkspaceFileAsync(
                    repo.Root, dirtyTab.RelativePath, dirtyTab.CachedContent,
                    dirtyTab.Encoding, dirtyTab.LineEnding, lifetime.Token);
                selfSaveTracker.Record(WorkspaceFileService.ResolveSafeFullPath(repo.Root, dirtyTab.RelativePath), saved.ContentHash);
                dirtyTab.IsDirty = false;
            }
        }
        return true;
    }

    private async Task RefreshFilesViewAsync(bool reloadTreeOnly = false)
    {
        if (repo == null) return;
        FilesTreeCol.Width = new GridLength(ActiveProject.EffectiveFilesTreeWidth());
        ignoredDirCache.Clear();
        cachedRepoFilePaths = null;
        await RenderFilesTreeAsync();
        if (!reloadTreeOnly)
        {
            RenderFileTabsBar();
            UpdateFilesToolbarState();
            if (activeFileTab != null)
                await CheckOpenFileTabsExternalChangesAsync();
            else
            {
                FilesEmptyHint.Text = T("从左侧选择文件，或按 Ctrl+P 快速打开任意文件", "Select a file from the tree or press Ctrl+P to quick-open");
                FilesEmptyHint.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task RenderFilesTreeAsync()
    {
        FilesTreeHost.Children.Clear();
        if (repo == null) return;
        var currentRepo = repo;
        var dark = IsDark;
        var statusMap = WorkspaceFileService.BuildStatusMap(snapshot);
        var query = FilesTreeFilter.Text.Trim();

        FilesShowIgnoredBtn.Background = filesShowIgnored ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark);
        FilesShowIgnoredBtn.Foreground = filesShowIgnored ? GitXPalette.AccentBrush(dark) : GitXPalette.TextSecondary(dark);

        if (query.Length > 0)
        {
            cachedRepoFilePaths ??= await currentRepo.ListWorkspaceFilesAsync(filesShowIgnored, lifetime.Token);
            if (repo != currentRepo) return;
            var matches = WorkspaceFileService.FuzzyFilterPaths(cachedRepoFilePaths, query, limit: 250);
            if (matches.Length == 0)
            {
                FilesTreeHost.Children.Add(new TextBlock
                {
                    Text = T("没有匹配的文件", "No matching files"),
                    FontSize = UI.Body(12),
                    Foreground = GitXPalette.TextSecondary(dark),
                    Margin = new Thickness(8, 12, 8, 0)
                });
                return;
            }
            foreach (var relPath in matches)
            {
                char? code = statusMap.TryGetValue(relPath, out var c) ? c : null;
                var node = new WorkspaceTreeNode(Path.GetFileName(relPath), relPath, false, null, code, false, false);
                FilesTreeHost.Children.Add(BuildFileTreeRow(node, depth: 0, showFullPath: true));
            }
            return;
        }

        if (!ignoredDirCache.TryGetValue("", out var rootIgnored))
        {
            rootIgnored = await currentRepo.GetIgnoredPathsInDirectoryAsync("", lifetime.Token);
            if (repo != currentRepo) return;
            ignoredDirCache[""] = rootIgnored;
        }

        await AppendDirectoryNodesAsync(currentRepo, "", depth: 0, statusMap, rootIgnored);
    }

    private async Task AppendDirectoryNodesAsync(
        Repository currentRepo,
        string relativeDir,
        int depth,
        Dictionary<string, char> statusMap,
        HashSet<string> ignoredPaths)
    {
        var nodes = WorkspaceFileService.ListDirectory(currentRepo.Root, relativeDir, statusMap, ignoredPaths, filesShowIgnored);
        foreach (var node in nodes)
        {
            FilesTreeHost.Children.Add(BuildFileTreeRow(node, depth, showFullPath: false));
            if (node.IsDirectory && expandedFileFolders.Contains(node.RelativePath))
            {
                if (!ignoredDirCache.TryGetValue(node.RelativePath, out var childIgnored))
                {
                    childIgnored = await currentRepo.GetIgnoredPathsInDirectoryAsync(node.RelativePath, lifetime.Token);
                    if (repo != currentRepo) return;
                    ignoredDirCache[node.RelativePath] = childIgnored;
                }
                await AppendDirectoryNodesAsync(currentRepo, node.RelativePath, depth + 1, statusMap, childIgnored);
            }
        }
    }

    private Border BuildFileTreeRow(WorkspaceTreeNode node, int depth, bool showFullPath)
    {
        var dark = IsDark;
        bool isActive = !node.IsDirectory && activeFileTab != null
            && string.Equals(activeFileTab.RelativePath, node.RelativePath, StringComparison.OrdinalIgnoreCase);
        bool isExpanded = node.IsDirectory && expandedFileFolders.Contains(node.RelativePath);

        var row = new Grid { ColumnSpacing = 5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = new TextBlock
        {
            Text = node.IsDirectory ? (isExpanded ? "▾" : "▸") : " ",
            Width = 12,
            FontSize = 10,
            Foreground = GitXPalette.TextSecondary(dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(chevron);

        var icon = new FontIcon
        {
            Glyph = node.IsDirectory ? (isExpanded ? "\uED25" : "\uE8B7") : "\uE8A5",
            FontSize = 12,
            Foreground = node.IsDirectory
                ? GitXPalette.AccentBrush(dark)
                : node.GitCode.HasValue
                    ? GitXPalette.ChangeBrush(node.GitCode.Value, dark)
                    : GitXPalette.TextSecondary(dark),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, 1);
        row.Children.Add(icon);

        var label = new TextBlock
        {
            Text = showFullPath ? node.RelativePath : node.Name,
            FontSize = UI.Body(12),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = node.IsIgnored ? 0.55 : 1.0,
            Foreground = node.GitCode.HasValue
                ? GitXPalette.ChangeBrush(node.GitCode.Value, dark)
                : GitXPalette.TextPrimary(dark),
            FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
        };
        Grid.SetColumn(label, 2);
        row.Children.Add(label);

        if (node.GitCode.HasValue)
        {
            var badge = new TextBlock
            {
                Text = node.GitCode.Value.ToString(),
                FontFamily = GitXPalette.MonoFont,
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = GitXPalette.ChangeBrush(node.GitCode.Value, dark),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(badge, 3);
            row.Children.Add(badge);
        }
        else if (node.IsDirectory && node.HasDirtyDescendant)
        {
            var dot = new Border
            {
                Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                Background = GitXPalette.AccentBrush(dark),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dot, 3);
            row.Children.Add(dot);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6 + depth * 14, 4, 8, 4),
            Background = isActive ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.TransparentBrush,
            Child = row
        };
        ToolTipService.SetToolTip(border, node.RelativePath);

        border.PointerEntered += (_, _) =>
        {
            if (!isActive) border.Background = GitXPalette.SurfaceHoverBrush(dark);
        };
        border.PointerExited += (_, _) =>
        {
            if (!isActive) border.Background = GitXPalette.TransparentBrush;
        };
        border.Tapped += async (_, _) =>
        {
            if (node.IsDirectory)
            {
                if (!expandedFileFolders.Add(node.RelativePath))
                    expandedFileFolders.Remove(node.RelativePath);
                await RenderFilesTreeAsync();
            }
            else
            {
                await OpenFileInFilesTabAsync(node.RelativePath);
            }
        };

        border.ContextFlyout = LazyMenu(m => BuildFileTreeNodeContextMenu(m, node));
        return border;
    }

    private void BuildFileTreeNodeContextMenu(MenuFlyout menu, WorkspaceTreeNode node)
    {
        if (repo == null) return;
        string targetParentDir = node.IsDirectory
            ? node.RelativePath
            : (node.RelativePath.Contains('/') ? node.RelativePath[..node.RelativePath.LastIndexOf('/')] : "");

        if (!node.IsDirectory)
        {
            Entry(menu, T("打开编辑", "Open in Editor"), () => OpenFileInFilesTabAsync(node.RelativePath));
            if (FileEditorHost.SupportsRichPreview(node.RelativePath))
                Entry(menu, T("分屏预览", "Open Split Preview"), () => OpenFileInFilesTabAsync(node.RelativePath, initialPreviewMode: "split"));
            menu.Items.Add(new MenuFlyoutSeparator());
            Entry(menu, T("文件历史 (--follow)…", "File history (--follow)…"), () => OpenFileHistory(node.RelativePath));
            Entry(menu, T("逐行追溯 (Blame)…", "Git Blame…"), () => OpenBlame(node.RelativePath));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        Entry(menu, T("新建文件…", "New file…"), () => CreateFileDialogAsync(targetParentDir));
        Entry(menu, T("新建文件夹…", "New folder…"), () => CreateFolderDialogAsync(targetParentDir));
        menu.Items.Add(new MenuFlyoutSeparator());
        Entry(menu, T("重命名…", "Rename…"), () => RenamePathDialogAsync(node.RelativePath, node.IsDirectory));
        Entry(menu, T("删除…", "Delete…"), () => DeletePathDialogAsync(node.RelativePath, node.IsDirectory));
        menu.Items.Add(new MenuFlyoutSeparator());
        Entry(menu, T("复制相对路径", "Copy relative path"), () =>
        {
            var pkg = new DataPackage();
            pkg.SetText(node.RelativePath);
            Clipboard.SetContent(pkg);
            Notice.Text = T($"已复制路径：{node.RelativePath}", $"Copied path: {node.RelativePath}");
            return Task.CompletedTask;
        });
        Entry(menu, T("在资源管理器中显示", "Show in Explorer"), () =>
        {
            var full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, node.RelativePath);
            OpenInExplorer(full, selectFile: !node.IsDirectory);
            return Task.CompletedTask;
        });
    }

    private async Task OpenFileInFilesTabAsync(string relativePath, int? line = null, string? initialPreviewMode = null)
    {
        if (repo == null) return;
        var norm = WorkspaceFileService.NormalizeRelativePath(relativePath);
        if (topMode != "workspace") SetTopMode("workspace", refresh: false);
        if (workspaceTab != "files") SetWorkspaceTab("files", refresh: false);

        // Expand ancestor folders in tree
        var parts = norm.Split('/');
        if (parts.Length > 1)
        {
            string acc = "";
            for (int i = 0; i < parts.Length - 1; i++)
            {
                acc = i == 0 ? parts[i] : $"{acc}/{parts[i]}";
                expandedFileFolders.Add(acc);
            }
        }

        // Snapshot current dirty tab before switching
        await SnapshotCurrentActiveFileTabAsync();

        var existing = openFileTabs.FirstOrDefault(t => string.Equals(t.RelativePath, norm, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            if (initialPreviewMode != null && FileEditorHost.SupportsRichPreview(norm))
                existing.PreviewMode = initialPreviewMode;
            activeFileTab = existing;
            await ActivateFileTabAsync(existing, line);
            await RenderFilesTreeAsync();
            return;
        }

        var tab = new OpenFileTab
        {
            RelativePath = norm,
            PreviewMode = initialPreviewMode ?? "code"
        };
        openFileTabs.Add(tab);
        activeFileTab = tab;
        await ActivateFileTabAsync(tab, line);
        await RenderFilesTreeAsync();
    }

    private async Task SnapshotCurrentActiveFileTabAsync()
    {
        if (activeFileTab == null || filesEditorHost == null || !filesEditorHost.IsInitialized) return;
        if (activeFileTab.IsImage || activeFileTab.IsBinary || activeFileTab.SizeCategory == FileSizeCategory.TooLarge) return;
        var text = await filesEditorHost.RequestContentAsync(lifetime.Token);
        if (text != null)
        {
            activeFileTab.CachedContent = text;
            activeFileTab.IsDirty = filesEditorHost.IsDirty;
        }
    }

    private async Task ActivateFileTabAsync(OpenFileTab tab, int? line = null, TextFileEncoding? forceEncoding = null)
    {
        if (repo == null) return;
        filesLoadCts?.Cancel();
        filesLoadCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = filesLoadCts.Token;

        RenderFileTabsBar();
        UpdateFilesToolbarState();
        FilesExternalBanner.Visibility = Visibility.Collapsed;
        FilesImageHost.Child = null;
        FilesImageHost.Visibility = Visibility.Collapsed;

        try
        {
            if (ImageDiff.IsSupportedImagePath(tab.RelativePath))
            {
                tab.IsImage = true;
                tab.IsBinary = true;
                tab.IsReadOnly = true;
                FilesMonacoHost.Visibility = Visibility.Collapsed;
                FilesEmptyHint.Visibility = Visibility.Collapsed;
                FilesEditorStatusBar.Visibility = Visibility.Collapsed;
                var imgSource = new ImageDiffSource(null, tab.RelativePath, null, new ImageRevisionRef.WorkingTree());
                var panel = await BuildImageDiffPanelAsync(repo, imgSource, token);
                if (token.IsCancellationRequested || activeFileTab != tab) return;
                FilesImageHost.Child = panel;
                FilesImageHost.Visibility = Visibility.Visible;
                UpdateFilesToolbarState();
                return;
            }

            if (tab.CachedContent == null || forceEncoding.HasValue)
            {
                var loaded = await WorkspaceFileService.ReadWorkspaceFileAsync(repo.Root, tab.RelativePath, forceEncoding, token);
                if (token.IsCancellationRequested || activeFileTab != tab) return;
                tab.IsImage = false;
                tab.IsBinary = loaded.IsBinary;
                tab.SizeCategory = loaded.SizeCategory;
                tab.Encoding = loaded.Encoding;
                tab.LineEnding = loaded.LineEnding;
                tab.ByteSize = loaded.ByteSize;
                tab.DiskHash = loaded.ContentHash;
                tab.DiskLastWriteUtc = loaded.LastWriteUtc;
                tab.IsReadOnly = loaded.IsBinary || loaded.SizeCategory != FileSizeCategory.Normal;
                tab.CachedContent = loaded.Text;
                tab.IsDirty = false;
                tab.HasExternalConflict = false;
                tab.DeletedExternally = false;
                tab.BaselineHeadText = loaded.IsBinary || loaded.SizeCategory != FileSizeCategory.Normal
                    ? null
                    : await repo.ReadBlobTextOrNullAsync($"HEAD:{tab.RelativePath}", loaded.Encoding, token: token);
            }

            if (tab.SizeCategory == FileSizeCategory.TooLarge)
            {
                FilesMonacoHost.Visibility = Visibility.Collapsed;
                FilesEmptyHint.Text = T(
                    $"文件体积 ({FormatBytes(tab.ByteSize)}) 超过 10 MB，请在外部编辑器中查看。",
                    $"File size ({FormatBytes(tab.ByteSize)}) exceeds 10 MB. Open in an external editor.");
                FilesEmptyHint.Visibility = Visibility.Visible;
                UpdateFilesToolbarState();
                return;
            }

            if (tab.IsBinary)
            {
                FilesMonacoHost.Visibility = Visibility.Collapsed;
                FilesEmptyHint.Text = T(
                    $"二进制文件（{FormatBytes(tab.ByteSize)}），无法作为文本编辑。",
                    $"Binary file ({FormatBytes(tab.ByteSize)}) cannot be edited as text.");
                FilesEmptyHint.Visibility = Visibility.Visible;
                UpdateFilesToolbarState();
                return;
            }

            var host = GetOrCreateFilesEditorHost();
            bool ok = await host.LoadCodeAsync(
                repo.Root,
                tab.RelativePath,
                tab.CachedContent ?? "",
                tab.BaselineHeadText,
                readOnly: tab.IsReadOnly,
                state: State,
                previewMode: tab.PreviewMode,
                line: line,
                token: token);
            if (token.IsCancellationRequested || activeFileTab != tab) return;

            if (!ok)
            {
                FilesMonacoHost.Visibility = Visibility.Collapsed;
                FilesEmptyHint.Text = T(
                    $"内置编辑器不可用（{host.LastInitError ?? "缺少 WebView2 Runtime"}）。",
                    $"Built-in editor unavailable ({host.LastInitError ?? "Missing WebView2 Runtime"}).");
                FilesEmptyHint.Visibility = Visibility.Visible;
                return;
            }

            if (tab.IsDirty)
            {
                // Preserve dirty indicator when returning to an already-edited tab.
                RenderFileTabsBar();
            }

            FilesEmptyHint.Visibility = Visibility.Collapsed;
            FilesMonacoHost.Visibility = Visibility.Visible;
            RenderFilesExternalBannerIfNeeded(tab);
            UpdateFilesToolbarState();
            RenderFilesStatusBar();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            FilesMonacoHost.Visibility = Visibility.Collapsed;
            FilesEmptyHint.Text = ex.Message;
            FilesEmptyHint.Visibility = Visibility.Visible;
        }
    }

    private void RenderFileTabsBar()
    {
        FilesTabsHost.Children.Clear();
        var dark = IsDark;
        foreach (var tab in openFileTabs)
        {
            var captured = tab;
            bool isActive = ReferenceEquals(tab, activeFileTab);

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (tab.IsDirty)
            {
                row.Children.Add(new Border
                {
                    Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                    Background = GitXPalette.GetBrush(Color.FromArgb(255, 0xF5, 0x9E, 0x0B)),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            row.Children.Add(new TextBlock
            {
                Text = tab.FileName,
                FontSize = UI.Body(11.5),
                FontWeight = isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = isActive ? GitXPalette.TextPrimary(dark) : GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center
            });
            var closeBtn = new Button
            {
                Content = "×",
                FontSize = 11,
                Padding = new Thickness(4, 0, 4, 1),
                MinWidth = 0, MinHeight = 0,
                CornerRadius = new CornerRadius(4),
                Background = GitXPalette.TransparentBrush,
                Foreground = GitXPalette.TextSecondary(dark),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            closeBtn.Tapped += (_, e) => e.Handled = true;
            closeBtn.Click += async (_, _) =>
            {
                await CloseFileTabAsync(captured);
            };
            row.Children.Add(closeBtn);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 4, 6, 4),
                Background = isActive ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark),
                BorderBrush = isActive ? GitXPalette.AccentBrush(dark) : GitXPalette.CardBorderBrush(dark),
                BorderThickness = new Thickness(1),
                Child = row
            };
            ToolTipService.SetToolTip(pill, tab.RelativePath);
            pill.Tapped += async (_, _) =>
            {
                if (ReferenceEquals(activeFileTab, captured)) return;
                await SnapshotCurrentActiveFileTabAsync();
                activeFileTab = captured;
                await ActivateFileTabAsync(captured);
                await RenderFilesTreeAsync();
            };
            pill.ContextFlyout = LazyMenu(m =>
            {
                Entry(m, T("关闭标签", "Close Tab"), () => CloseFileTabAsync(captured));
                Entry(m, T("关闭其他标签", "Close Others"), async () =>
                {
                    foreach (var other in openFileTabs.Where(x => !ReferenceEquals(x, captured)).ToArray())
                        if (!await CloseFileTabAsync(other)) break;
                });
                Entry(m, T("关闭全部标签", "Close All"), async () =>
                {
                    foreach (var item in openFileTabs.ToArray())
                        if (!await CloseFileTabAsync(item)) break;
                });
            });
            FilesTabsHost.Children.Add(pill);
        }
    }

    private async Task<bool> CloseFileTabAsync(OpenFileTab tab)
    {
        if (ReferenceEquals(tab, activeFileTab))
            await SnapshotCurrentActiveFileTabAsync();

        if (tab.IsDirty)
        {
            var choice = await PromptUnsavedChoiceAsync(tab.RelativePath);
            if (choice == UnsavedActionChoice.Cancel) return false;
            if (choice == UnsavedActionChoice.Save && repo != null && tab.CachedContent != null)
            {
                var saved = await WorkspaceFileService.SaveWorkspaceFileAsync(
                    repo.Root, tab.RelativePath, tab.CachedContent, tab.Encoding, tab.LineEnding, lifetime.Token);
                selfSaveTracker.Record(WorkspaceFileService.ResolveSafeFullPath(repo.Root, tab.RelativePath), saved.ContentHash);
                tab.IsDirty = false;
            }
        }

        int idx = openFileTabs.IndexOf(tab);
        if (idx >= 0) openFileTabs.RemoveAt(idx);

        if (ReferenceEquals(activeFileTab, tab))
        {
            activeFileTab = openFileTabs.Count > 0 ? openFileTabs[Math.Min(idx, openFileTabs.Count - 1)] : null;
            if (activeFileTab != null)
            {
                await ActivateFileTabAsync(activeFileTab);
            }
            else
            {
                FilesMonacoHost.Visibility = Visibility.Collapsed;
                FilesImageHost.Child = null;
                FilesImageHost.Visibility = Visibility.Collapsed;
                FilesExternalBanner.Visibility = Visibility.Collapsed;
                FilesEditorStatusBar.Visibility = Visibility.Collapsed;
                FilesEmptyHint.Text = T("从左侧选择文件，或按 Ctrl+P 快速打开任意文件", "Select a file from the tree or press Ctrl+P to quick-open");
                FilesEmptyHint.Visibility = Visibility.Visible;
                if (filesEditorHost is { IsInitialized: true })
                    _ = filesEditorHost.ClearAndSuspendAsync();
            }
        }
        RenderFileTabsBar();
        UpdateFilesToolbarState();
        await RenderFilesTreeAsync();
        return true;
    }

    private async Task SaveActiveFileTabAsync(string? explicitContent = null)
    {
        if (repo == null || activeFileTab == null || activeFileTab.IsReadOnly || activeFileTab.IsBinary || activeFileTab.IsImage)
            return;
        string? content = explicitContent ?? (filesEditorHost != null ? await filesEditorHost.RequestContentAsync(lifetime.Token) : null);
        if (content == null) return;

        try
        {
            var tab = activeFileTab;
            var full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, tab.RelativePath);
            var saved = await WorkspaceFileService.SaveWorkspaceFileAsync(
                repo.Root, tab.RelativePath, content, tab.Encoding, tab.LineEnding, lifetime.Token);
            selfSaveTracker.Record(full, saved.ContentHash);

            tab.CachedContent = content;
            tab.DiskHash = saved.ContentHash;
            tab.DiskLastWriteUtc = saved.LastWriteUtc;
            tab.ByteSize = saved.ByteSize;
            tab.IsDirty = false;
            tab.HasExternalConflict = false;
            tab.DeletedExternally = false;
            filesEditorHost?.MarkSaved();

            FilesExternalBanner.Visibility = Visibility.Collapsed;
            RenderFileTabsBar();
            UpdateFilesToolbarState();
            RenderFilesStatusBar();
            Notice.Text = T(
                $"已保存 {tab.RelativePath} ({TextEncodingHelper.DisplayName(saved.Encoding)} · {TextEncodingHelper.DisplayName(saved.LineEnding)})",
                $"Saved {tab.RelativePath} ({TextEncodingHelper.DisplayName(saved.Encoding)} · {TextEncodingHelper.DisplayName(saved.LineEnding)})");
            QueueRefresh();
        }
        catch (Exception ex)
        {
            Notice.Text = T($"保存失败：{ex.Message}", $"Save failed: {ex.Message}");
        }
    }

    private async Task CheckOpenFileTabsExternalChangesAsync()
    {
        if (repo == null || openFileTabs.Count == 0) return;
        foreach (var tab in openFileTabs.ToArray())
        {
            if (tab.IsImage || tab.IsBinary || tab.SizeCategory == FileSizeCategory.TooLarge) continue;
            try
            {
                var full = WorkspaceFileService.ResolveSafeFullPath(repo.Root, tab.RelativePath);
                var status = await WorkspaceFileService.CheckExternalModificationAsync(
                    repo.Root, tab.RelativePath, tab.DiskHash, tab.DiskLastWriteUtc, lifetime.Token);
                if (!status.ChangedExternally) continue;
                if (status.Exists && selfSaveTracker.WasRecentlySaved(full, status.DiskHash)) continue;

                if (!status.Exists)
                {
                    tab.DeletedExternally = true;
                    tab.HasExternalConflict = true;
                    if (ReferenceEquals(tab, activeFileTab)) RenderFilesExternalBannerIfNeeded(tab);
                    continue;
                }

                if (!tab.IsDirty)
                {
                    var fresh = await WorkspaceFileService.ReadWorkspaceFileAsync(repo.Root, tab.RelativePath, tab.Encoding, lifetime.Token);
                    tab.CachedContent = fresh.Text;
                    tab.DiskHash = fresh.ContentHash;
                    tab.DiskLastWriteUtc = fresh.LastWriteUtc;
                    tab.ByteSize = fresh.ByteSize;
                    tab.HasExternalConflict = false;
                    tab.DeletedExternally = false;
                    if (ReferenceEquals(tab, activeFileTab))
                    {
                        filesEditorHost?.ReloadContent(fresh.Text, markClean: true);
                        RenderFilesStatusBar();
                    }
                }
                else
                {
                    tab.HasExternalConflict = true;
                    if (ReferenceEquals(tab, activeFileTab)) RenderFilesExternalBannerIfNeeded(tab);
                }
            }
            catch { }
        }
    }

    private void RenderFilesExternalBannerIfNeeded(OpenFileTab tab)
    {
        if (!tab.HasExternalConflict && tab.SizeCategory != FileSizeCategory.LargeReadOnly)
        {
            FilesExternalBanner.Visibility = Visibility.Collapsed;
            FilesExternalBanner.Child = null;
            return;
        }

        var dark = IsDark;
        var tint = Color.FromArgb(255, 0xD9, 0x77, 0x06);
        FilesExternalBanner.Background = GitXPalette.GetBrush(Color.FromArgb(dark ? (byte)36 : (byte)22, tint.R, tint.G, tint.B));
        FilesExternalBanner.BorderBrush = GitXPalette.GetBrush(Color.FromArgb(dark ? (byte)90 : (byte)64, tint.R, tint.G, tint.B));

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        string msg = tab.DeletedExternally
            ? T("该文件已在磁盘上被删除，保存将重新创建该文件。", "This file was deleted on disk. Saving will recreate it.")
            : tab.HasExternalConflict
                ? T("文件已在外部被修改，且当前编辑器有未保存更改。", "File changed on disk while you have unsaved edits.")
                : T("大文件（>2 MB）以只读模式打开。", "Large file (>2 MB) opened in read-only mode.");

        row.Children.Add(new TextBlock
        {
            Text = msg, FontSize = 11.5, Foreground = GitXPalette.TextPrimary(dark),
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        });

        if (tab.HasExternalConflict && !tab.DeletedExternally)
        {
            var reloadBtn = new Button
            {
                Content = T("重新加载磁盘内容", "Reload from Disk"),
                FontSize = 11, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 3, 9, 3),
                Background = GitXPalette.AccentSoftBrush(dark), Foreground = GitXPalette.AccentBrush(dark),
                BorderThickness = new Thickness(0)
            };
            reloadBtn.Click += async (_, _) =>
            {
                tab.CachedContent = null;
                tab.IsDirty = false;
                tab.HasExternalConflict = false;
                await ActivateFileTabAsync(tab);
            };
            Grid.SetColumn(reloadBtn, 1);
            row.Children.Add(reloadBtn);

            var keepBtn = new Button
            {
                Content = T("保留当前编辑", "Keep Mine"),
                FontSize = 11, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 3, 9, 3),
                Background = GitXPalette.PillBrush(dark), BorderThickness = new Thickness(0)
            };
            keepBtn.Click += (_, _) =>
            {
                tab.HasExternalConflict = false;
                FilesExternalBanner.Visibility = Visibility.Collapsed;
            };
            Grid.SetColumn(keepBtn, 2);
            row.Children.Add(keepBtn);
        }

        FilesExternalBanner.Child = row;
        FilesExternalBanner.Visibility = Visibility.Visible;
    }

    private void UpdateFilesToolbarState()
    {
        var dark = IsDark;
        var tab = activeFileTab;
        bool hasText = tab != null && !tab.IsBinary && !tab.IsImage && tab.SizeCategory != FileSizeCategory.TooLarge;

        FilesActivePathText.Text = tab?.RelativePath ?? T("未打开文件", "No file open");
        FilesSaveBtn.IsEnabled = hasText && !tab!.IsReadOnly && tab.IsDirty;
        FilesFindBtn.IsEnabled = hasText;
        FilesReadOnlyBtn.IsEnabled = hasText && tab!.SizeCategory == FileSizeCategory.Normal;
        FilesReadOnlyBtn.Content = (tab?.IsReadOnly ?? false) ? T("🔓 解锁编辑", "🔓 Unlock") : T("🔒 只读锁", "🔒 Read-only");
        FilesReadOnlyBtn.Background = (tab?.IsReadOnly ?? false) ? GitXPalette.AccentSoftBrush(dark) : GitXPalette.PillBrush(dark);
        FilesReadOnlyBtn.Foreground = (tab?.IsReadOnly ?? false) ? GitXPalette.AccentBrush(dark) : GitXPalette.TextPrimary(dark);
        FilesHistoryBtn.IsEnabled = tab != null;
        FilesBlameBtn.IsEnabled = tab != null && !tab.IsBinary;

        bool supportsRich = hasText && FileEditorHost.SupportsRichPreview(tab!.RelativePath);
        FilesRichPreviewToggle.Visibility = supportsRich ? Visibility.Visible : Visibility.Collapsed;
        if (supportsRich)
            StyleRichPreviewTogglePair(FilesModeCodeBtn, FilesModeSplitBtn, FilesModePreviewBtn, tab!.PreviewMode);
    }

    private void RenderFilesStatusBar()
    {
        var tab = activeFileTab;
        if (tab == null || tab.IsBinary || tab.IsImage || tab.SizeCategory == FileSizeCategory.TooLarge)
        {
            FilesEditorStatusBar.Visibility = Visibility.Collapsed;
            return;
        }
        FilesEditorStatusBar.Visibility = Visibility.Visible;
        FilesEditorStatusBar.Child = BuildEditorStatusBarContent(
            relativePath: tab.RelativePath,
            encoding: tab.Encoding,
            lineEnding: tab.LineEnding,
            byteSize: tab.ByteSize,
            cursor: filesCursor,
            readOnly: tab.IsReadOnly,
            isDirty: tab.IsDirty,
            changeHunkCount: null,
            onGotoLine: () => filesEditorHost?.RunAction("gotoLine"),
            onReopenEncoding: enc => _ = ReopenActiveFileTabWithEncodingAsync(enc),
            onSaveEncoding: enc => _ = ConvertActiveFileTabEncodingOrEolAsync(enc, tab.LineEnding),
            onConvertLineEnding: eol => _ = ConvertActiveFileTabEncodingOrEolAsync(tab.Encoding, eol));
    }

    private async Task ReopenActiveFileTabWithEncodingAsync(TextFileEncoding encoding)
    {
        if (activeFileTab == null) return;
        if (activeFileTab.IsDirty)
        {
            if (!await Ask(T("放弃未保存更改并按新编码重新读取？", "Discard unsaved edits and reopen with encoding?"),
                Note(activeFileTab.RelativePath), T("重新读取", "Reopen")))
                return;
        }
        activeFileTab.CachedContent = null;
        await ActivateFileTabAsync(activeFileTab, forceEncoding: encoding);
    }

    private async Task ConvertActiveFileTabEncodingOrEolAsync(TextFileEncoding encoding, LineEndingStyle lineEnding)
    {
        if (activeFileTab == null || activeFileTab.IsReadOnly) return;
        activeFileTab.Encoding = encoding;
        activeFileTab.LineEnding = lineEnding;
        await SaveActiveFileTabAsync();
    }

    // --- File Management Dialogs ---

    private async Task CreateFileDialogAsync(string parentDir)
    {
        if (repo == null) return;
        var box = new TextBox
        {
            Header = T("相对路径（可含子目录）", "Relative path (subfolders allowed)"),
            Text = parentDir.Length > 0 ? parentDir + "/" : "",
            PlaceholderText = "src/NewFile.cs",
            FontFamily = GitXPalette.MonoFont
        };
        if (!await Ask(T("新建文件", "New File"), Form(box), T("创建并打开", "Create & Open"))) return;
        var rel = WorkspaceFileService.NormalizeRelativePath(box.Text);
        if (rel.Length == 0) return;
        await WorkspaceFileService.CreateFileAsync(repo.Root, rel, "", TextFileEncoding.Utf8, LineEndingStyle.Lf, lifetime.Token);
        cachedRepoFilePaths = null;
        await OpenFileInFilesTabAsync(rel);
        QueueRefresh();
    }

    private async Task CreateFolderDialogAsync(string parentDir)
    {
        if (repo == null) return;
        var box = new TextBox
        {
            Header = T("文件夹相对路径", "Folder relative path"),
            Text = parentDir.Length > 0 ? parentDir + "/" : "",
            PlaceholderText = "src/components",
            FontFamily = GitXPalette.MonoFont
        };
        if (!await Ask(T("新建文件夹", "New Folder"), Form(box), T("创建", "Create"))) return;
        var rel = WorkspaceFileService.NormalizeRelativePath(box.Text);
        if (rel.Length == 0) return;
        WorkspaceFileService.CreateDirectory(repo.Root, rel);
        expandedFileFolders.Add(rel);
        cachedRepoFilePaths = null;
        await RenderFilesTreeAsync();
    }

    private async Task RenamePathDialogAsync(string oldRelativePath, bool isDir)
    {
        if (repo == null) return;
        var box = new TextBox
        {
            Header = T("新路径", "New path"),
            Text = oldRelativePath,
            FontFamily = GitXPalette.MonoFont
        };
        if (!await Ask(isDir ? T("重命名文件夹", "Rename Folder") : T("重命名文件", "Rename File"), Form(box), T("重命名", "Rename")))
            return;
        var next = WorkspaceFileService.NormalizeRelativePath(box.Text);
        if (next.Length == 0 || string.Equals(next, oldRelativePath, StringComparison.Ordinal)) return;

        WorkspaceFileService.RenamePath(repo.Root, oldRelativePath, next);
        // Update any open file tabs under the renamed path
        foreach (var tab in openFileTabs)
        {
            if (string.Equals(tab.RelativePath, oldRelativePath, StringComparison.OrdinalIgnoreCase))
                tab.RelativePath = next;
            else if (isDir && tab.RelativePath.StartsWith(oldRelativePath + "/", StringComparison.OrdinalIgnoreCase))
                tab.RelativePath = next + tab.RelativePath[oldRelativePath.Length..];
        }
        cachedRepoFilePaths = null;
        RenderFileTabsBar();
        UpdateFilesToolbarState();
        await RenderFilesTreeAsync();
        QueueRefresh();
    }

    private async Task DeletePathDialogAsync(string relativePath, bool isDir)
    {
        if (repo == null) return;
        var msg = isDir
            ? T($"将永久删除文件夹及其全部内容：\n{relativePath}", $"Permanently delete folder and all its contents:\n{relativePath}")
            : T($"将永久删除文件：\n{relativePath}", $"Permanently delete file:\n{relativePath}");
        if (!await Ask(T("确认删除？", "Confirm Delete?"), Note(msg), T("删除", "Delete"))) return;

        WorkspaceFileService.DeletePath(repo.Root, relativePath);
        var affected = openFileTabs.Where(t =>
            string.Equals(t.RelativePath, relativePath, StringComparison.OrdinalIgnoreCase)
            || (isDir && t.RelativePath.StartsWith(relativePath + "/", StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach (var tab in affected)
        {
            tab.IsDirty = false;
            await CloseFileTabAsync(tab);
        }
        cachedRepoFilePaths = null;
        await RenderFilesTreeAsync();
        QueueRefresh();
    }

    // --- Ctrl+P Quick Open File Picker ---

    private async Task OpenQuickFilePickerAsync()
    {
        if (repo == null) return;
        var currentRepo = repo;
        cachedRepoFilePaths ??= await currentRepo.ListWorkspaceFilesAsync(filesShowIgnored, lifetime.Token);
        if (repo != currentRepo) return;

        var dark = IsDark;
        var allPaths = cachedRepoFilePaths;
        var statusMap = WorkspaceFileService.BuildStatusMap(snapshot);

        var query = new TextBox
        {
            PlaceholderText = T("输入文件名或模糊路径片段（如 mwx / readme）…", "Type filename or fuzzy path (e.g. wfs / readme)…"),
            FontFamily = GitXPalette.MonoFont
        };
        var list = new ListView { Height = 320, MinWidth = 520 };
        ContentDialog? activeDialog = null;
        string? acceptedPath = null;

        void Fill()
        {
            list.Items.Clear();
            var matches = WorkspaceFileService.FuzzyFilterPaths(allPaths, query.Text, limit: 150);
            foreach (var p in matches)
            {
                var (fileName, dir) = SplitFilePath(p);
                char? code = statusMap.TryGetValue(p, out var c) ? c : null;
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock
                {
                    Text = fileName, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = code.HasValue ? GitXPalette.ChangeBrush(code.Value, dark) : GitXPalette.TextPrimary(dark),
                    VerticalAlignment = VerticalAlignment.Center
                });
                var dirText = new TextBlock
                {
                    Text = dir, FontSize = 11, Foreground = GitXPalette.TextSecondary(dark),
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(dirText, 1);
                row.Children.Add(dirText);
                if (code.HasValue)
                {
                    var badge = new TextBlock
                    {
                        Text = code.Value.ToString(), FontFamily = GitXPalette.MonoFont, FontSize = 10.5,
                        Foreground = GitXPalette.ChangeBrush(code.Value, dark), VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(badge, 2);
                    row.Children.Add(badge);
                }
                list.Items.Add(new ListViewItem
                {
                    Content = row, Tag = p,
                    Padding = new Thickness(8, 5, 8, 5),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                });
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        query.TextChanged += (_, _) => Fill();
        query.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Down && list.Items.Count > 0)
            {
                list.SelectedIndex = Math.Min(list.Items.Count - 1, list.SelectedIndex + 1);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Up && list.Items.Count > 0)
            {
                list.SelectedIndex = Math.Max(0, list.SelectedIndex - 1);
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Enter && list.SelectedItem is ListViewItem { Tag: string p })
            {
                acceptedPath = p;
                e.Handled = true;
                activeDialog?.Hide();
            }
        };
        list.DoubleTapped += (_, _) =>
        {
            if (list.SelectedItem is ListViewItem { Tag: string p })
            {
                acceptedPath = p;
                activeDialog?.Hide();
            }
        };

        Fill();
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot,
            RequestedTheme = Shell.RequestedTheme,
            Title = T("快速打开文件 (Ctrl+P)", "Quick Open File (Ctrl+P)"),
            Content = Form(query, list),
            PrimaryButtonText = T("打开", "Open"),
            CloseButtonText = T("取消", "Cancel"),
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.Resources["ContentDialogMaxWidth"] = 620.0;
        activeDialog = dialog;
        var res = await dialog.ShowAsync();
        var chosen = acceptedPath ?? (res == ContentDialogResult.Primary && list.SelectedItem is ListViewItem { Tag: string sel } ? sel : null);
        if (!string.IsNullOrEmpty(chosen))
            await OpenFileInFilesTabAsync(chosen);
    }

    // --- XAML Event Handlers for FilesPane ---

    private async void QuickOpenFileClicked(object sender, RoutedEventArgs args) =>
        await Execute(OpenQuickFilePickerAsync);

    private async void FilesNewFileClicked(object sender, RoutedEventArgs args) =>
        await Execute(() => CreateFileDialogAsync(""));

    private async void FilesNewFolderClicked(object sender, RoutedEventArgs args) =>
        await Execute(() => CreateFolderDialogAsync(""));

    private async void FilesShowIgnoredClicked(object sender, RoutedEventArgs args)
    {
        filesShowIgnored = !filesShowIgnored;
        cachedRepoFilePaths = null;
        await RenderFilesTreeAsync();
    }

    private async void FilesRefreshTreeClicked(object sender, RoutedEventArgs args) =>
        await RefreshFilesViewAsync(reloadTreeOnly: true);

    private async void FilesTreeFilterChanged(object sender, TextChangedEventArgs args) =>
        await RenderFilesTreeAsync();

    private void FilesPreviewModeCodeClicked(object sender, RoutedEventArgs args) => SetFilesRichPreviewMode("code");
    private void FilesPreviewModeSplitClicked(object sender, RoutedEventArgs args) => SetFilesRichPreviewMode("split");
    private void FilesPreviewModePreviewClicked(object sender, RoutedEventArgs args) => SetFilesRichPreviewMode("preview");

    private void SetFilesRichPreviewMode(string mode)
    {
        if (activeFileTab == null) return;
        activeFileTab.PreviewMode = mode;
        filesEditorHost?.SetPreviewMode(mode);
        UpdateFilesToolbarState();
    }

    private async void FilesSaveClicked(object sender, RoutedEventArgs args) =>
        await SaveActiveFileTabAsync();

    private void FilesFindClicked(object sender, RoutedEventArgs args) =>
        filesEditorHost?.RunAction("find");

    private void FilesReadOnlyClicked(object sender, RoutedEventArgs args)
    {
        if (activeFileTab == null || activeFileTab.SizeCategory != FileSizeCategory.Normal) return;
        activeFileTab.IsReadOnly = !activeFileTab.IsReadOnly;
        filesEditorHost?.SetReadOnly(activeFileTab.IsReadOnly);
        UpdateFilesToolbarState();
        RenderFilesStatusBar();
    }

    private async void FilesHistoryClicked(object sender, RoutedEventArgs args)
    {
        if (repo != null && activeFileTab != null)
            await Execute(() => OpenFileHistory(activeFileTab.RelativePath));
    }

    private async void FilesBlameClicked(object sender, RoutedEventArgs args)
    {
        if (repo != null && activeFileTab != null)
            await Execute(() => OpenBlame(activeFileTab.RelativePath));
    }

    // --- FilesTree Splitter ---

    private void FilesSplitterPressed(object sender, PointerRoutedEventArgs e)
    {
        if (repo == null) return;
        draggingFilesSplitter = true;
        filesSplitterStartX = e.GetCurrentPoint(FilesPane).Position.X;
        filesSplitterStartWidth = FilesTreeCol.ActualWidth > 0 ? FilesTreeCol.ActualWidth : ActiveProject.EffectiveFilesTreeWidth();
        FilesSplitter.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void FilesSplitterMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!draggingFilesSplitter || repo == null) return;
        double delta = e.GetCurrentPoint(FilesPane).Position.X - filesSplitterStartX;
        double next = Math.Clamp(filesSplitterStartWidth + delta, Project.MinFilesTreeWidth, Project.MaxFilesTreeWidth);
        FilesTreeCol.Width = new GridLength(Math.Round(next));
        e.Handled = true;
    }

    private void FilesSplitterReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!draggingFilesSplitter) return;
        draggingFilesSplitter = false;
        FilesSplitter.ReleasePointerCaptures();
        if (repo != null)
        {
            ActiveProject.FilesTreeWidth = Math.Round(FilesTreeCol.ActualWidth);
            Save();
        }
        e.Handled = true;
    }

    private void FilesSplitterCanceled(object sender, PointerRoutedEventArgs e)
    {
        draggingFilesSplitter = false;
        FilesSplitter.ReleasePointerCaptures();
    }

    private void FilesSplitterDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        FilesTreeCol.Width = new GridLength(Project.DefaultFilesTreeWidth);
        if (repo != null)
        {
            ActiveProject.FilesTreeWidth = null;
            Save();
        }
    }
}
