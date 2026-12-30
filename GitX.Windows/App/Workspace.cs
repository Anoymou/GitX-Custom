using GitX.Client;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private static readonly string SettingsFile = AppIdentity.WorkspaceFilePath;
    private static WorkspaceState State = new();
    private static bool initialized;
    private readonly List<Project> tabs = [];
    private readonly List<Project> recent = [];
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly List<(string Title, MenuFlyout Flyout)> collectedMenus = [];
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private bool indexOnlyRefresh;
    private bool checkingIndex;
    private CancellationTokenSource? workspaceRefresh;
    private readonly WorkspaceRefreshQueue refreshQueue = new();
    private Project ActiveProject => State.Remember(repo!.Root);

    private void InitializeWorkspace()
    {
        if (!initialized)
        {
            try { State = WorkspaceState.Load(SettingsFile); }
            catch (Exception ex)
            {
                if (File.Exists(SettingsFile)) File.Copy(SettingsFile, SettingsFile + "." + Guid.NewGuid() + ".bak");
                ToolTipService.SetToolTip(RepoName, ex.Message);
            }
            initialized = true;
        }
        GitXPalette.ConfigureRepoAccent(State.RepoAccentMode, State.FixedRepoAccentIndex);
        GitXPalette.ConfigureLayout(State.Layout);
        if (Enum.TryParse<ElementTheme>(State.Theme, out var theme)) Shell.RequestedTheme = theme;
        Shell.Loaded += StartupUpdate;
        Shortcut(VirtualKey.O, OpenRepositoryFolderInteractiveAsync);
        Shortcut(VirtualKey.K, Library);
        Shortcut(VirtualKey.P, OpenQuickFilePickerAsync);
        Shortcut(VirtualKey.Tab, () => recent.Count < 2 ? Task.CompletedTask : Switch(recent[1].Root));
        Shortcut(VirtualKey.W, () => repo == null ? Task.CompletedTask : CloseTab(ActiveProject));
        Shortcut(VirtualKey.N, () => NewWindow());
        ShortcutWithMod(VirtualKey.Number1, VirtualKeyModifiers.Menu, () => repo != null ? SwitchWorkspaceTabGuardedAsync("changes") : Task.CompletedTask);
        ShortcutWithMod(VirtualKey.Number2, VirtualKeyModifiers.Menu, () => repo != null ? SwitchWorkspaceTabGuardedAsync("history") : Task.CompletedTask);
        ShortcutWithMod(VirtualKey.Number3, VirtualKeyModifiers.Menu, () => repo != null ? SwitchWorkspaceTabGuardedAsync("files") : Task.CompletedTask);
        ShortcutWithMod(VirtualKey.Number4, VirtualKeyModifiers.Menu, () => repo != null ? SwitchWorkspaceTabGuardedAsync("branches") : Task.CompletedTask);
        ShortcutWithMod(VirtualKey.Number5, VirtualKeyModifiers.Menu, () => repo != null ? SwitchWorkspaceTabGuardedAsync("stats") : Task.CompletedTask);
        debounce.Tick += async (_, _) =>
        {
            if (busy || stageTask != null || workspaceRefresh != null) return;
            debounce.Stop();
            if (State.AutoRefresh) await RefreshWorkspace(manual: false, indexOnly: indexOnlyRefresh);
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated)
                ScheduleMemoryTrim();
            else if (repo != null && State.AutoRefresh)
                QueueRefresh();
        };
    }

    private void Shortcut(VirtualKey key, Func<Task> action) =>
        ShortcutWithMod(key, VirtualKeyModifiers.Control, action);

    private void ShortcutWithMod(VirtualKey key, VirtualKeyModifiers modifiers, Func<Task> action)
    {
        var shortcut = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        shortcut.Invoked += async (_, e) => { e.Handled = true; await Execute(action); };
        Shell.KeyboardAccelerators.Add(shortcut);
    }

    private void SaveDraft()
    {
        if (repo != null) ActiveProject.Draft = Message.Text;
    }

    private void Save()
    {
        try { State.Save(SettingsFile); }
        catch (Exception ex) { Notice.Text = ex.Message; }
    }

    private void BuildToolbar()
    {
        collectedMenus.Clear();

        var addMenu = new MenuFlyout();
        Entry(addMenu, T("打开本地仓库  Ctrl+O", "Open repository  Ctrl+O"), OpenRepositoryFolderInteractiveAsync);
        Entry(addMenu, T("克隆仓库…", "Clone repository…"), () => CreateRepository(true));
        Entry(addMenu, T("新建仓库…", "Initialize repository…"), () => CreateRepository(false));
        Entry(addMenu, T("扫描目录…", "Scan folder…"), Scan);
        Entry(addMenu, T("导入 Sourcetree 书签…", "Import Sourcetree…"), Import);
        Entry(addMenu, T("新建分组…", "New group…"), () => CreateGroupDialog());
        addMenu.Items.Add(new MenuFlyoutSeparator());
        Entry(addMenu, T("新建窗口  Ctrl+N", "New window  Ctrl+N"), () => NewWindow());
        AddRepoBtn.Flyout = addMenu;

        var pullMenu = new MenuFlyout();
        Entry(pullMenu, T("拉取 (Pull)", "Pull"), () => repo == null ? Task.CompletedTask : Pull(false));
        Entry(pullMenu, T("拉取并变基 (Rebase)", "Pull with rebase"), () => repo == null ? Task.CompletedTask : Pull(true));
        PullButton.Flyout = pullMenu;

        var pushMenu = new MenuFlyout();
        Entry(pushMenu, T("推送当前分支…", "Push current branch…"), () => repo == null ? Task.CompletedTask : Push());
        Entry(pushMenu, T("获取所有已打开仓库", "Fetch all open projects"), async () =>
        {
            var failures = new List<string>();
            foreach (var p in tabs)
            {
                try { await (await Repository.Open(p.Root, lifetime.Token)).Fetch(lifetime.Token); }
                catch (Exception ex) { failures.Add(p.Name + "  " + ex.Message); }
            }
            if (repo != null) await Load(repo);
            if (failures.Count > 0) Notice.Text = string.Join("\n", failures);
        });
        Entry(pushMenu, T("添加远程仓库…", "Add remote…"), () => repo == null ? Task.CompletedTask : AddRemoteDialog());
        PushButton.Flyout = pushMenu;

        if (repo != null) AddTools();

        MenuFlyout? FindMenu(params string[] names) =>
            collectedMenus.FirstOrDefault(m => names.Contains(m.Title)).Flyout;

        ChangesToolsBtn.Flyout = FindMenu("变更", "Changes");
        CommitActionsBtn.Flyout = FindMenu("提交操作", "Commit");

        var more = new MenuFlyout();
        if (repo != null)
        {
            foreach (var (title, flyout) in collectedMenus)
            {
                if (title is "变更" or "Changes" or "提交操作" or "Commit" or "同步" or "Sync") continue;
                var sub = new MenuFlyoutSubItem { Text = title };
                foreach (var item in flyout.Items.ToArray())
                {
                    flyout.Items.Remove(item);
                    sub.Items.Add(item);
                }
                if (sub.Items.Count > 0) more.Items.Add(sub);
            }
            more.Items.Add(new MenuFlyoutSeparator());
            Entry(more, T("修改名称和分组", "Rename and group"), EditProject);
            Entry(more, T("在新窗口打开", "Open in new window"), () => NewWindow(repo.Root));
            AddExternalAppMenuItems(more, repo.Root);
            more.Items.Add(new MenuFlyoutSeparator());
        }
        UpdateMenu(more);
        Entry(more, T("外观与语言", "Appearance and language"), Appearance);
        MoreToolsButton.Flyout = more;
    }

    private void AddTools()
    {
        if (repo != null) { GitMenus(); ChangesMenu(); IntegrationMenus(); InspectionMenu(); CompareMenu(); }
        StatisticsMenu();
    }

    private MenuFlyout Menu(string title)
    {
        var menu = new MenuFlyout();
        collectedMenus.Add((title, menu));
        return menu;
    }

    private void Entry(MenuFlyout menu, string title, Func<Task> action) =>
        AddMenuItem(menu, title, () => Execute(action));

    private static void AddMenuItem(MenuFlyout menu, string title, Func<Task> onClick)
    {
        var item = new MenuFlyoutItem { Text = title };
        item.Click += async (_, _) => await onClick();
        menu.Items.Add(item);
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private static StackPanel Form(params UIElement[] children)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 310 };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private static ComboBox Choices(string label, IEnumerable<string> choices, int index = 0)
    {
        var box = new ComboBox { Header = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in choices) box.Items.Add(choice);
        if (box.Items.Count > 0) box.SelectedIndex = Math.Clamp(index, 0, box.Items.Count - 1);
        return box;
    }

    private async Task<bool> Ask(string title, UIElement body, string? accept = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.RequestedTheme, Title = title,
            Content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(Shell.ActualHeight - 210, 160, 560) },
            PrimaryButtonText = accept ?? T("确定", "OK"), CloseButtonText = T("取消", "Cancel")
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async Task<string?> Folder()
    {
        try
        {
            return NativeFileDialogs.PickFolder(WindowNative.GetWindowHandle(this), T("选择文件夹", "Select Folder"));
        }
        catch (Exception ex)
        {
            Notice.Text = T($"系统文件夹对话框异常，已切换为手动路径输入：{ex.Message}", $"Native folder dialog failed; enter path manually: {ex.Message}");
            var box = new TextBox
            {
                Header = T("文件夹路径", "Folder path"),
                PlaceholderText = @"C:\Projects\my-repo",
                FontFamily = GitXPalette.MonoFont
            };
            if (!await Ask(T("输入文件夹路径", "Enter Folder Path"), Form(box), T("打开", "Open"))) return null;
            var entered = box.Text.Trim().Trim('"');
            return Directory.Exists(entered) ? entered : null;
        }
    }

    private async Task OpenRepositoryFolderInteractiveAsync()
    {
        if (await Folder() is string folder)
            await OpenLocalFolderAsync(folder);
    }

    private async Task OpenLocalFolderAsync(string path, string? targetGroup = null)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (repo != null && !string.Equals(repo.Root, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!await ConfirmBeforeLeavingCurrentRepoAsync()) return;
        }

        try
        {
            var candidate = await Repository.Open(fullPath, lifetime.Token);
            if (!string.IsNullOrEmpty(targetGroup))
            {
                var proj = State.Remember(candidate.Root);
                proj.Group = targetGroup;
                Save();
            }
            await Load(candidate);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var msg = ex.Message ?? "";
            if (msg.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase)
                || msg.Contains("safe.directory", StringComparison.OrdinalIgnoreCase))
            {
                bool trust = await Ask(
                    T("Git 安全目录校验", "Git Safe Directory Check"),
                    Note(T(
                        $"Git 拒绝打开目录（所有者不一致）：\n{fullPath}\n\n是否将其添加到全局 safe.directory 并立即打开？",
                        $"Git blocked opening this repository due to ownership mismatch:\n{fullPath}\n\nAdd it to global safe.directory and open now?")),
                    T("信任并打开", "Trust & Open"));
                if (!trust) return;
                var gitExe = Commands.FindGit();
                var safePath = fullPath.Replace('\\', '/');
                await Commands.Run(gitExe, fullPath, ["config", "--global", "--add", "safe.directory", safePath], lifetime.Token);
                var candidate = await Repository.Open(fullPath, lifetime.Token);
                if (!string.IsNullOrEmpty(targetGroup))
                {
                    var proj = State.Remember(candidate.Root);
                    proj.Group = targetGroup;
                    Save();
                }
                await Load(candidate);
                return;
            }

            if (msg.Contains("not a git repository", StringComparison.OrdinalIgnoreCase))
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Shell.XamlRoot,
                    RequestedTheme = Shell.RequestedTheme,
                    Title = T("该文件夹还不是 Git 仓库", "Folder Is Not a Git Repository"),
                    Content = Note(T(
                        $"所选目录中未检测到 .git：\n{fullPath}\n\n你可以扫描它的子目录以批量导入其中的 Git 仓库，或直接在此目录初始化一个新 Git 仓库。",
                        $"No .git folder found at:\n{fullPath}\n\nYou can scan subfolders for existing Git repositories, or initialize a new Git repository here.")),
                    PrimaryButtonText = T("扫描子目录仓库", "Scan Subfolders"),
                    SecondaryButtonText = T("初始化并打开", "Init Git & Open"),
                    CloseButtonText = T("取消", "Cancel"),
                    DefaultButton = ContentDialogButton.Primary
                };
                var choice = await dialog.ShowAsync();
                if (choice == ContentDialogResult.Primary)
                {
                    await ScanDirectoryAsync(fullPath);
                }
                else if (choice == ContentDialogResult.Secondary)
                {
                    var createdRoot = await Repository.Create(fullPath, null, lifetime.Token);
                    if (!string.IsNullOrEmpty(targetGroup))
                    {
                        var proj = State.Remember(createdRoot);
                        proj.Group = targetGroup;
                        Save();
                    }
                    await Load(await Repository.Open(createdRoot, lifetime.Token));
                }
                return;
            }

            Notice.Text = msg;
            await ShowInfoDialog(T("无法打开文件夹", "Could Not Open Folder"), $"{fullPath}\n\n{msg}");
        }
    }

    private Task Appearance() => OpenSettings();

    private async Task Switch(string root)
    {
        if (repo != null && !string.Equals(repo.Root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
        {
            if (!await ConfirmBeforeLeavingCurrentRepoAsync()) return;
        }
        await Load(await Repository.Open(root, lifetime.Token));
    }

    private static readonly HashSet<MainWindow> ExtraWindows = [];
    private async Task NewWindow(string? root = null)
    {
        var window = new MainWindow(restoreSession: false);
        ExtraWindows.Add(window);
        window.Closed += (_, _) => ExtraWindows.Remove(window);
        window.Activate();
        if (root != null) await window.Execute(() => window.Switch(root));
    }

    private void ActivateTab(string root)
    {
        var project = State.Remember(root);
        if (!tabs.Contains(project)) tabs.Add(project);
        recent.Remove(project);
        recent.Insert(0, project);
        DrawTabs();
        RenderSidebar();
        BuildToolbar();
        Save();
    }

    private void DrawTabs()
    {
        Tabs.Children.Clear();
        var dark = IsDark;
        var duplicateNames = DuplicateProjectNames();
        foreach (var p in tabs.OrderByDescending(x => x.Pinned))
        {
            bool active = topMode == "workspace" && repo != null
                && string.Equals(p.Root, repo.Root, StringComparison.OrdinalIgnoreCase);
            var label = duplicateNames.Contains(p.Name) && ParentFolderName(p.Root) is { Length: > 0 } parent
                ? $"{parent}/{p.Name}"
                : p.Name;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(GitXPalette.CreateRepoAvatar(p.Name, 18));
            row.Children.Add(new TextBlock
            {
                Text = (p.Pinned ? "◆ " : "") + label,
                FontSize = 12,
                FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = active ? GitXPalette.TextPrimary(dark) : GitXPalette.TextSecondary(dark),
                MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            var closeBtn = new Button
            {
                Content = "×", FontSize = 12, Padding = new Thickness(4, 0, 4, 1),
                Background = GitXPalette.TransparentBrush, BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(5), Foreground = GitXPalette.TextSecondary(dark),
                VerticalAlignment = VerticalAlignment.Center
            };
            closeBtn.Click += async (_, _) => await Execute(() => CloseTab(p));
            row.Children.Add(closeBtn);

            var button = new Button
            {
                Content = row,
                Padding = new Thickness(8, 4, 4, 4),
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(active ? 1 : 0),
                BorderBrush = active ? GitXPalette.CardBorderBrush(dark) : null,
                Background = active ? GitXPalette.CardBrush(dark) : GitXPalette.TransparentBrush
            };
            ToolTipService.SetToolTip(button, p.Root);
            button.Click += async (_, _) => await Execute(() => Switch(p.Root));
            button.ContextFlyout = LazyMenu(menu =>
            {
                Entry(menu, p.Pinned ? T("取消固定", "Unpin") : T("固定", "Pin"), () =>
                {
                    p.Pinned = !p.Pinned;
                    DrawTabs();
                    RenderSidebar();
                    Save();
                    return Task.CompletedTask;
                });
                Entry(menu, T("在新窗口打开", "Open in new window"), () => NewWindow(p.Root));
                AddExternalAppMenuItems(menu, p.Root);
                Entry(menu, T("关闭标签", "Close tab"), () => CloseTab(p));
            });
            Tabs.Children.Add(button);
        }
    }

    private async Task CloseTab(Project p)
    {
        if (repo != null && string.Equals(p.Root, repo.Root, StringComparison.OrdinalIgnoreCase))
        {
            SaveDraft();
            if (recent.Count > 1) await Switch(recent[1].Root);
            else
            {
                StopWatching();
                ResetMergeInsights();
                branchSnapshot = null;
                preview?.Cancel();
                commitPreview?.Cancel();
                pinnedCompareBase = null;
                repo = null;
                snapshot = null;
                commits = [];
                History.ItemsSource = Lines.ItemsSource = CommitDiffLines.ItemsSource = null;
                selectedChange = null;
                changeRows.Clear();
                ChangesListHost.Children.Clear();
                BranchDrawerHost.Children.Clear();
                CommitFilesList.Items.Clear();
                selectedCommitHash = null;
                RepoPath.Text = "";
                Title = "GitX";
                SetTopMode(State.DefaultNonWorkspaceTopMode());
                Localize();
                ScheduleMemoryTrim();
            }
        }
        tabs.Remove(p);
        recent.Remove(p);
        DrawTabs();
        RenderSidebar();
        Save();
    }

    private Task EditProject() => EditProjectDialog(ActiveProject);

    private async Task EditProjectDialog(Project p)
    {
        var alias = new TextBox { Header = T("名称", "Name"), Text = p.Name, CornerRadius = new CornerRadius(8) };
        var groups = AllGroupNames();
        var groupItems = new[] { T("未分组", "Ungrouped") }.Concat(groups).ToArray();
        int selectedIdx = p.Group.Length == 0
            ? 0
            : groups.FindIndex(g => string.Equals(g, p.Group, StringComparison.OrdinalIgnoreCase)) + 1;
        var groupCombo = Choices(T("分组", "Group"), groupItems, Math.Max(0, selectedIdx));
        var newGroup = new TextBox
        {
            Header = T("或新建分组（可选）", "Or new group (optional)"),
            PlaceholderText = T("留空则使用上方选择", "Leave blank to use selection above"),
            CornerRadius = new CornerRadius(8)
        };
        if (!await Ask(T("仓库设置", "Repository settings"), Form(alias, groupCombo, newGroup))) return;
        p.Alias = alias.Text.Trim();
        var typedGroup = newGroup.Text.Trim();
        if (typedGroup.Length > 0)
        {
            p.Group = typedGroup;
            State.AddGroup(typedGroup);
        }
        else
        {
            p.Group = groupCombo.SelectedIndex > 0 ? groups[groupCombo.SelectedIndex - 1] : "";
        }
        if (repo != null && string.Equals(repo.Root, p.Root, StringComparison.OrdinalIgnoreCase))
        {
            RepoName.Text = p.Name;
            RepoAvatar.Content = GitXPalette.CreateRepoAvatar(p.Name, 36);
        }
        DrawTabs();
        RenderSidebar();
        if (topMode == "dashboard") RenderDashboard();
        Save();
    }

    private async Task Library()
    {
        var dark = IsDark;
        var query = new TextBox { PlaceholderText = T("搜索仓库、分组、路径", "Search repositories, groups and paths"), CornerRadius = new CornerRadius(8) };
        var list = new ListView { Height = 300, MinWidth = 420 };
        void FilterLibrary()
        {
            list.Items.Clear();
            var q = query.Text.Trim();
            foreach (var p in State.Projects.OrderByDescending(x => x.Pinned).ThenBy(x => x.Group).ThenBy(x => x.Name))
            {
                repoSummaries.TryGetValue(p.Root, out var s);
                var branch = s is { Available: true } ? s.Branch : "";
                if (q.Length > 0
                    && !p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !p.Root.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !branch.Contains(q, StringComparison.OrdinalIgnoreCase))
                    continue;

                var row = new Grid { ColumnSpacing = 9 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.Children.Add(GitXPalette.CreateRepoAvatar(p.Name, 24));
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
                var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                titleLine.Children.Add(new TextBlock
                {
                    Text = (p.Pinned ? "◆ " : "") + p.Name,
                    FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = GitXPalette.TextPrimary(dark),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (p.Group.Length > 0)
                    titleLine.Children.Add(GitXPalette.CreatePillBadge(p.Group,
                        GitXPalette.AccentBrush(dark).Color, GitXPalette.AccentSoftBrush(dark).Color, 9.5));
                if (branch.Length > 0)
                    titleLine.Children.Add(GitXPalette.CreatePillBadge(branch,
                        GitXPalette.TextSecondary(dark).Color, GitXPalette.PillBrush(dark).Color, 9.5));
                info.Children.Add(titleLine);
                info.Children.Add(new TextBlock
                {
                    Text = p.Root, FontSize = 11,
                    Foreground = GitXPalette.TextSecondary(dark),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                list.Items.Add(new ListViewItem
                {
                    Content = row, Tag = p,
                    Padding = new Thickness(8, 6, 8, 6),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                });
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }
        query.TextChanged += (_, _) => FilterLibrary();
        FilterLibrary();
        if (await Ask(T("快速切换仓库", "Quick switcher"), Form(query, list), T("打开", "Open"))
            && list.SelectedItem is ListViewItem { Tag: Project p }) await Switch(p.Root);
    }

    private void StopWatching()
    {
        debounce.Stop();
        workspaceRefresh?.Cancel();
        foreach (var watcher in watchers) watcher.Dispose();
        watchers.Clear();
    }

    private void QueueRefresh() => QueueRefresh(indexOnly: false);

    private void QueueRefresh(bool indexOnly)
    {
        if (lifetime.IsCancellationRequested || !State.AutoRefresh) return;
        // A working-tree event or activation always wins over an index-only notification.
        indexOnlyRefresh = indexOnly && (!debounce.IsEnabled || indexOnlyRefresh);
        debounce.Stop();
        debounce.Start();
    }

    // Either the foreground command or the cancelled read can finish first.
    private void ResumeManualRefresh()
    {
        if (refreshQueue.TakePending(repo, busy || stageTask != null)) _ = RefreshWorkspace();
    }

    private async Task RefreshWorkspace(bool manual = true, bool indexOnly = false)
    {
        if (repo == null || topMode != "workspace" || lifetime.IsCancellationRequested) return;
        if (!refreshQueue.TryStart(repo, manual, busy || stageTask != null)) return;
        if (manual) debounce.Stop();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        workspaceRefresh = request;
        var owner = repo;
        try
        {
            // An index notification can arrive after our own write has been read back.
            // Check the actual status without discarding concurrent external updates.
            Snapshot? status = null;
            if (indexOnly)
            {
                checkingIndex = true;
                try { status = await owner.Status(request.Token); }
                finally { checkingIndex = false; }
                request.Token.ThrowIfCancellationRequested();
                if (repo != owner || WorkspaceRefresh.SameStatus(snapshot, status)) return;
            }
            await Load(owner, request.Token, status);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!request.IsCancellationRequested) Notice.Text = ex.Message; }
        finally
        {
            workspaceRefresh = null;
            refreshQueue.Finish();
            ResumeManualRefresh();
        }
    }

    private async Task Watch(Repository candidate)
    {
        StopWatching();
        if (!State.AutoRefresh) return;
        try
        {
            var queue = DispatcherQueue;
            var paths = await candidate.WatchPaths(lifetime.Token);
            var gitDirs = paths.Select(p => p == candidate.Root ? Path.Combine(p, ".git") : p)
                .Where(Directory.Exists).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var indexes = gitDirs.Select(dir => Path.Combine(dir, "index")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                var watcher = new FileSystemWatcher(path) { IncludeSubdirectories = true };
                watchers.Add(watcher);
                void Changed(object sender, FileSystemEventArgs args)
                {
                    // A checkbox write reads the index back. Windows also reports the parent
                    // directory's timestamp when Git replaces index.lock with index.
                    bool indexOnly = indexes.Contains(args.FullPath);
                    if (indexOnly && writingIndex) return;
                    if (args.ChangeType == WatcherChangeTypes.Changed && gitDirs.Contains(args.FullPath)) return;
                    var file = args.FullPath.Replace('\\', '/');
                    if (file.EndsWith(".lock") || file.Contains("/.git/objects/") || file.Contains("/.git/logs/")
                        || file.EndsWith("/.git/objects") || file.EndsWith("/.git/logs")) return;
                    queue.TryEnqueue(() => QueueRefresh(indexOnly));
                }
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Changed += Changed;
                watcher.Renamed += Changed;
                watcher.Error += (_, _) => queue.TryEnqueue(QueueRefresh);
                watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception ex) { Notice.Text = T("自动刷新不可用。", "Auto-refresh unavailable. ") + ex.Message; }
    }
}
