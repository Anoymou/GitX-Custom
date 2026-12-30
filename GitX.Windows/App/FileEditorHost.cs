using System.Collections.Concurrent;
using System.Text.Json;
using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.UI;

namespace GitX.Desktop;

/// <summary>
/// Reusable offline WebView2 + Monaco Editor + Rich Preview host.
/// Shares one isolated CoreWebView2Environment across instances, locks down all network access
/// to local virtual hosts, supports TrySuspendAsync memory reclamation, and falls back gracefully
/// if WebView2 Runtime or bundled assets are unavailable.
/// </summary>
public sealed class FileEditorHost : IDisposable
{
    private const string EditorHostName = "gitx.editor.local";
    private const string RepoHostName = "gitx.repo.local";
    private const string EditorOrigin = "https://" + EditorHostName + "/";
    private const string RepoOrigin = "https://" + RepoHostName + "/";

    private static readonly object EnvGate = new();
    private static Task<CoreWebView2Environment>? sharedEnvTask;

    private readonly Func<bool> isDarkProvider;
    private readonly Func<bool> isZhProvider;
    private readonly Func<InterfaceLayout> layoutProvider;
    private readonly Grid rootGrid;
    private readonly WebView2 webView;
    private readonly SemaphoreSlim initLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> pendingSnapshots = new(StringComparer.Ordinal);

    private TaskCompletionSource<bool>? readyTcs;
    private CoreWebView2Environment? boundEnvironment;
    private string? mappedRepoRoot;
    private bool disposed;

    public FrameworkElement Root => rootGrid;
    public bool IsAvailable { get; private set; } = true;
    public bool IsInitialized { get; private set; }
    public bool IsDirty { get; private set; }
    public string? LastInitError { get; private set; }

    public event Action<bool>? DirtyChanged;
    public event Action<int, int, int, int>? CursorChanged;
    public event Action<string>? SaveRequested;
    public event Action<string>? ShortcutRequested;
    public event Action<string>? LinkOpenRequested;
    public event Action<int>? DiffChangeCountUpdated;
    public event Action<string, bool>? ToastRequested;

    public FileEditorHost(
        Func<bool> isDarkProvider,
        Func<bool> isZhProvider,
        Func<InterfaceLayout> layoutProvider)
    {
        this.isDarkProvider = isDarkProvider;
        this.isZhProvider = isZhProvider;
        this.layoutProvider = layoutProvider;

        webView = new WebView2
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        ApplyWebViewBackground();

        rootGrid = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        rootGrid.Children.Add(webView);
    }

