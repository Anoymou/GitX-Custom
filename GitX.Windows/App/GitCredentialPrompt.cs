using GitX.Client;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Security.Credentials;

namespace GitX.Desktop;

internal static class GitCredentialPrompt
{
    // Helper processes use redirected handles even though GitX is a WinExe.
    public static void Run(string operation)
    {
        string? directory = Environment.GetEnvironmentVariable("GITX_CREDENTIAL_DIR");
        if (directory == null || operation is not ("get" or "store" or "erase")) return;
        using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        string input = reader.ReadToEnd();
        if (GitCredentials.Request.Parse(input) is not { } request) return;
        if (operation == "get")
        {
            using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { NewLine = "\n" };
            var answer = Saved(request) ?? Prompt(request);
            if (answer == null)
            {
                output.WriteLine("quit=true");
                return;
            }
            var (user, secret, choice) = answer.Value;
            File.WriteAllText(request.Marker(directory, user), choice);
            output.WriteLine($"username={user}\npassword={secret}");
            return;
        }

        string marker = request.Marker(directory, request.Username);
        if (!Directory.Exists(directory)) return;
        if (!File.Exists(marker))
        {
            GitCredentials.NotifyExistingHelper(operation, input);
            return;
        }
        string decision = File.ReadAllText(marker);
        if (request.Username.Length == 0 || request.Password.Length == 0) return;
        if (operation == "store" && decision == "save")
            new PasswordVault().Add(new PasswordCredential(request.Service, request.Username, request.Password));
        if (operation == "erase" && decision == "cached" && Saved(request)?.Secret == request.Password)
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(request.Service, request.Username));
        }
    }

    private static (string User, string Secret, string Choice)? Saved(GitCredentials.Request request)
    {
        try
        {
            var item = new PasswordVault().FindAllByResource(request.Service)
                .FirstOrDefault(c => request.Username.Length == 0 || c.UserName == request.Username);
            if (item == null) return null;
            item.RetrievePassword();
            return (item.UserName, item.Password, "cached");
        }
        // A missing or unavailable credential locker must not block one-time sign-in.
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PromptInfo
    {
        public int Size;
        public IntPtr Owner;
        public string Message, Caption;
        public IntPtr Banner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CredUIPromptForCredentialsW(ref PromptInfo info, string target, IntPtr reserved,
        int error, StringBuilder username, int usernameSize, StringBuilder password, int passwordSize,
        ref bool save, uint flags);

    private static (string User, string Secret, string Choice)? Prompt(GitCredentials.Request request)
    {
        bool zh = Environment.GetEnvironmentVariable("GITX_LANGUAGE") == "zh";
        var info = new PromptInfo
        {
            Size = Marshal.SizeOf<PromptInfo>(),
            Caption = zh ? "GitX · Git 身份验证" : "GitX · Git authentication",
            Message = $"https://{request.Host}\n" + (zh ? "请输入用户名和密码或个人访问令牌。" :
                "Enter your username and password or personal access token.")
        };
        const uint generic = 0x40000, alwaysShow = 0x80, showSave = 0x40, doNotPersist = 0x2;
        bool save = false;
        var user = new StringBuilder(request.Username, 514);
        var password = new StringBuilder(256);
        while (CredUIPromptForCredentialsW(ref info, request.Host, IntPtr.Zero, 0, user, user.Capacity,
            password, password.Capacity, ref save, generic | alwaysShow | showSave | doNotPersist) == 0)
        {
            string account = user.ToString().Trim(), secret = password.ToString();
            if (account.Length > 0 && secret.Length > 0 && !(account + secret).Contains('\n')
                && !(account + secret).Contains('\r'))
                return (account, secret, save ? "save" : "once");
        }
        return null;
    }
}
