using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GitX.Client;

// Git for Windows runs ! helpers using its own sh. Only the inner fill sees the
// user's regular helpers, so their store callbacks never get a one-time token.
public static class GitCredentials
{
    private const string Helper = """
        !f() {
            unset GIT_CONFIG_PARAMETERS
            if test "$1" = get; then
                git -c 'credential.helper=!"$GITX_CREDENTIAL_APP" --gitx-credential' credential fill || echo quit=true
            else
                "$GITX_CREDENTIAL_APP" --gitx-credential "$1"
            fi
        }; f
        """;

    public static Func<bool>? UseChinese { get; set; }

    public static string Message(string error)
    {
        bool zh = UseChinese?.Invoke() ?? Assistant.IsChineseLanguage(null);
        if (error.Contains("GITX_CREDENTIAL_APP"))
            return zh ? "未完成 Git 身份验证，请重试。" : "Git sign-in was not completed. Please try again.";
        if (error.Contains("Authentication failed for 'https://"))
            return zh ? "Git 身份验证失败，请检查用户名、密码或个人访问令牌后重试。"
                : "Git authentication failed. Check your username and password or personal access token and try again.";
        return error;
    }

    public sealed class Session : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("GitX-credential-");

        public Session(ProcessStartInfo start, string app, bool chinese)
        {
            start.Environment["GITX_CREDENTIAL_APP"] = app.Replace('\\', '/');
            start.Environment["GITX_CREDENTIAL_DIR"] = directory.FullName;
            start.Environment["GITX_LANGUAGE"] = chinese ? "zh" : "en";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("credential.https://.helper=");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("credential.https://.helper=" + Helper.ReplaceLineEndings("\n"));
        }

        public void Dispose()
        {
            try { directory.Delete(true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public sealed record Request(string Host, string Path, string Username, string Password)
    {
        public override string ToString() => Service;
        public string Service => $"{AppIdentity.CredentialServicePrefix} https://{Host}/{Path}";

        public string Marker(string directory, string account) => System.IO.Path.Combine(directory,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Service + "\0" + account))));

        public static Request? Parse(string input)
        {
            Dictionary<string, string> fields = [];
            using var reader = new StringReader(input);
            while (reader.ReadLine() is { Length: > 0 } line)
            {
                int index = line.IndexOf('=');
                if (index <= 0) return null;
                fields[line[..index]] = line[(index + 1)..];
            }
            string host = fields.GetValueOrDefault("host", "");
            if (fields.GetValueOrDefault("protocol") != "https"
                || !Regex.IsMatch(host, @"\A[A-Za-z0-9.\[\]:_-]+\z")) return null;
            return new(host, fields.GetValueOrDefault("path", ""), fields.GetValueOrDefault("username", ""),
                fields.GetValueOrDefault("password", ""));
        }
    }

    public static void NotifyExistingHelper(string operation, string input)
    {
        var start = new ProcessStartInfo(Commands.FindGit())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList = { "credential", operation == "store" ? "approve" : "reject" }
        };
        using var process = Process.Start(start) ?? throw new IOException();
        using (var writer = process.StandardInput) writer.Write(input);
        process.WaitForExit();
    }
}
