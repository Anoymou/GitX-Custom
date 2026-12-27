using System.Diagnostics;
using GitX.Client;

internal static class CredentialTests
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        const string input = "protocol=https\nhost=example.invalid:8443\n";
        var request = GitCredentials.Request.Parse(input + "path=team/repo\nusername=user\npassword=fixture==\n")!;
        check(request.Password == "fixture==" && !request.ToString().Contains("fixture")
            && request.Marker(root, "user") != request.Marker(root, "other")
            && request.Marker(root, "user") != GitCredentials.Request.Parse(input)!.Marker(root, "user"),
            "credentials preserve token punctuation and isolate path and account");
        check(GitCredentials.Request.Parse("protocol=http\nhost=example.invalid") == null
            && GitCredentials.Request.Parse("protocol=https\nhost=user@other.invalid") == null,
            "credential dialog accepts only HTTPS hosts");
        check(!GitCredentials.Message("credential helper GITX_CREDENTIAL_APP told us to quit").Contains("GITX_")
            && GitCredentials.Message("network unreachable") == "network unreachable",
            "sign-in errors hide the helper and preserve unrelated failures");

        async Task<string> Fill(bool existing)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_CONFIG_COUNT"] = existing ? "1" : "0";
            start.Environment["GIT_CONFIG_KEY_0"] = "credential.helper";
            start.Environment["GIT_CONFIG_VALUE_0"] = "!f() { cat >/dev/null; echo username=existing; echo password=test; }; f";
            using var session = new GitCredentials.Session(start, Environment.ProcessPath!, false);
            start.ArgumentList.Add("credential");
            start.ArgumentList.Add("fill");
            using var process = Process.Start(start)!;
            using (var writer = process.StandardInput) await writer.WriteAsync(input);
            string result = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            check(process.ExitCode == 0, "credential fill runs without terminal prompts");
            return result;
        }

        check((await Fill(true)).Contains("username=existing"), "uses configured Git credentials first");
        check((await Fill(false)).Contains("password=fixture=="), "falls back to GitX when credentials are missing");
    }
}