    private static string ResolveAssetsDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "Assets", "WebEditor");

    private static Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync()
    {
        lock (EnvGate)
        {
            if (sharedEnvTask == null || sharedEnvTask.IsFaulted || sharedEnvTask.IsCanceled)
            {
                Directory.CreateDirectory(AppIdentity.WebView2UserDataDirectory);
                sharedEnvTask = CoreWebView2Environment
                    .CreateWithOptionsAsync("", AppIdentity.WebView2UserDataDirectory, null!)
                    .AsTask();
            }
            return sharedEnvTask;
        }
    }

    private void ApplyWebViewBackground()
    {
        try
        {
            bool dark = isDarkProvider();
            webView.DefaultBackgroundColor = dark
                ? Color.FromArgb(255, 0x16, 0x1B, 0x26)
                : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        }
        catch { }
    }

    public async Task<bool> EnsureInitializedAsync(string? repoRoot, CancellationToken token = default)
    {
        if (disposed || !IsAvailable) return false;
        if (IsInitialized)
        {
            ResumeIfSuspended();
            SetRepositoryRoot(repoRoot);
            return true;
        }

        await initLock.WaitAsync(token);
        try
        {
            if (disposed || !IsAvailable) return false;
            if (IsInitialized)
            {
                ResumeIfSuspended();
                SetRepositoryRoot(repoRoot);
                return true;
            }

            string assetsDir = ResolveAssetsDirectory();
            if (!File.Exists(Path.Combine(assetsDir, "index.html"))
                || !File.Exists(Path.Combine(assetsDir, "vs", "loader.js")))
            {
                IsAvailable = false;
                LastInitError = "WebEditor assets missing.";
                return false;
            }

            ApplyWebViewBackground();
            var env = await GetOrCreateEnvironmentAsync();
            boundEnvironment = env;
            await webView.EnsureCoreWebView2Async(env);
            token.ThrowIfCancellationRequested();

            var core = webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = true;

            core.SetVirtualHostNameToFolderMapping(
                EditorHostName,
                assetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            ApplyRepoMapping(core, repoRoot);

            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.WebMessageReceived += OnWebMessageReceived;

            readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.Navigate(EditorOrigin + "index.html");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            using (timeoutCts.Token.Register(() => readyTcs.TrySetResult(false)))
            {
                bool ready = await readyTcs.Task;
                if (!ready)
                {
                    IsAvailable = false;
                    LastInitError = "Editor initialization timed out.";
                    return false;
                }
            }

            IsInitialized = true;
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            LastInitError = ex.Message;
            return false;
        }
        finally
        {
            initLock.Release();
        }
    }

    public void SetRepositoryRoot(string? repoRoot)
    {
        if (!IsInitialized || disposed || webView.CoreWebView2 == null) return;
        ApplyRepoMapping(webView.CoreWebView2, repoRoot);
    }

    private void ApplyRepoMapping(CoreWebView2 core, string? repoRoot)
    {
        string? normalized = string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        if (string.Equals(mappedRepoRoot, normalized, StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            if (mappedRepoRoot != null)
                core.ClearVirtualHostNameToFolderMapping(RepoHostName);
        }
        catch { }

        mappedRepoRoot = normalized;
        if (normalized != null)
        {
            try
            {
                core.SetVirtualHostNameToFolderMapping(
                    RepoHostName,
                    normalized,
                    CoreWebView2HostResourceAccessKind.Allow);
            }
            catch { }
        }
    }

    private static bool IsAllowedResourceUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return false;
        return uri.StartsWith(EditorOrigin, StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith(RepoOrigin, StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase);
    }

    private void OnWebResourceRequested(CoreWebView2 sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (IsAllowedResourceUri(args.Request.Uri)) return;
        try
        {
            if (boundEnvironment != null)
                args.Response = boundEnvironment.CreateWebResourceResponse(null!, 403, "Offline Blocked", "");
        }
        catch { }
    }

    private void OnNavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (!args.Uri.StartsWith(EditorOrigin, StringComparison.OrdinalIgnoreCase))
            args.Cancel = true;
    }

    private void OnNewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
    }

    private void OnWebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        string raw;
        try { raw = args.TryGetWebMessageAsString(); }
        catch { return; }
        if (string.IsNullOrWhiteSpace(raw)) return;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();
            switch (type)
            {
                case "ready":
                    readyTcs?.TrySetResult(true);
                    break;
                case "dirtyChanged":
                    bool dirty = root.TryGetProperty("dirty", out var dp) && dp.GetBoolean();
                    IsDirty = dirty;
                    DirtyChanged?.Invoke(dirty);
                    break;
                case "cursorChanged":
                    int line = root.TryGetProperty("line", out var lp) ? lp.GetInt32() : 1;
                    int col = root.TryGetProperty("column", out var cp) ? cp.GetInt32() : 1;
                    int selLen = root.TryGetProperty("selectionLength", out var sp) ? sp.GetInt32() : 0;
                    int lineCount = root.TryGetProperty("lineCount", out var lc) ? lc.GetInt32() : 0;
                    CursorChanged?.Invoke(line, col, selLen, lineCount);
                    break;
                case "saveRequested":
                    string content = root.TryGetProperty("content", out var cont) ? cont.GetString() ?? "" : "";
                    SaveRequested?.Invoke(content);
                    break;
                case "contentSnapshot":
                    string reqId = root.TryGetProperty("requestId", out var rid) ? rid.GetString() ?? "" : "";
                    string snapContent = root.TryGetProperty("content", out var sc) ? sc.GetString() ?? "" : "";
                    if (pendingSnapshots.TryRemove(reqId, out var tcs))
                        tcs.TrySetResult(snapContent);
                    break;
                case "shortcut":
                    string action = root.TryGetProperty("action", out var act) ? act.GetString() ?? "" : "";
                    if (action.Length > 0) ShortcutRequested?.Invoke(action);
                    break;
                case "openLink":
                    string href = root.TryGetProperty("href", out var hp) ? hp.GetString() ?? "" : "";
                    if (href.Length > 0) LinkOpenRequested?.Invoke(href);
                    break;
                case "changeStats":
                    int total = root.TryGetProperty("totalChanges", out var tc) ? tc.GetInt32() : 0;
                    DiffChangeCountUpdated?.Invoke(total);
                    break;
                case "toast":
                    string msg = root.TryGetProperty("message", out var mp) ? mp.GetString() ?? "" : "";
                    bool isErr = root.TryGetProperty("isError", out var ep) && ep.GetBoolean();
                    if (msg.Length > 0) ToastRequested?.Invoke(msg, isErr);
                    break;
            }
        }
        catch { }
    }

    public void ResumeIfSuspended()
    {
        if (!IsInitialized || disposed || webView.CoreWebView2 == null) return;
        try
        {
            webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            if (webView.CoreWebView2.IsSuspended) webView.CoreWebView2.Resume();
        }
        catch { }
    }

    private void PostMessage(object payload)
    {
        if (!IsInitialized || disposed || webView.CoreWebView2 == null) return;
        ResumeIfSuspended();
        try
        {
            webView.CoreWebView2.PostWebMessageAsString(JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public void ApplyConfiguration(WorkspaceState state)
    {
        ApplyWebViewBackground();
        if (!IsInitialized || disposed) return;
        var layout = layoutProvider();
        PostMessage(new
        {
            type = "configure",
            theme = isDarkProvider() ? "dark" : "light",
            isZh = isZhProvider(),
            fontSize = Math.Round(layout.CodeSize, 1),
            lineHeight = Math.Round(Math.Max(layout.CodeSize + 6.0, layout.CodeRowHeight), 1),
            wordWrap = state.EditorWordWrap,
            renderWhitespace = state.EditorShowWhitespace ? "all" : "none",
            minimap = state.EditorMinimap,
            ignoreTrimWhitespace = state.EditorIgnoreTrimWhitespace,
            hideUnchangedRegions = state.EditorHideUnchangedRegions
        });
    }

    public async Task<bool> LoadCodeAsync(
        string? repoRoot,
        string relativePath,
        string content,
        string? originalContent,
        bool readOnly,
        WorkspaceState state,
        string previewMode = "code",
        int? line = null,
        string? explicitLanguage = null,
        CancellationToken token = default)
    {
        if (!await EnsureInitializedAsync(repoRoot, token)) return false;
        ApplyConfiguration(state);
        IsDirty = false;
        var norm = WorkspaceFileService.NormalizeRelativePath(relativePath);
        int slash = norm.LastIndexOf('/');
        string repoFileDir = slash > 0 ? norm[..slash] : "";

        PostMessage(new
        {
            type = "loadCode",
            path = norm,
            language = explicitLanguage ?? "auto",
            content,
            originalContent,
            readOnly,
            previewMode,
            repoFileDir,
            line = line ?? 0
        });
        return true;
    }

    public async Task<bool> LoadDiffAsync(
        string? repoRoot,
        string relativePath,
        string originalContent,
        string modifiedContent,
        bool editable,
        bool sideBySide,
        WorkspaceState state,
        int? line = null,
        CancellationToken token = default)
    {
        if (!await EnsureInitializedAsync(repoRoot, token)) return false;
        ApplyConfiguration(state);
        IsDirty = false;
        var norm = WorkspaceFileService.NormalizeRelativePath(relativePath);
        int slash = norm.LastIndexOf('/');
        string repoFileDir = slash > 0 ? norm[..slash] : "";

        PostMessage(new
        {
            type = "loadDiff",
            path = norm,
            language = "auto",
            originalContent,
            modifiedContent,
            editable,
            sideBySide,
            ignoreTrimWhitespace = state.EditorIgnoreTrimWhitespace,
            hideUnchangedRegions = state.EditorHideUnchangedRegions,
            repoFileDir,
            line = line ?? 0
        });
        return true;
    }

    public void SetReadOnly(bool readOnly) => PostMessage(new { type = "setReadOnly", readOnly });

    public void SetDiffSideBySide(bool sideBySide) => PostMessage(new { type = "setDiffSideBySide", sideBySide });

    public void SetPreviewMode(string previewMode) => PostMessage(new { type = "setPreviewMode", previewMode });

    public void UpdateOriginal(string? originalContent) => PostMessage(new { type = "updateOriginal", originalContent });

    public void ReloadContent(string content, bool markClean = true) =>
        PostMessage(new { type = "reloadContent", content, markClean });

    public void MarkSaved()
    {
        IsDirty = false;
        PostMessage(new { type = "markSaved" });
    }

    public void RunAction(string actionName) => PostMessage(new { type = "action", name = actionName });

    public async Task<string?> RequestContentAsync(CancellationToken token = default)
    {
        if (!IsInitialized || disposed || webView.CoreWebView2 == null) return null;
        string reqId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingSnapshots[reqId] = tcs;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        using (timeoutCts.Token.Register(() =>
        {
            if (pendingSnapshots.TryRemove(reqId, out var pending))
                pending.TrySetCanceled(timeoutCts.Token);
        }))
        {
            PostMessage(new { type = "requestContent", requestId = reqId });
            try { return await tcs.Task; }
            catch (OperationCanceledException) { return null; }
        }
    }

    public async Task ClearAndSuspendAsync(string hint = "")
    {
        IsDirty = false;
        if (!IsInitialized || disposed || webView.CoreWebView2 == null) return;
        PostMessage(new { type = "clear", hint });
        try
        {
            webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            await webView.CoreWebView2.TrySuspendAsync();
        }
        catch { }
    }

    public static bool SupportsRichPreview(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var lower = relativePath.Replace('\\', '/').ToLowerInvariant();
        return lower.EndsWith(".md") || lower.EndsWith(".markdown") || lower.EndsWith(".mdx")
            || lower.EndsWith(".svg")
            || lower.EndsWith(".json") || lower.EndsWith(".jsonc")
            || lower.EndsWith(".yml") || lower.EndsWith(".yaml");
    }

    public static bool IsStructuredDataFile(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var lower = relativePath.Replace('\\', '/').ToLowerInvariant();
        return lower.EndsWith(".json") || lower.EndsWith(".jsonc")
            || lower.EndsWith(".yml") || lower.EndsWith(".yaml");
    }

    public static bool IsJsonFile(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var lower = relativePath.Replace('\\', '/').ToLowerInvariant();
        return lower.EndsWith(".json") || lower.EndsWith(".jsonc");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var kvp in pendingSnapshots)
            kvp.Value.TrySetCanceled();
        pendingSnapshots.Clear();
        try { webView.Close(); } catch { }
        initLock.Dispose();
    }
}
