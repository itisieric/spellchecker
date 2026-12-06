using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMAutocorrect.Configuration;
using LLMAutocorrect.Updates;

internal static class StartupUpdaterTests
{
    private const string OfficialDownload = "https://github.com/itisieric/spellchecker/releases/download/v2.1.0/LLMAutocorrect.exe";

    internal static void SettingsRoundTrip() => InTemporaryDirectory(root =>
    {
        var settings = new SettingsManager(root);
        File.WriteAllText(settings.SettingsPath, $$"""{"settingsVersion":{{SettingsManager.CurrentSettingsVersion}}}""");
        settings.LoadAsync().GetAwaiter().GetResult();
        Check(StartupUpdater.ShouldCheck(settings.Current, [], bundled: true), "Missing field should enable updates on a release build.");
        Check(!StartupUpdater.ShouldCheck(settings.Current, [], bundled: false), "Development builds should not update in place.");
        Check(!StartupUpdater.ShouldCheck(settings.Current, [StartupUpdater.SkipArgument], bundled: true), "Restart must not enter an update loop.");
        Check(!StartupUpdater.ShouldCheck(settings.Current, ["--shutdown-smoke"], bundled: true), "Smoke test should not use the network.");
        settings.Current.PrivateMode = true;
        Check(!StartupUpdater.ShouldCheck(settings.Current, [], bundled: true), "Private Mode must not contact GitHub.");
        settings.Current.PrivateMode = false;
        settings.Current.AutomaticallyUpdateOnStartup = false;
        settings.SaveAsync().GetAwaiter().GetResult();
        settings = new SettingsManager(root);
        settings.LoadAsync().GetAwaiter().GetResult();
        Check(!StartupUpdater.ShouldCheck(settings.Current, [], bundled: true), "Saved opt-out was lost.");
    });

