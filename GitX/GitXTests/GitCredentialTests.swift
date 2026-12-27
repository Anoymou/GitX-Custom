import Foundation
import Testing
@testable import GitX

struct GitCredentialTests {
    @Test func onlyHTTPSAndOnlyRemoteOperations() throws {
        for scheme in ["http", "ssh", "file"] {
            #expect(GitCredentials("protocol=\(scheme)\nhost=example.invalid\n") == nil)
        }
        #expect(GitCredentials("protocol=https\nhost=example.invalid@other.invalid\n") == nil)
        let input = "protocol=https\nhost=example.invalid:8443\npath=team/repo\nusername=张三\npassword=test==\n\n"
        let request = try #require(GitCredentials(input))
        #expect(request.password == "test==")
        let dir = FileManager.default.temporaryDirectory
        let key = request.marker(in: dir, account: request.username)
        #expect(key != request.marker(in: dir, account: "someone"))
        let other = try #require(GitCredentials(input.replacingOccurrences(of: "team/repo", with: "other/repo")))
        #expect(key != other.marker(in: dir, account: request.username))
        #expect(try GitCredentials.configure(Process(), args: ["stash", "push"]) == nil)
        for command in ["clone", "fetch", "pull", "push"] {
            let process = Process()
            process.environment = [:]
            let directory = try #require(try GitCredentials.configure(process, args: [command]))
            defer { try? FileManager.default.removeItem(at: directory) }
            #expect(process.arguments?.last == command)
            #expect(process.environment?["GITX_CREDENTIAL_DIR"] == directory.path)
        }
    }

    @Test func signInErrorsDoNotShowTheHelperScript() {
        #expect(!GitCredentials.message("fatal: \(GitCredentials.helper) told us to quit").contains("GITX_"))
        #expect(!GitCredentials.message("fatal: Authentication failed for 'https://test@example.invalid/'").contains("test@"))
        #expect(GitCredentials.message("network unreachable") == "network unreachable")
    }

    @Test func realGitRespectsExistingHelpersAndOneTimeChoice() async throws {
        let git = GitRunner.shared
        let process = Process()
        process.environment = ["GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_ASKPASS": "/usr/bin/false"]
        let dir = try #require(try GitCredentials.configure(process, args: ["clone"]))
        defer { try? FileManager.default.removeItem(at: dir) }
        let prefix = Array(try #require(process.arguments).dropLast())
        let original = try #require(process.environment)
        let input = "protocol=https\nhost=example.invalid\n"
        let credential = "username=demo\npassword=fixture==\n"
        let config = dir.appendingPathComponent("config")
        var env = original
        env["GIT_CONFIG_GLOBAL"] = config.path
        let fake = dir.appendingPathComponent("fake app")
        try "#!/bin/sh\ncat >/dev/null\necho username=demo\necho password=fixture==\n".write(to: fake, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: fake.path)
        env["GITX_CREDENTIAL_APP"] = fake.path
        let fallback = try await git.run(args: prefix + ["credential", "fill"], in: dir.path,
                                         stdinData: Data(input.utf8), extraEnvironment: env)
        #expect(fallback.stdout.contains(credential))
        let helper = """
        [credential]
            helper = "!f() { cat >/dev/null; echo $1 >> actions; echo username=existing; echo password=existing; }; f"
        """
        try helper.write(to: config, atomically: true, encoding: .utf8)
        let cached = try await git.run(args: prefix + ["credential", "fill"], in: dir.path,
                                       stdinData: Data(input.utf8), extraEnvironment: env)
        #expect(cached.stdout.contains("username=existing"))
        env["GITX_CREDENTIAL_APP"] = original["GITX_CREDENTIAL_APP"]
        let request = try #require(GitCredentials(input))
        try "once".write(to: request.marker(in: dir, account: "demo"), atomically: true, encoding: .utf8)
        for approved in [input + credential, cached.stdout] {
            try await git.run(args: prefix + ["credential", "approve"], in: dir.path,
                              stdinData: Data(approved.utf8), extraEnvironment: env)
        }
        let actions = try String(contentsOf: dir.appendingPathComponent("actions"), encoding: .utf8)
        #expect(actions == "get\nstore\n")
    }
}
