namespace GitX.Client;

/// <summary>
/// Centralized identity and storage isolation for this custom Windows build so it can
/// coexist safely alongside upstream GitX without sharing settings, caches, or credentials.
/// </summary>
public static class AppIdentity
{
    public const string DataFolderName = "GitX-Custom";
    public const string UpstreamDataFolderName = "GitX";
    public const string DisplayTitle = "GitX (Custom)";
    public const string CredentialServicePrefix = "GitX-Custom";
    public const string SecretEntropy = "GitX-Custom.Windows.AIKey.v1";
    public const string UpdateTempPrefix = "GitX-Custom-update-";
    public const bool AutoCheckUpstreamUpdatesByDefault = false;

    public static string LocalDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        DataFolderName);

    public static string WorkspaceFilePath => Path.Combine(LocalDataDirectory, "workspace.json");

    public static string CrashLogPath => Path.Combine(LocalDataDirectory, "crash.log");

    public static string MergedPullsCacheDirectory => Path.Combine(LocalDataDirectory, "Cache", "MergedPulls");

    public static string WebView2UserDataDirectory => Path.Combine(LocalDataDirectory, "WebView2");

    public static string UpstreamWorkspaceFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        UpstreamDataFolderName,
        "workspace.json");
}