    internal static void ReleasesAreScoped()
    {
        var installed = new Version(2, 0, 0);
        var json = Metadata("v2.1.0", OfficialDownload);
        Check(GitHubReleaseClient.ReadCandidate(json, installed)?.Version == new Version(2, 1, 0), "Stable update was ignored.");
        Check(GitHubReleaseClient.ReadCandidate(json, new Version(2, 1, 0)) is null, "Current version should not be downloaded again.");
        Check(GitHubReleaseClient.ReadCandidate(json, new Version(3, 0, 0)) is null, "An older release must not downgrade the app.");
        Check(GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0", OfficialDownload, draft: true), installed) is null, "A draft is not an update.");
        Check(GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0", OfficialDownload, prerelease: true), installed) is null, "A prerelease is not an update.");
        Check(GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0-rc1", OfficialDownload), installed) is null, "Unstable tags are not supported.");
        Check(GitHubReleaseClient.ReadCandidate(Metadata("v02.1.0", OfficialDownload), installed) is null, "Only canonical version tags are supported.");
        Expect<InvalidDataException>(() => GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0", OfficialDownload, digest: "sha256:bad"), installed));
        Expect<InvalidDataException>(() => GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0", OfficialDownload.Replace("itisieric", "another-owner")), installed));
        Expect<InvalidDataException>(() => GitHubReleaseClient.ReadCandidate(Metadata("v2.1.0", OfficialDownload, size: GitHubReleaseClient.MaxExecutableBytes + 1), installed));
    }

    internal static void DownloadIsVerified() => InTemporaryDirectory(root =>
    {
        // A real PE with the current app's version resource, but never executed by this test.
        var bytes = File.ReadAllBytes(typeof(AppSettings).Assembly.Location);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var version = AppVersion.Current;
        var uri = new Uri($"https://github.com/itisieric/spellchecker/releases/download/v{version}/LLMAutocorrect.exe");
        var asset = new ReleaseCandidate(version, bytes.Length, sha, uri);
        using var http = new HttpClient(new FakeHttp(request =>
        {
            if (request.RequestUri?.Host == "api.github.com")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Metadata($"v{version}", uri.AbsoluteUri, size: bytes.Length, digest: "sha256:" + sha))
                };
            if (request.RequestUri?.Host == "github.com")
                return Redirect("https://release-assets.githubusercontent.com/example/executable?opaque=1");
            Check(request.RequestUri?.Host == "release-assets.githubusercontent.com", "Unexpected download host.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var client = new GitHubReleaseClient(http);
        var found = client.FindAsync(new Version(0, 0, 0), default).GetAwaiter().GetResult();
        Check(found == asset, "Release HTTP metadata was not interpreted correctly.");
        var destination = Path.Combine(root, "verified.exe");
        client.DownloadAsync(asset, destination, default).GetAwaiter().GetResult();
        Check(bytes.SequenceEqual(File.ReadAllBytes(destination)), "Verified executable was not preserved byte for byte.");
        Expect<InvalidDataException>(() => GitHubReleaseClient.ValidateFile(destination, new string('0', 64), version));
        Expect<InvalidDataException>(() => GitHubReleaseClient.ValidateFile(destination, sha, new Version(99, 0, 0)));
        Expect<InvalidDataException>(() => client.DownloadAsync(asset with { Size = bytes.Length + 1 },
            Path.Combine(root, "truncated.exe"), default).GetAwaiter().GetResult());

        using var untrusted = new HttpClient(new FakeHttp(_ => Redirect("https://release-assets.githubusercontent.com.example.com/x")));
        var destination2 = Path.Combine(root, "untrusted.exe");
        Expect<InvalidDataException>(() => new GitHubReleaseClient(untrusted).DownloadAsync(asset, destination2, default).GetAwaiter().GetResult());
        Check(!File.Exists(destination2), "An untrusted redirect must not create an executable.");

        using var missing = new HttpClient(new FakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Check(new GitHubReleaseClient(missing).FindAsync(version, default).GetAwaiter().GetResult() is null, "No releases should be nonfatal.");
    });

    internal static void ReplacementAndRollback() => InTemporaryDirectory(root =>
    {
        var files = PrepareInstall(root);
        files.CopyHelper();
        Check(File.ReadAllText(files.Helper) == "old app", "The helper must be copied from the installed build.");
        files.SwitchExecutable();
        Check(File.ReadAllText(files.Installed) == "new app", "The shortcut target was not updated.");
        Check(File.ReadAllText(files.Previous) == "old app", "The previous build was not kept.");
        files.RestorePrevious();
        Check(File.ReadAllText(files.Installed) == "old app", "Rollback did not restore the old app.");
        Check(File.ReadAllText(Path.Combine(root, "other.txt")) == "user data", "The updater touched a file outside its scope.");
    });

    internal static void FailurePreservesInstall() => InTemporaryDirectory(root =>
    {
        var files = PrepareInstall(root);
        using (File.Open(files.Installed, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var refused = false;
            try { files.SwitchExecutable(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { refused = true; }
            Check(refused, "Replacing an open executable should fail.");
        }
        Check(File.ReadAllText(files.Installed) == "old app", "A refused replacement changed the installed app.");
        files.RemoveDownload();
        Directory.CreateDirectory(files.Download);
        File.WriteAllText(Path.Combine(files.Download, "untouched.txt"), "user data");
        Expect<InvalidDataException>(files.PrepareDownload);
        Check(File.Exists(Path.Combine(files.Download, "untouched.txt")), "Unexpected staging directory was changed.");
        Check(File.ReadAllText(files.Installed) == "old app", "Invalid staging path changed the installed app.");
    });

    private static StartupUpdateFiles PrepareInstall(string root)
    {
        var exe = Path.Combine(root, AppVersion.ExecutableName);
        File.WriteAllText(exe, "old app");
        File.WriteAllText(Path.Combine(root, "other.txt"), "user data");
        var files = new StartupUpdateFiles(exe);
        files.PrepareDownload();
        File.WriteAllText(files.Download, "new app");
        return files;
    }

    private static byte[] Metadata(string version, string uri, bool draft = false, bool prerelease = false,
        int size = 1024, string? digest = null) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        tag_name = version, draft, prerelease,
        assets = new[] { new { name = "LLMAutocorrect.exe", state = "uploaded", size,
            digest = digest ?? "sha256:" + new string('a', 64), browser_download_url = uri } }
    }));

    private static HttpResponseMessage Redirect(string destination) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(destination) }
    };

    private static void InTemporaryDirectory(Action<string> action)
    {
        var directory = Directory.CreateTempSubdirectory("spellchecker-updater-");
        try { action(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private sealed class FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
