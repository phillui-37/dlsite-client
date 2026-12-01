using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DlsiteClient.Core;
using DlsiteClient.Core.Api;
using DlsiteClient.Core.Models;
using DlsiteClient.Core.Serialization;
using DlsiteClient.Core.Services;
using DlsiteClient.Core.Storage;
using DlsiteClient.Platform;
using DlsiteClient.Platform.Linux;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

if (args.Length == 2 && args[0] == "--hold-launch-lease")
{
    using var lease = new FileStream(args[1], FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Console.WriteLine("LEASE_READY");
    Console.ReadLine();
    return;
}

if (args.Length == 1 && args[0] == "--credential-lookup-probe" && OperatingSystem.IsLinux())
{
    var value = await new LinuxCredentialStore(new LinuxPathConfig()).GetAsync("test-timeout");
    if (value is not null) throw new Exception("Expected no stored session");
    Console.WriteLine("CREDENTIAL_LOOKUP_EMPTY");
    return;
}

if (args.Length == 3 && args[0] == "--launch-probe" && OperatingSystem.IsLinux())
{
    new LinuxProcessLocale(() => Environment.GetEnvironmentVariable("DLSITE_TEST_PROTON"))
        .StartWithLocale(args[1], args[2], null, true);
    return;
}

var root = Path.Combine(Path.GetTempPath(), "dlsite-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); passed++; Console.WriteLine("PASS " + label); }
void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, text); }
var authorizeUri = NestOidc.BuildAuthorizeUri("ja", out var expectedOidcState);
var callbackWithExpectedState = new Uri(NestOidc.RedirectUri + "#id_token=test-token&state=" + Uri.EscapeDataString(expectedOidcState) + "&session_state=session");
var callbackWithWrongState = new Uri(NestOidc.RedirectUri + "#id_token=test-token&state=attacker-state&session_state=session");
var callbackOnWrongPath = new Uri(NestOidc.RedirectUri.GetLeftPart(UriPartial.Authority) + "/wrong-callback#id_token=test-token&state=" + Uri.EscapeDataString(expectedOidcState) + "&session_state=session");
Check(authorizeUri.Query.Contains("state=" + expectedOidcState, StringComparison.Ordinal), "OIDC authorize URI exposes generated state for callback validation");
Check(NestOidc.TryParseCallback(callbackWithExpectedState, expectedOidcState, out _, out _, out _), "OIDC callback accepts matching state");
Check(!NestOidc.TryParseCallback(callbackWithWrongState, expectedOidcState, out _, out _, out _), "OIDC callback rejects mismatched state");
Check(!NestOidc.TryParseCallback(callbackWithExpectedState, "", out _, out _, out _), "OIDC callback rejects missing expected state");
Check(!NestOidc.TryParseCallback(callbackOnWrongPath, expectedOidcState, out _, out _, out _), "OIDC callback rejects a different redirect path");

var install = Path.Combine(root, "installed");
Write(Path.Combine(install, "game.exe"), "old-game");
Write(Path.Combine(install, "save", "slot1.dat"), "user-save");
Write(Path.Combine(install, "Save01.rvdata2"), "user-rpg-save");
Write(Path.Combine(install, "Data", "Actors.rvdata2"), "old-game-data");
Write(Path.Combine(install, "user.cfg"), "local-config");
Write(Path.Combine(install, "conflict.dat"), "old-conflict");
string backup;
using (var stage = new InstallStaging(install, Path.Combine(root, "recovery")))
{
    Write(Path.Combine(stage.StagePath, "game.exe"), "new-game");
    Write(Path.Combine(stage.StagePath, "save", "slot1.dat"), "default-save");
    Write(Path.Combine(stage.StagePath, "Save01.rvdata2"), "default-rpg-save");
    Write(Path.Combine(stage.StagePath, "Data", "Actors.rvdata2"), "new-game-data");
    Write(Path.Combine(stage.StagePath, "conflict.dat"), "new-conflict");
    stage.Commit();
    backup = stage.BackupPath;
    Check(File.ReadAllText(Path.Combine(install, "game.exe")) == "new-game", "new payload installed");
    Check(File.ReadAllText(Path.Combine(install, "save", "slot1.dat")) == "user-save", "save folder overrides archive defaults");
    Check(File.ReadAllText(Path.Combine(install, "Save01.rvdata2")) == "user-rpg-save", "RPG Maker saves retained");
    Check(File.ReadAllText(Path.Combine(install, "Data", "Actors.rvdata2")) == "new-game-data", "RPG Maker game data updated");
    Check(File.ReadAllText(Path.Combine(install, "user.cfg")) == "local-config", "local config absent from archive retained");
    Check(File.ReadAllText(Path.Combine(backup, "conflict.dat")) == "old-conflict", "conflicting old files retained in backup");
}
Check(Directory.Exists(backup), "backup survives staging disposal");
Check(File.ReadAllText(backup + ".origin.txt") == install, "backup records original location");
using (var stage = new InstallStaging(install, Path.Combine(root, "recovery")))
{
    Write(Path.Combine(stage.StagePath, "partial.txt"), "partial");
    using var cts = new CancellationTokenSource(); cts.Cancel();
    try { stage.Commit(cts.Token); throw new Exception("Expected cancellation"); } catch (OperationCanceledException) { }
}
Check(File.ReadAllText(Path.Combine(install, "game.exe")) == "new-game", "cancelled commit preserves working install");
Check(!File.Exists(Path.Combine(install, "partial.txt")), "partial payload never reaches installed folder");

if (OperatingSystem.IsWindows())
{
    var rollbackInstall = Path.Combine(root, "rollback-install");
    Write(Path.Combine(rollbackInstall, "game.exe"), "working-game");
    using var stage = new InstallStaging(rollbackInstall, Path.Combine(root, "rollback-recovery"));
    Write(Path.Combine(stage.StagePath, "game.exe"), "replacement");
    using (var handle = NativeLock.CreateFileW(stage.StagePath, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
    {
        Check(!handle.IsInvalid, "test locks staging directory against rename");
        try { stage.Commit(); throw new Exception("Expected rename failure"); }
        catch (IOException) { }
        Check(File.ReadAllText(Path.Combine(rollbackInstall, "game.exe")) == "working-game", "failed replacement rename restores working install");
        Check(!Directory.Exists(stage.BackupPath), "rollback returns the backup to its original path");
    }
}

var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton<ICredentialStore, EmptyCredentials>();
services.AddDlsiteCore(new TestPaths(Path.Combine(root, "app")));
await using var provider = services.BuildServiceProvider();
var db = provider.GetRequiredService<LibraryDatabase>();
var settings = provider.GetRequiredService<SettingsService>();
var states = new[] { DownloadJobState.Paused, DownloadJobState.Failed, DownloadJobState.Completed, DownloadJobState.CorruptArchive, DownloadJobState.Queued };
// Seed the next queue instance from the isolated database, without any login or network call.
db.SaveDownloadJobs(states.Select((state, i) => new DownloadJob { Workno = "RJ" + i, State = state, QueueOrder = i, BytesDownloaded = 123, ProgressPercent = 42, ErrorMessage = "old" }));
await using var resumed = ActivatorUtilities.CreateInstance<DownloadQueueService>(provider);
resumed.PauseForAuth();
resumed.ResumeAll();
var jobs = db.LoadDownloadJobs();
Check(jobs[0].State == DownloadJobState.Queued && jobs[1].State == DownloadJobState.Queued, "resume all persists paused and failed jobs");
Check(jobs[2].State == DownloadJobState.Completed && jobs[3].State == DownloadJobState.CorruptArchive, "resume all leaves completed and corrupt jobs unchanged");
Check(jobs.All(j => j.BytesDownloaded == 123 && j.ProgressPercent == 42), "resume all preserves partial progress");
Check(jobs.Select(j => j.QueueOrder).SequenceEqual(Enumerable.Range(0, 5)) && resumed.IsPausedForAuth, "resume all preserves order and auth gate");
resumed.Enqueue(new[] { new WorkItem { Workno = "RJ2", WorkName = "Update" } }, true);
Check(db.LoadDownloadJobs().Count == 5, "completed work can be queued without duplicate key");

var extractor = provider.GetRequiredService<ArchiveExtractor>();
Check(extractor.ResolveSevenZip() != null, "platform 7-Zip tool found");
var work = new WorkItem { Workno = "RJTEST", WorkName = "Changed title", MakerName = "Maker", IsDownloaded = true, InstallPath = install, UpdateDate = "2026-10-16 00:00:00" };
db.UpsertWorks(new[] { work });
var cache = Path.Combine(settings.Current.CacheDirectory, work.Workno);
Directory.CreateDirectory(cache);
var archive = Path.Combine(cache, "payload.zip");
File.WriteAllText(archive, "broken archive");
var extractMethod = typeof(DownloadQueueService).GetMethod("ExtractWorkAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
await (Task)extractMethod.Invoke(resumed, new object[] { work.Workno, CancellationToken.None })!;
Check(File.ReadAllText(Path.Combine(install, "game.exe")) == "new-game", "failed real extraction preserves installed data");
Check(db.GetWork(work.Workno)!.IsDownloaded && File.Exists(archive), "failed extraction preserves install state and archive");
File.Delete(archive);
using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
{
    var entry = zip.CreateEntry("game.exe"); using var writer = new StreamWriter(entry.Open()); writer.Write("newest-game");
}
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try
    {
        await (Task)extractMethod.Invoke(resumed, new object[] { work.Workno, cancelled.Token })!;
        throw new Exception("Expected cancelled extraction");
    }
    catch (OperationCanceledException) { }
}
Check(File.ReadAllText(Path.Combine(install, "game.exe")) == "new-game", "cancelled real extraction preserves installed data");
Check(db.GetWork(work.Workno)!.IsDownloaded && File.Exists(archive), "cancelled extraction preserves install state and archive");
await (Task)extractMethod.Invoke(resumed, new object[] { work.Workno, CancellationToken.None })!;
Check(File.ReadAllText(Path.Combine(install, "game.exe")) == "newest-game", "real extraction updates recorded imported path");
Check(File.ReadAllText(Path.Combine(install, "save", "slot1.dat")) == "user-save", "real extraction retains user save");
Check(db.GetWork(work.Workno)!.LocalUpdateDate == work.UpdateDate && !Directory.Exists(cache), "revision and cache change only after commit");

var launcher = new LauncherService(db, new NoProcess(), NullLogger<LauncherService>.Instance);
var candidates = Path.Combine(root, "candidates");
Write(Path.Combine(candidates, "GAME.EXE"), "exe");
Write(Path.Combine(candidates, "uninstall.exe"), "exe");
Check(launcher.FindExecutables(candidates).Count == 1, "EXE discovery handles uppercase and excludes uninstallers");
if (OperatingSystem.IsLinux())
{
    var previousConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    try
    {
        var freshConfigHome = Path.Combine(root, "new-config-home");
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", freshConfigHome);
        Check(new LinuxPathConfig().AppDataRoot == Path.Combine(freshConfigHome, "dlsite-client") && !Directory.Exists(freshConfigHome),
            "first run resolves an absent XDG config directory without using the working directory");
    }
    finally { Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousConfigHome); }
    var previousDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
    try
    {
        var freshDataHome = Path.Combine(root, "new-data-home");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", freshDataHome);
        var freshLauncher = new LauncherService(db, new NoProcess(), NullLogger<LauncherService>.Instance);
        Check(freshLauncher.LaunchLockDirectory == Path.Combine(freshDataHome, "dlsite-client", "launch-locks") && !Directory.Exists(freshDataHome),
            "first launch resolves an absent XDG data directory without using the working directory");
    }
    finally { Environment.SetEnvironmentVariable("XDG_DATA_HOME", previousDataHome); }
    var runtimeVariables = LinuxHostEnvironment.Variables.Concat(new[] { "DLSITE_BUNDLED_RUNTIME", "APPDIR", "APPIMAGE" }).ToArray();
    var savedEnvironment = runtimeVariables.Concat(LinuxHostEnvironment.Variables.Select(v => "DLSITE_HOST_" + v))
        .ToDictionary(v => v, Environment.GetEnvironmentVariable);
    try
    {
        Environment.SetEnvironmentVariable("DLSITE_BUNDLED_RUNTIME", "1");
        foreach (var variable in LinuxHostEnvironment.Variables)
        {
            Environment.SetEnvironmentVariable(variable, "/private/runtime");
            Environment.SetEnvironmentVariable("DLSITE_HOST_" + variable, "__DLSITE_UNSET__");
        }
        Environment.SetEnvironmentVariable("DLSITE_HOST_PATH", "/usr/bin:/bin");
        Environment.SetEnvironmentVariable("DLSITE_HOST_LD_LIBRARY_PATH", "/host/lib");
        var process = new System.Diagnostics.ProcessStartInfo("game");
        LinuxHostEnvironment.Restore(process);
        Check(process.Environment["PATH"] == "/usr/bin:/bin" && process.Environment["LD_LIBRARY_PATH"] == "/host/lib", "game launch restores host loader paths");
        Check(!process.Environment.ContainsKey("WEBKIT_EXEC_PATH") && !process.Environment.ContainsKey("GIO_MODULE_DIR") && !process.Environment.ContainsKey("DLSITE_BUNDLED_RUNTIME"), "game launch removes private WebKit environment");
    }
    finally { foreach (var pair in savedEnvironment) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    var probeDir = Path.Combine(root, "runner-probes");
    Directory.CreateDirectory(probeDir);
    var probeResult = Path.Combine(probeDir, "result");
    var probe = Path.Combine(probeDir, "wine");
    Write(probe, "#!/bin/sh\nprintf '%s\\n' \"$WINEPREFIX\" \"$1\" \"$LANG\" > '" + probeResult + "'\n");
    File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var oldPath = Environment.GetEnvironmentVariable("PATH");
    var oldSteam = Environment.GetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH");
    try
    {
        Environment.SetEnvironmentVariable("PATH", probeDir);
        // A private fake Steam root gives deterministic discovery without installed games.
        var steamRoot = Path.Combine(probeDir, "Steam"); Directory.CreateDirectory(steamRoot);
        Environment.SetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH", steamRoot);
        var processLocale = new LinuxProcessLocale();
        processLocale.StartWithLocale("GAME.EXE", probeDir, null, true);
        for (var i=0; i<100 && !File.Exists(probeResult); i++) await Task.Delay(20);
        var result = File.ReadAllLines(probeResult);
        Check(result[0].EndsWith("/wine") && !result[0].StartsWith(probeDir) && result[1] == "GAME.EXE" && result[2] == "ja_JP.UTF-8", "Wine uses persistent isolated prefix and Japanese locale");
        File.Delete(probeResult);
        var custom = Path.Combine(steamRoot, "compatibilitytools.d", "GE-Proton-test", "proton");
        Write(custom, "#!/bin/sh\nprintf '%s\\n' \"$STEAM_COMPAT_DATA_PATH\" \"$1\" \"$2\" > '" + probeResult + "'\n");
        File.SetUnixFileMode(custom, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        processLocale.StartWithLocale("GAME.EXE", probeDir, null, false);
        for (var i=0; i<100 && !File.Exists(probeResult); i++) await Task.Delay(20);
        result = File.ReadAllLines(probeResult);
        Check(result[1] == "run" && result[2] == "GAME.EXE", "custom Proton discovery launches selected game");
        var protonPrefix = result[0];
        File.Delete(probeResult);
        var external = Path.Combine(probeDir, "external library");
        var externalProton = Path.Combine(external, "steamapps", "common", "Proton-test", "proton");
        Directory.CreateDirectory(Path.GetDirectoryName(externalProton)!);
        File.Move(custom, externalProton);
        Write(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\"\n{\n\"1\" {\n\"path\" \"" + external + "\"\n}\n}\n");
        processLocale.StartWithLocale("GAME.EXE", probeDir, null, false);
        for (var i=0; i<100 && !File.Exists(probeResult); i++) await Task.Delay(20);
        Check(File.ReadAllLines(probeResult)[1] == "run", "Proton discovery reads external Steam library paths with spaces");
        File.Delete(probeResult);
        File.Copy(probe, Path.Combine(probeDir, "umu-run"));
        processLocale.StartWithLocale("GAME.EXE", probeDir, null, false);
        for (var i=0; i<100 && !File.Exists(probeResult); i++) await Task.Delay(20);
        result = File.ReadAllLines(probeResult);
        Check(result[0] == protonPrefix && result[1] == "GAME.EXE", "umu and direct Proton share compatibility data without nested prefixes");
        File.Delete(Path.Combine(probeDir, "umu-run"));
        File.Delete(probeResult);
        Write(Path.Combine(Path.GetDirectoryName(externalProton)!, "toolmanifest.vdf"), "\"require_tool_appid\" \"1234\"\n");
        try { processLocale.StartWithLocale("GAME.EXE", probeDir, null, false); throw new Exception("Expected missing runtime"); }
        catch (InvalidOperationException ex) when (ex.Message == "steam-runtime-missing") { }
        Check(!File.Exists(probeResult), "missing required Steam runtime prevents an invalid direct Proton launch");
        Write(Path.Combine(external, "steamapps", "appmanifest_1234.acf"), "\"installdir\" \"SteamLinuxRuntime_test\"\n");
        var runtime = Path.Combine(external, "steamapps", "common", "SteamLinuxRuntime_test", "_v2-entry-point");
        Write(runtime, "#!/bin/sh\nprintf '%s\\n' \"$1\" \"$2\" \"$3\" \"$4\" \"$5\" \"$STEAM_COMPAT_INSTALL_PATH\" \"$STEAM_COMPAT_MOUNTS\" > '" + probeResult + "'\n");
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        processLocale.StartWithLocale("GAME.EXE", probeDir, null, false);
        for (var i=0; i<100 && !File.Exists(probeResult); i++) await Task.Delay(20);
        result = File.ReadAllLines(probeResult);
        Check(result[0] == "--verb=waitforexitandrun" && result[2] == externalProton && result[4] == "GAME.EXE", "direct Proton uses the runtime specified by its manifest");
        Check(result[5] == probeDir && result[6].Split(':').Contains(probeDir) && result[6].Split(':').Contains(Path.GetDirectoryName(externalProton)!), "direct runtime exposes external game and Proton directories");
    }
    finally { Environment.SetEnvironmentVariable("PATH", oldPath); Environment.SetEnvironmentVariable("STEAM_COMPAT_CLIENT_INSTALL_PATH", oldSteam); }
    var secretTool = Path.Combine(probeDir, "secret-tool-test");
    Write(secretTool, "#!/bin/sh\necho test-store-failure >&2\nexit 1\n");
    File.SetUnixFileMode(secretTool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var oldSecretTool = Environment.GetEnvironmentVariable("DLSITE_SECRET_TOOL");
    try
    {
        Environment.SetEnvironmentVariable("DLSITE_SECRET_TOOL", secretTool);
        var secretPaths = new TestPaths(Path.Combine(root, "secret-store"));
        var credentials = new LinuxCredentialStore(secretPaths);
        try { await credentials.SaveAsync("test", new string('x', 1024 * 1024)); throw new Exception("Expected secret store failure"); }
        catch (InvalidOperationException ex) when (ex.Message == LinuxCredentialStore.UnavailableErrorCode) { }
        Check(!Directory.Exists(secretPaths.AppDataRoot), "early-exit Secret Service save fails cleanly without a plaintext fallback");
        Check(await credentials.GetAsync("test") is null, "missing Secret Service item leaves the app signed out");
    }
    finally { Environment.SetEnvironmentVariable("DLSITE_SECRET_TOOL", oldSecretTool); }
    var native = Path.Combine(candidates, "game-native"); Write(native, "\u007fELFpayload");
    var script = Path.Combine(candidates, "start.sh"); Write(script, "#!/bin/sh\nexit 0\n");
    File.SetUnixFileMode(native, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    Write(Path.Combine(candidates, "not-executable"), "\u007fELFpayload");
    Check(launcher.FindExecutables(candidates).Count == 3, "Linux discovers ELF and scripts with execute permission only");
    var image = Path.Combine(root, "test % $ image.AppImage"); Write(image, "test");
    var oldImage = Environment.GetEnvironmentVariable("APPIMAGE");
    var oldData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
    var oldConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    try
    {
        Environment.SetEnvironmentVariable("APPIMAGE", image);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root, "xdg-data"));
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(root, "xdg-config"));
        new LinuxProtocolHandler().Register(AppProtocol.Scheme, "/tmp/.mount/old-executable");
        var registration = new LinuxStartupRegistration(); registration.SetEnabled(true);
        var protocol = File.ReadAllText(Path.Combine(LinuxDesktopEntry.DataHome, "applications", "dlsite-client.desktop"));
        var autostart = File.ReadAllText(Path.Combine(LinuxDesktopEntry.ConfigHome, "autostart", "dlsite-client.desktop"));
        Check(protocol.Contains("test %%") && !protocol.Contains(".mount"), "protocol uses persistent AppImage and escapes field codes");
        var mime = File.ReadAllText(Path.Combine(LinuxDesktopEntry.ConfigHome, "mimeapps.list"));
        Check(mime.Contains("x-scheme-handler/" + AppProtocol.Scheme + "=dlsite-client.desktop"), "protocol registers MIME association in a new XDG config directory");
        Check(autostart.Contains("test %%") && !autostart.Contains(".mount"), "autostart uses persistent AppImage");
    }
    finally
    {
        Environment.SetEnvironmentVariable("APPIMAGE", oldImage);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldData);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", oldConfig);
    }
}
var credentialApi = provider.GetRequiredService<DlsiteApiClient>();
var failingAuth = new AuthSession(credentialApi, new FailingCredentials(), NullLogger<AuthSession>.Instance);
try { await failingAuth.ApplyLoginAsync("test-session", null); throw new Exception("Expected credential failure"); }
catch (IOException) { }
Check(!credentialApi.IsLoggedIn && failingAuth.LoginId is null, "failed credential save does not commit login state");
var oidcApi = new DlsiteApiClient(new LoginHttpFactory(), NullLogger<DlsiteApiClient>.Instance);
var oidcAuth = new AuthSession(oidcApi, new FailingCredentials(), NullLogger<AuthSession>.Instance);
try { await oidcAuth.LoginWithOidcAsync("test-token", "test-state", "test-session-state"); throw new Exception("Expected OIDC credential failure"); }
catch (IOException) { }
Check(!oidcApi.IsLoggedIn, "OIDC exchange does not publish a session before credential storage succeeds");
// Tag data is independent of installed state and public metadata failures are soft.
var tagHttp = new TagHttpFactory();
var tagApi = new DlsiteApiClient(tagHttp, NullLogger<DlsiteApiClient>.Instance);
var tagSettings = provider.GetRequiredService<SettingsService>();
var tagWorks = new[] {
    new WorkItem { Workno="TAGAPI", WorkName="API", SiteId="maniax", IsDownloaded=true, InstallPath=install, UpdateDate="2026-01-01", LocalUpdateDate="2025-01-01" },
    new WorkItem { Workno="TAGHTML", WorkName="HTML", SiteId="home" },
    new WorkItem { Workno="TAGBLOCK", WorkName="blocked", SiteId="maniax" }
};
db.UpsertWorks(tagWorks);
var tagLibrary = new LibraryService(db, tagApi, new AuthSession(tagApi,new EmptyCredentials(),NullLogger<AuthSession>.Instance),tagSettings,NullLogger<LibraryService>.Instance);
var idWorks = new[] {
    new WorkItem { Workno="RJ87654321", WorkName="First", MakerName="Studio" },
    new WorkItem { Workno="BJ87654322", WorkName="Second", MakerName="Studio" },
    new WorkItem { Workno="VJ87654323", WorkName="Third", MakerName="Studio" }
};
db.UpsertWorks(idWorks);
tagLibrary.Reload();
foreach (var idWork in idWorks)
    Check(tagLibrary.Query(MediaFilter.All, "  " + idWork.Workno.ToLowerInvariant() + "  ", false, false, false, null).Any(w => w.Workno == idWork.Workno), "work number search finds " + idWork.Workno + " case insensitively");
Check(tagLibrary.Query(MediaFilter.All, "87654322", false, false, false, null).Select(w => w.Workno).SequenceEqual(new[] { "BJ87654322" }), "partial numeric work ID search matches BJ87654322");
Check(tagLibrary.Query(MediaFilter.All, "RJ00000000", false, false, false, null).Count == 0, "non-existent work ID search returns no matches");
Check(LibraryService.JapaneseComparer.Compare("アヒル", "いう") < 0, "ja-JP comparer orders katakana ア before hiragana い (unlike ordinal)");
Check(LibraryService.JapaneseComparer.Compare("がっこう", "さくら") < 0, "ja-JP comparer orders voiced kana が before さ");
Check(LibraryService.JapaneseComparer.Compare("alpha", "Beta") < 0, "ja-JP comparer sorts ASCII case insensitively");
await tagLibrary.EnsureTagsAsync("TAGAPI");
Check(LibraryService.ParseTags(db.GetWork("TAGAPI")!.TagsJson).SequenceEqual(new[]{"school"}), "store-section product.json genres are cached");
Check(db.GetWork("TAGAPI")!.InstallPath==install && db.GetWork("TAGAPI")!.IsDownloaded, "tag save preserves install state");
var calls = tagHttp.Calls;
await tagLibrary.EnsureTagsAsync("TAGAPI");
Check(tagHttp.Calls==calls, "cached tags are not fetched again");
await tagLibrary.EnsureTagsAsync("TAGHTML");
Check(LibraryService.ParseTags(db.GetWork("TAGHTML")!.TagsJson).SequenceEqual(new[]{"A & B"}), "HTML fallback decodes genre text and excludes unrelated links");
await tagLibrary.EnsureTagsAsync("TAGBLOCK");
calls = tagHttp.Calls;
await tagLibrary.EnsureTagsAsync("TAGBLOCK");
Check(db.GetWork("TAGBLOCK")!.TagsJson=="[]" && tagHttp.Calls==calls, "blocked items remain blank and are attempted once per session");
Check(tagHttp.Paths.All(p=> !p.StartsWith("/api/")), "public metadata URLs include the work store section");
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,"school",updatesOnly:true).Select(w=>w.Workno).SequenceEqual(new[]{"TAGAPI"}), "update and tag filters combine");
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,"scho").Count==0, "tag filtering matches whole tags");
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,null,tagFilters:["school", "A & B"]).Count==0, "all selected tags must match");
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,null,tagFilters:["SCHOOL", "A & B"],matchAllTags:false).Count==2, "any selected tag matches case insensitively");
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,null,tagFilters:["school", "SCHOOL"]).Count==1, "duplicate tags do not change all matching");
var cachedTagWork = tagLibrary.Works.First(w => w.Workno == "TAGAPI");
var originalTags = cachedTagWork.TagsJson;
cachedTagWork.TagsJson = "[\"replacement\"]";
Check(tagLibrary.Query(MediaFilter.All,null,false,false,false,"replacement").Any(w=>w.Workno=="TAGAPI"), "tag cache observes replaced metadata");
Check(!tagLibrary.Query(MediaFilter.All,null,false,false,false,"school").Any(w=>w.Workno=="TAGAPI"), "tag cache discards prior metadata");
cachedTagWork.TagsJson = originalTags;
// Hold requests open to prove bounded parallelism without timing-based speed assertions.
var parallelHttp = new ParallelTagHttpFactory();
var parallelApi = new DlsiteApiClient(parallelHttp, NullLogger<DlsiteApiClient>.Instance);
db.UpsertWorks(Enumerable.Range(0, 12).Select(i => new WorkItem { Workno = "PAR" + i }));
var parallelLibrary = new LibraryService(db, parallelApi, new AuthSession(parallelApi,new EmptyCredentials(),NullLogger<AuthSession>.Instance),tagSettings,NullLogger<LibraryService>.Instance);
var backfill = parallelLibrary.EnsureLibraryTagsAsync();
await parallelHttp.FourStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
Check(parallelHttp.Peak == 4, "tag backfill starts four concurrent metadata requests");
parallelHttp.Release.TrySetResult();
await backfill;
Check(parallelHttp.Peak == 4, "tag backfill never exceeds four concurrent requests");
var parallelCalls = parallelHttp.Calls;
await parallelLibrary.EnsureLibraryTagsAsync();
Check(parallelHttp.Calls == parallelCalls, "failed metadata requests are not repeated on reopen");
var cancelledHttp = new ParallelTagHttpFactory();
var cancelledApi = new DlsiteApiClient(cancelledHttp, NullLogger<DlsiteApiClient>.Instance);
var cancelledLibrary = new LibraryService(db, cancelledApi, new AuthSession(cancelledApi,new EmptyCredentials(),NullLogger<AuthSession>.Instance),tagSettings,NullLogger<LibraryService>.Instance);
using (var tagCancellation = new CancellationTokenSource())
{
    var pendingTags = cancelledLibrary.EnsureTagsAsync("PAR0", tagCancellation.Token);
    await cancelledHttp.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    await cancelledLibrary.EnsureTagsAsync("PAR0");
    Check(cancelledHttp.Calls == 1, "overlapping requests for the same work are deduplicated");
    tagCancellation.Cancel();
    try { await pendingTags; throw new Exception("Expected tag cancellation"); }
    catch (OperationCanceledException) { }
    cancelledHttp.Release.TrySetResult();
    await cancelledLibrary.EnsureTagsAsync("PAR0");
    Check(cancelledHttp.Calls > 1, "caller-cancelled metadata remains retryable");
}
Check(ProductPageTags.Parse("<div class='main_genre'>1 GB</div><a href='/genre/9'>outside</a>").Count==0, "HTML ignores size blocks and page navigation");

// Delayed start, process exit, duplicate requests and shared launch leases.
var gameFile = Path.Combine(install,"game.exe");
Write(gameFile,"synthetic");
db.UpsertWorks(new[]{new WorkItem{Workno="LAUNCH",InstallPath=install,SelectedExe=gameFile}});
var gameProcesses = new FakeGames();
var gameStarter = new CountingStarter();
LauncherService NewLauncher() => new(db,gameStarter,NullLogger<LauncherService>.Instance,gameProcesses) {
    PollInterval=TimeSpan.FromMilliseconds(5), StartTimeout=TimeSpan.FromMilliseconds(200), LaunchLockDirectory=Path.Combine(root,"launch-locks") };
var launches = NewLauncher();
Check(launches.TryBeginPreparation("LAUNCH") && !launches.TryBeginPreparation("LAUNCH"), "duplicate preparation is rejected");
launches.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
launches.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
Check(gameStarter.Calls==1 && launches.GetLaunchState("LAUNCH")==GameLaunchState.Starting, "slow start stays pending and duplicate launch is rejected");
var secondLauncher=NewLauncher();
secondLauncher.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
Check(gameStarter.Calls==1, "executable lease prevents a second launcher service from launching again");
gameProcesses.Running=true;
for(var i=0;i<100 && launches.GetLaunchState("LAUNCH")!=GameLaunchState.Running;i++) await Task.Delay(5);
Check(launches.GetLaunchState("LAUNCH")==GameLaunchState.Running, "process detection ends starting status");
launches.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
Check(gameStarter.Calls==1, "running game cannot be launched twice");
gameProcesses.Running=false;
for(var i=0;i<100 && (launches.GetLaunchState("LAUNCH")!=GameLaunchState.Idle || secondLauncher.GetLaunchState("LAUNCH")!=GameLaunchState.Idle);i++) await Task.Delay(5);
Check(launches.GetLaunchState("LAUNCH")==GameLaunchState.Idle, "process exit clears launch state");
launches.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
for(var i=0;i<100 && launches.GetLaunchState("LAUNCH")!=GameLaunchState.Failed;i++) await Task.Delay(5);
Check(launches.GetLaunchError("LAUNCH")=="launcher.startTimeout" && gameStarter.Calls==2, "missing process times out and releases the previous lease");
gameStarter.Throw=true;
try { launches.ConfirmAndLaunch("LAUNCH",gameFile,false,false); throw new Exception("Expected launch failure"); }
catch(IOException) { }
Check(launches.GetLaunchState("LAUNCH")==GameLaunchState.Failed, "launch exception clears pending state");
Check(new GameProcesses().IsRunning(Environment.ProcessPath!), "real process monitor finds the current executable by name and path");
var leaseKey=OperatingSystem.IsWindows() ? Path.GetFullPath(gameFile).ToUpperInvariant() : Path.GetFullPath(gameFile);
var leaseName=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(leaseKey)))+".lock";
var leaseStart=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput=true, RedirectStandardOutput=true, UseShellExecute=false };
leaseStart.ArgumentList.Add("--hold-launch-lease");
leaseStart.ArgumentList.Add(Path.Combine(root,"launch-locks",leaseName));
using(var holder=System.Diagnostics.Process.Start(leaseStart)!)
{
    try
    {
        var ready=await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        if(ready!="LEASE_READY") throw new Exception("Lease helper did not start");
        gameStarter.Throw=false;
        var previousCalls=gameStarter.Calls;
        var crossProcessLauncher=NewLauncher();
        crossProcessLauncher.ConfirmAndLaunch("LAUNCH",gameFile,false,false);
        Check(gameStarter.Calls==previousCalls, "separate process lease prevents duplicate launch across app instances");
    }
    finally
    {
        await holder.StandardInput.WriteLineAsync("release");
        await holder.StandardInput.FlushAsync();
        await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}

// =========================================================================
// Historical bug regressions (ADR-001, ADR-017, ADR-018/M6, M3 triage)
// and full end-to-end download -> Range resume -> 7z extract -> install.
// =========================================================================

// ADR-001 (commit 3c231db): source-generated JSON round-trip & ProductDetail formats.
{
    var sampleSettings = new AppSettings
    {
        LibraryDirectory = Path.Combine(root, "json-lib"),
        CacheDirectory = Path.Combine(root, "json-cache"),
        LogDirectory = Path.Combine(root, "json-logs"),
        UiLocale = "zh-TW",
        ApiLocale = "zh_TW",
        StartOnLogin = true,
        MaxConcurrentDownloads = 4,
        MaxConcurrentExtracts = 2,
        RateLimitMBps = 12.5,
        ProxyMode = "custom",
        ProxyUrl = "http://127.0.0.1:8888",
        LogLevel = "Debug",
        ViewMode = LibraryViewMode.Hybrid,
        LibraryPageSize = 50,
        ProtonPath = "/opt/proton/proton"
    };
    var serialized = JsonSerializer.Serialize(sampleSettings, AppJsonContext.Default.AppSettings);
    var roundTripped = JsonSerializer.Deserialize(serialized, AppJsonContext.Default.AppSettings)!;
    Check(roundTripped.ViewMode == LibraryViewMode.Hybrid
        && roundTripped.LibraryPageSize == 50
        && roundTripped.ProxyMode == "custom"
        && roundTripped.ProxyUrl == "http://127.0.0.1:8888"
        && roundTripped.ProtonPath == "/opt/proton/proton"
        && Math.Abs(roundTripped.RateLimitMBps - 12.5) < 0.001,
        "ADR-001 AppJsonContext round-trips AppSettings without reflection");

    var detailHttp = new ProductDetailShapeHttpFactory();
    var detailApi = new DlsiteApiClient(detailHttp, NullLogger<DlsiteApiClient>.Instance);
    detailApi.SetSession("detail-sid");
    var arrayDetail = await detailApi.GetProductDetailAsync("RJARRAY", "ja_JP");
    Check(arrayDetail is not null
        && arrayDetail.ContentsWithUrl is { Count: 1 }
        && arrayDetail.ContentsWithUrl[0].Url == "https://www.dlsite.com/dl/array.zip",
        "GetProductDetailAsync parses live array root and normalizes // URLs to https:");
    var envDetail = await detailApi.GetProductDetailAsync("RJENV", "ja_JP");
    Check(envDetail is not null
        && envDetail.ContentsWithUrl is { Count: 1 }
        && envDetail.ContentsWithUrl[0].Url == "https://www.dlsite.com/dl/env.zip",
        "GetProductDetailAsync parses legacy {meta,data} envelope and normalizes // URLs");
}

// ADR-017 (commits aa2ec82, 55e48dc): Nest layout detection, update stamps, rating text, and uninstall failure retention.
{
    var nestLib = Path.Combine(root, "nest-layout-lib");
    var nestGameDir = Path.Combine(nestLib, "Game", "Circle_A", "Title_One");
    var rootMakerDir = Path.Combine(nestLib, "CircleB", "TitleTwo");
    var rootWorknoDir = Path.Combine(nestLib, "RJ_BY_ID");
    var staleDir = Path.Combine(nestLib, "Game", "GoneMaker", "GoneWork");
    Write(Path.Combine(nestGameDir, "play.exe"), "old");
    Write(Path.Combine(rootMakerDir, "play.exe"), "old");
    Write(Path.Combine(rootWorknoDir, "play.exe"), "old");
    var oldTime = new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Local);
    File.SetLastWriteTime(Path.Combine(nestGameDir, "play.exe"), oldTime);
    Directory.SetLastWriteTime(nestGameDir, oldTime);

    var nestDb = new LibraryDatabase(Path.Combine(root, "nest-layout.db"), NullLogger<LibraryDatabase>.Instance);
    nestDb.Initialize();
    var nestSettings = new SettingsService(nestDb, new TestPaths(Path.Combine(root, "nest-app")));
    nestSettings.Update(s => s.LibraryDirectory = nestLib);
    var nestApi = new DlsiteApiClient(new LoginHttpFactory(), NullLogger<DlsiteApiClient>.Instance);
    var nestLibSvc = new LibraryService(nestDb, nestApi, new AuthSession(nestApi, new EmptyCredentials(), NullLogger<AuthSession>.Instance), nestSettings, NullLogger<LibraryService>.Instance);

    nestDb.UpsertWorks(new[]
    {
        // Note invalid chars ':' and '?' get sanitized to '_' on Windows; on Linux only '/' and '\0' are invalid.
        new WorkItem { Workno = "RJ_NEST_GAME", MakerName = "Circle_A", WorkName = "Title_One", UpdateDate = "2026-06-01 00:00:00", LocalUpdateDate = "2026-06-01 00:00:00" },
        new WorkItem { Workno = "RJ_ROOT_MAKER", MakerName = "CircleB", WorkName = "TitleTwo", UpdateDate = "2026-06-01 00:00:00" },
        new WorkItem { Workno = "RJ_BY_ID", MakerName = "Other", WorkName = "Named", UpdateDate = "2026-06-01 00:00:00" },
        new WorkItem { Workno = "RJ_STALE", MakerName = "GoneMaker", WorkName = "GoneWork", IsDownloaded = true, InstallPath = staleDir, LocalUpdateDate = "2025-01-01 00:00:00" }
    });
    await nestLibSvc.ReconcileLocalInstallsAsync();

    var wNest = nestDb.GetWork("RJ_NEST_GAME")!;
    var wRoot = nestDb.GetWork("RJ_ROOT_MAKER")!;
    var wId = nestDb.GetWork("RJ_BY_ID")!;
    var wStale = nestDb.GetWork("RJ_STALE")!;
    Check(wNest.IsDownloaded && string.Equals(wNest.InstallPath, nestGameDir, StringComparison.OrdinalIgnoreCase),
        "ADR-017 reconciles Nest Game/{maker}/{workName} installs");
    Check(wNest.HasUpdate && wNest.LocalUpdateDate != wNest.UpdateDate,
        "ADR-017 repairs stale LocalUpdateDate==UpdateDate when install folder mtime is older");
    Check(wRoot.IsDownloaded && string.Equals(wRoot.InstallPath, rootMakerDir, StringComparison.OrdinalIgnoreCase),
        "ADR-017 reconciles root {maker}/{workName} installs");
    Check(wId.IsDownloaded && string.Equals(wId.InstallPath, rootWorknoDir, StringComparison.OrdinalIgnoreCase),
        "ADR-017 reconciles root {workno} installs");
    Check(!wStale.IsDownloaded && wStale.InstallPath is null,
        "ADR-017 clears stale IsDownloaded flag when install folder is absent");

    Check(new WorkItem { Workno = "R0", Point = 0 }.RatingText == "0/5"
        && new WorkItem { Workno = "R1", Point = 45 }.RatingText == "4.5/5"
        && new WorkItem { Workno = "R2", Point = 5 }.RatingText == "5/5"
        && new WorkItem { Workno = "R3", Point = 99 }.RatingText == "5/5",
        "ADR-005 RatingText maps Nest points to x/5 text");
    Check(!new WorkItem { Workno = "U0", IsDownloaded = false, UpdateDate = "2026-01-01" }.HasUpdate
        && new WorkItem { Workno = "U1", IsDownloaded = true, UpdateDate = "2026-01-01", LocalUpdateDate = null }.HasUpdate
        && !new WorkItem { Workno = "U2", IsDownloaded = true, UpdateDate = "2026-01-01 00:00:00", LocalUpdateDate = "2026-01-01 00:00:00" }.HasUpdate,
        "WorkItem.HasUpdate evaluates install state and timestamp ordering");

    // Uninstall keeps installed state on locked folder (Windows) and clears it on success.
    if (OperatingSystem.IsWindows())
    {
        var lockedFile = Path.Combine(rootWorknoDir, "play.exe");
        using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var uninstallOk = await nestLibSvc.MarkUninstalledAsync("RJ_BY_ID");
            Check(!uninstallOk && nestDb.GetWork("RJ_BY_ID")!.IsDownloaded && Directory.Exists(rootWorknoDir),
                "MarkUninstalledAsync returns false and retains installed state when delete fails");
        }
    }
    var removedOk = await nestLibSvc.MarkUninstalledAsync("RJ_BY_ID");
    Check(removedOk && !nestDb.GetWork("RJ_BY_ID")!.IsDownloaded && !Directory.Exists(rootWorknoDir),
        "MarkUninstalledAsync deletes install folder and clears DB state");
    nestDb.Dispose();
}

// ADR-018 / M6 (commit 9c3a08b): HTTP 401/403 & meta.code 401/403 session expiry + idempotency + queue auth pause.
{
    var m6Creds = new InMemoryCredentials();
    var m6Http = new SessionExpiryHttpFactory();
    var m6Api = new DlsiteApiClient(m6Http, NullLogger<DlsiteApiClient>.Instance);
    var m6Auth = new AuthSession(m6Api, m6Creds, NullLogger<AuthSession>.Instance);
    await m6Auth.ApplyLoginAsync("live-sid", "user42");

    var m6Db = new LibraryDatabase(Path.Combine(root, "m6.db"), NullLogger<LibraryDatabase>.Instance);
    m6Db.Initialize();
    var m6Settings = new SettingsService(m6Db, new TestPaths(Path.Combine(root, "m6-app")));
    var m6Lib = new LibraryService(m6Db, m6Api, m6Auth, m6Settings, NullLogger<LibraryService>.Instance);
    await using var m6Queue = new DownloadQueueService(m6Api, m6Auth, m6Settings, m6Db, m6Lib, extractor, NullLogger<DownloadQueueService>.Instance);

    var expiredEvents = 0;
    m6Auth.SessionExpired += () => Interlocked.Increment(ref expiredEvents);

    // 1. HTTP 401 on SyncPurchasesAsync clears creds, sets NeedsRelogin, pauses queue.
    m6Http.Mode = "http-401";
    var caught401 = false;
    try { await m6Lib.SyncPurchasesAsync(); }
    catch (NestSessionExpiredException) { caught401 = true; }
    Check(caught401 && !m6Auth.IsLoggedIn && m6Auth.NeedsRelogin,
        "M6 HTTP 401 invalidates local session and sets NeedsRelogin");
    Check(await m6Creds.GetAsync(AuthSession.CredKeySid) is null && await m6Creds.GetAsync(AuthSession.CredKeyLoginId) is null,
        "M6 session expiry deletes SID and login ID from credential store");
    Check(m6Queue.IsPausedForAuth && expiredEvents == 1,
        "M6 session expiry pauses download queue and fires SessionExpired once");
    await m6Auth.InvalidateLocalSessionAsync();
    Check(expiredEvents == 1, "M6 InvalidateLocalSessionAsync is idempotent when already invalidated");

    // 2. Re-login clears NeedsRelogin and unpauses queue; JSON meta.code 401 and 403 also trigger expiry.
    await m6Auth.ApplyLoginAsync("sid-2", "user42");
    Check(!m6Auth.NeedsRelogin && !m6Queue.IsPausedForAuth,
        "M6 re-login clears NeedsRelogin and unpauses download queue");

    m6Http.Mode = "meta-401";
    var caughtMeta401 = false;
    try { await m6Api.FetchPurchasesPageAsync("ja_JP", 1); }
    catch (NestSessionExpiredException) { caughtMeta401 = true; }
    Check(caughtMeta401, "M6 JSON meta.code 401 throws NestSessionExpiredException");

    m6Http.Mode = "meta-403-detail";
    var caughtMeta403 = false;
    try { await m6Api.GetProductDetailAsync("RJX", "ja_JP"); }
    catch (NestSessionExpiredException) { caughtMeta403 = true; }
    Check(caughtMeta403, "M6 detail envelope meta.code 403 throws NestSessionExpiredException");

    m6Http.Mode = "http-403";
    var caught403 = false;
    try { await m6Api.FetchPurchasesPageAsync("ja_JP", 1); }
    catch (NestSessionExpiredException) { caught403 = true; }
    Check(caught403, "M6 HTTP 403 throws NestSessionExpiredException");

    m6Db.Dispose();
}

// M3 split-archive detection & ClearCompleted cache-scoping + path-traversal guard.
{
    var splitDir = Path.Combine(root, "split-test");
    Write(Path.Combine(splitDir, "game.7z.001"), "part1");
    Write(Path.Combine(splitDir, "game.7z.003"), "part3");
    Write(Path.Combine(splitDir, "bonus.zip"), "zip");
    var primary = ArchiveExtractor.FindPrimaryArchive(splitDir);
    Check(primary is not null && primary.EndsWith(".001", StringComparison.OrdinalIgnoreCase),
        "ArchiveExtractor.FindPrimaryArchive prefers .001 split volume over .zip");
    var splitResult = await extractor.TestAsync(primary!);
    Check(splitResult == ArchiveTestResult.IncompleteSplit,
        "ArchiveExtractor.TestAsync detects missing numbered split volume (.002)");

    var cleanDb = new LibraryDatabase(Path.Combine(root, "clean.db"), NullLogger<LibraryDatabase>.Instance);
    cleanDb.Initialize();
    var cleanSettings = new SettingsService(cleanDb, new TestPaths(Path.Combine(root, "clean-app")));
    var cleanApi = new DlsiteApiClient(new LoginHttpFactory(), NullLogger<DlsiteApiClient>.Instance);
    var cleanAuth = new AuthSession(cleanApi, new EmptyCredentials(), NullLogger<AuthSession>.Instance);
    var cleanLib = new LibraryService(cleanDb, cleanApi, cleanAuth, cleanSettings, NullLogger<LibraryService>.Instance);
    var completedCache = Path.Combine(cleanSettings.Current.CacheDirectory, "RJ_DONE");
    var pausedCache = Path.Combine(cleanSettings.Current.CacheDirectory, "RJ_KEEP");
    var escapeDir = Path.Combine(Path.GetDirectoryName(cleanSettings.Current.CacheDirectory)!, "escape-target");
    Write(Path.Combine(completedCache, "done.zip"), "x");
    Write(Path.Combine(pausedCache, "keep.zip"), "x");
    Write(Path.Combine(escapeDir, "precious.txt"), "do-not-delete");
    cleanDb.SaveDownloadJobs(new[]
    {
        new DownloadJob { Workno = "RJ_DONE", State = DownloadJobState.Completed, QueueOrder = 0 },
        new DownloadJob { Workno = "../escape-target", State = DownloadJobState.Failed, QueueOrder = 1 },
        new DownloadJob { Workno = "RJ_KEEP", State = DownloadJobState.Paused, QueueOrder = 2 }
    });
    await using var cleanQueue = new DownloadQueueService(cleanApi, cleanAuth, cleanSettings, cleanDb, cleanLib, extractor, NullLogger<DownloadQueueService>.Instance);
    cleanQueue.PauseForAuth();
    cleanQueue.ClearCompleted();
    Check(!Directory.Exists(completedCache) && Directory.Exists(pausedCache) && File.Exists(Path.Combine(escapeDir, "precious.txt")),
        "ClearCompleted deletes completed work cache, retains paused cache, and blocks path traversal");
    cleanDb.Dispose();
}

// End-to-End Pipeline over real local loopback HTTP server (127.0.0.1):
// Login -> Multi-page Sync -> Download -> Range Resume (206/416) -> Corrupt Triage -> 401 Mid-Download Recovery -> 7z Extract -> Install Commit -> Cache Cleanup.
{
    static byte[] BuildZipBytes(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = zip.CreateEntry(entryName);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    var freshZip = BuildZipBytes(("Game.exe", "fresh-v1"), ("readme.txt", "hello-e2e"));
    var resumeZip = BuildZipBytes(("ResumeGame.exe", "resumed-payload"), ("data/level1.dat", new string('A', 4096)));
    var fixedUpdateZip = BuildZipBytes(("Game.exe", "fixed-v2"), ("save/slot1.dat", "default-save-must-not-overwrite"));
    var authRecoveryZip = BuildZipBytes(("AuthGame.exe", "recovered-after-relogin"));

    await using var server = new LoopbackArchiveServer();
    server.SetPayload("/fresh.zip", freshZip);
    server.SetPayload("/resume.zip", resumeZip);
    server.SetPayload("/complete416.zip", freshZip);
    server.SetPayload("/corrupt.zip", Encoding.UTF8.GetBytes("this-is-not-a-valid-zip-archive"));
    server.SetPayload("/auth-expire.zip", authRecoveryZip);
    server.SetUnauthorized("/auth-expire.zip", true);

    var e2eRoot = Path.Combine(root, "e2e");
    var e2eDb = new LibraryDatabase(Path.Combine(e2eRoot, "e2e.db"), NullLogger<LibraryDatabase>.Instance);
    e2eDb.Initialize();
    var e2eSettings = new SettingsService(e2eDb, new TestPaths(e2eRoot));
    var e2eGameRoot = Path.Combine(e2eSettings.Current.LibraryDirectory, "Game");
    Directory.CreateDirectory(e2eGameRoot);

    var e2eCreds = new InMemoryCredentials();
    var e2eApiHttp = new E2eNestApiHttpFactory(server.BaseUrl);
    var e2eApi = new DlsiteApiClient(e2eApiHttp, NullLogger<DlsiteApiClient>.Instance);
    var e2eAuth = new AuthSession(e2eApi, e2eCreds, NullLogger<AuthSession>.Instance);
    var e2eLib = new LibraryService(e2eDb, e2eApi, e2eAuth, e2eSettings, NullLogger<LibraryService>.Instance);
    await using var e2eQueue = new DownloadQueueService(e2eApi, e2eAuth, e2eSettings, e2eDb, e2eLib, extractor, NullLogger<DownloadQueueService>.Instance);

    async Task<DownloadJob> WaitForJobStateAsync(string workno, Func<DownloadJob, bool> predicate, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var job = e2eDb.LoadDownloadJobs().FirstOrDefault(j => j.Workno == workno);
            if (job is not null && predicate(job))
                return job;
            await Task.Delay(25);
        }
        var last = e2eDb.LoadDownloadJobs().FirstOrDefault(j => j.Workno == workno);
        throw new Exception($"Timed out waiting for {workno}; last state={last?.State}, error={last?.ErrorMessage}");
    }

    // E2E 1: Login -> 2-page purchase sync (50 + 5 works) -> real HTTP download + 7z extract + install + cache cleanup.
    await e2eAuth.ApplyLoginAsync("e2e-sid-1", "e2e-user");
    await e2eLib.SyncPurchasesAsync();
    Check(e2eDb.GetAllWorks().Count == 55, "E2E multi-page SyncPurchasesAsync paginates across 50+ works");

    var wFresh = e2eDb.GetWork("RJ_E2E_FRESH")!;
    e2eQueue.Enqueue(new[] { wFresh }, isUpdate: false);
    var doneFresh = await WaitForJobStateAsync("RJ_E2E_FRESH", j => j.State == DownloadJobState.Completed);
    var installedFresh = e2eDb.GetWork("RJ_E2E_FRESH")!;
    Check(doneFresh.ProgressPercent == 100
        && installedFresh.IsDownloaded
        && installedFresh.LocalUpdateDate == installedFresh.UpdateDate
        && File.ReadAllText(Path.Combine(installedFresh.InstallPath!, "Game.exe")) == "fresh-v1"
        && !Directory.Exists(Path.Combine(e2eSettings.Current.CacheDirectory, "RJ_E2E_FRESH"))
        && server.CookiesFor("/fresh.zip").Any(c => c.Contains("__DLsite_SID=e2e-sid-1", StringComparison.Ordinal)),
        "E2E fresh download streams over HTTP with session cookie, extracts via 7z, commits to Game/, stamps revision, and cleans cache");

    // E2E 2a: HTTP Range Resume (206 Partial Content).
    var resumeCacheDir = Path.Combine(e2eSettings.Current.CacheDirectory, "RJ_E2E_RESUME");
    Directory.CreateDirectory(resumeCacheDir);
    var splitPoint = resumeZip.Length / 2;
    File.WriteAllBytes(Path.Combine(resumeCacheDir, "resume.zip"), resumeZip[..splitPoint]);
    e2eQueue.Enqueue(new[] { e2eDb.GetWork("RJ_E2E_RESUME")! }, isUpdate: false);
    await WaitForJobStateAsync("RJ_E2E_RESUME", j => j.State == DownloadJobState.Completed);
    var installedResume = e2eDb.GetWork("RJ_E2E_RESUME")!;
    Check(server.RangesFor("/resume.zip").Any(r => r == $"bytes={splitPoint}-")
        && installedResume.IsDownloaded
        && File.ReadAllText(Path.Combine(installedResume.InstallPath!, "ResumeGame.exe")) == "resumed-payload"
        && File.ReadAllText(Path.Combine(installedResume.InstallPath!, "data", "level1.dat")).Length == 4096,
        "E2E HTTP Range resume sends Range header, appends 206 Partial Content, and extracts intact archive");

    // E2E 2b: Already-complete cached file receiving HTTP 416 proceeds straight to extraction.
    var cache416 = Path.Combine(e2eSettings.Current.CacheDirectory, "RJ_E2E_416");
    Directory.CreateDirectory(cache416);
    File.WriteAllBytes(Path.Combine(cache416, "complete416.zip"), freshZip);
    e2eQueue.Enqueue(new[] { e2eDb.GetWork("RJ_E2E_416")! }, isUpdate: false);
    await WaitForJobStateAsync("RJ_E2E_416", j => j.State == DownloadJobState.Completed);
    Check(e2eDb.GetWork("RJ_E2E_416")!.IsDownloaded
        && File.ReadAllText(Path.Combine(e2eDb.GetWork("RJ_E2E_416")!.InstallPath!, "Game.exe")) == "fresh-v1",
        "E2E HTTP 416 on complete cached archive proceeds directly to extraction");

    // E2E 3: Corrupt download -> 7z t -> CorruptArchive (preserves existing install & user save) -> RequestRedownload -> fixed v2 + save preserved.
    var corruptWork = e2eDb.GetWork("RJ_E2E_CORRUPT")!;
    var existingCorruptInstall = Path.Combine(e2eGameRoot, "MakerE2E", "CorruptWork");
    Write(Path.Combine(existingCorruptInstall, "Game.exe"), "working-v1");
    Write(Path.Combine(existingCorruptInstall, "save", "slot1.dat"), "player-save-data");
    e2eDb.SetDownloaded(corruptWork.Workno, true, existingCorruptInstall, "2025-01-01 00:00:00");
    e2eLib.Reload();

    e2eQueue.Enqueue(new[] { e2eDb.GetWork("RJ_E2E_CORRUPT")! }, isUpdate: true);
    var corruptJob = await WaitForJobStateAsync("RJ_E2E_CORRUPT", j => j.State == DownloadJobState.CorruptArchive);
    Check(corruptJob.State == DownloadJobState.CorruptArchive
        && File.ReadAllText(Path.Combine(existingCorruptInstall, "Game.exe")) == "working-v1",
        "E2E corrupt download runs 7z t, marks CorruptArchive, and preserves existing install");

    server.SetPayload("/corrupt.zip", fixedUpdateZip);
    e2eQueue.RequestRedownload("RJ_E2E_CORRUPT");
    await WaitForJobStateAsync("RJ_E2E_CORRUPT", j => j.State == DownloadJobState.Completed);
    Check(File.ReadAllText(Path.Combine(existingCorruptInstall, "Game.exe")) == "fixed-v2"
        && File.ReadAllText(Path.Combine(existingCorruptInstall, "save", "slot1.dat")) == "player-save-data",
        "E2E RequestRedownload wipes corrupt cache, downloads valid update, and preserves user saves");

    // E2E 4: Mid-download 401 -> session invalidated & queue paused with job kept Queued -> re-login auto-resumes to Completed.
    e2eQueue.Enqueue(new[] { e2eDb.GetWork("RJ_E2E_AUTH")! }, isUpdate: false);
    var authSw = System.Diagnostics.Stopwatch.StartNew();
    while ((!e2eAuth.NeedsRelogin || !e2eQueue.IsPausedForAuth) && authSw.ElapsedMilliseconds < 10000)
        await Task.Delay(25);
    var pausedAuthJob = await WaitForJobStateAsync("RJ_E2E_AUTH", j => j.State == DownloadJobState.Queued);
    Check(e2eAuth.NeedsRelogin && e2eQueue.IsPausedForAuth && pausedAuthJob.State == DownloadJobState.Queued,
        "E2E mid-download HTTP 401 invalidates session, pauses queue, and leaves job Queued");

    server.SetUnauthorized("/auth-expire.zip", false);
    await e2eAuth.ApplyLoginAsync("e2e-sid-2", "e2e-user");
    await WaitForJobStateAsync("RJ_E2E_AUTH", j => j.State == DownloadJobState.Completed);
    Check(!e2eAuth.NeedsRelogin
        && !e2eQueue.IsPausedForAuth
        && e2eDb.GetWork("RJ_E2E_AUTH")!.IsDownloaded
        && File.ReadAllText(Path.Combine(e2eDb.GetWork("RJ_E2E_AUTH")!.InstallPath!, "AuthGame.exe")) == "recovered-after-relogin"
        && server.CookiesFor("/auth-expire.zip").Any(c => c.Contains("__DLsite_SID=e2e-sid-2", StringComparison.Ordinal)),
        "E2E re-login after mid-download 401 automatically resumes queue with new SID and completes install");

    e2eDb.Dispose();
}

Console.WriteLine($"{passed} checks passed. Test data: {root}");

sealed record TestPaths(string AppDataRoot) : IPathConfig
{
    public string DefaultLibraryDirectory => Path.Combine(AppDataRoot, "library");
    public string DefaultCacheDirectory => Path.Combine(AppDataRoot, "cache");
    public string DefaultLogDirectory => Path.Combine(AppDataRoot, "logs");
}
sealed class EmptyCredentials : ICredentialStore
{
    public Task SaveAsync(string k, string v, CancellationToken ct = default) => Task.CompletedTask;
    public Task<string?> GetAsync(string k, CancellationToken ct = default) => Task.FromResult<string?>(null);
    public Task DeleteAsync(string k, CancellationToken ct = default) => Task.CompletedTask;
}
sealed class FailingCredentials : ICredentialStore
{
    public Task SaveAsync(string k, string v, CancellationToken ct = default) => Task.FromException(new IOException("Test store failure"));
    public Task<string?> GetAsync(string k, CancellationToken ct = default) => Task.FromResult<string?>(null);
    public Task DeleteAsync(string k, CancellationToken ct = default) => Task.CompletedTask;
}
sealed class LoginHttpFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new LoginHttpHandler());
}
sealed class LoginHttpHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        { Content = new StringContent("{\"meta\":{\"code\":200},\"data\":{\"session_id\":\"test-session\",\"login_id\":\"test-user\"}}", System.Text.Encoding.UTF8, "application/json") });
}
sealed class NoProcess : IProcessLocale
{
    public void StartWithLocale(string p, string w, string? l, bool j) => throw new Exception("Tests must not launch games");
}

static class NativeLock
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);
}

sealed class TagHttpFactory : IHttpClientFactory
{
    public int Calls;
    public List<string> Paths {get;}=[];
    public HttpClient CreateClient(string name)=>new(new TagHttpHandler(this));
}
sealed class TagHttpHandler(TagHttpFactory owner) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        owner.Calls++; owner.Paths.Add(request.RequestUri!.AbsolutePath);
        var url=request.RequestUri.ToString();
        if(url.Contains("TAGBLOCK")) return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        var json=url.Contains("product.json");
        var text=json ? (url.Contains("TAGAPI") ? "[{\"genres\":[{\"name\":\"school\"}]}]" : "[]") :
            "<a href='/genre/8'>navigation</a><div class='main_genre'><a href='/home/fsr/=/genre/12'>A &amp; <b>B</b></a><a href='/maker/x'>maker</a></div>";
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK){Content=new StringContent(text)});
    }
}
sealed class FakeGames : IGameProcesses
{
    public volatile bool Running;
    public bool IsRunning(string path)=>Running;
}
sealed class CountingStarter : IProcessLocale
{
    public int Calls;
    public bool Throw;
    public void StartWithLocale(string p,string w,string? l,bool j) { if(Throw) throw new IOException("test start failure"); Interlocked.Increment(ref Calls); }
}

sealed class ParallelTagHttpFactory : IHttpClientFactory
{
    public int Active, Peak, Calls;
    public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource FourStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public HttpClient CreateClient(string name) => new(new Handler(this));
    sealed class Handler(ParallelTagHttpFactory owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref owner.Calls);
            owner.FirstStarted.TrySetResult();
            var active = Interlocked.Increment(ref owner.Active);
            int peak;
            do { peak = owner.Peak; } while (active > peak && Interlocked.CompareExchange(ref owner.Peak, active, peak) != peak);
            if (active == 4) owner.FourStarted.TrySetResult();
            try
            {
                await owner.Release.Task.WaitAsync(ct);
                throw new HttpRequestException("offline test");
            }
            finally { Interlocked.Decrement(ref owner.Active); }
        }
    }
}

sealed class InMemoryCredentials : ICredentialStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _store = new();
    public Task SaveAsync(string k, string v, CancellationToken ct = default) { _store[k] = v; return Task.CompletedTask; }
    public Task<string?> GetAsync(string k, CancellationToken ct = default) => Task.FromResult(_store.TryGetValue(k, out var v) ? v : null);
    public Task DeleteAsync(string k, CancellationToken ct = default) { _store.TryRemove(k, out _); return Task.CompletedTask; }
}

sealed class ProductDetailShapeHttpFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new Handler());
    sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = url.Contains("RJARRAY")
                ? "[{\"workno\":\"RJARRAY\",\"contents_with_url\":[{\"file_name\":\"array.zip\",\"url\":\"//www.dlsite.com/dl/array.zip\",\"file_size\":\"10\"}]}]"
                : "{\"meta\":{\"code\":200},\"data\":[{\"workno\":\"RJENV\",\"contents_with_url\":[{\"file_name\":\"env.zip\",\"url\":\"//www.dlsite.com/dl/env.zip\",\"file_size\":\"10\"}]}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}

sealed class SessionExpiryHttpFactory : IHttpClientFactory
{
    public volatile string Mode = "http-401";
    public HttpClient CreateClient(string name) => new(new Handler(this));
    sealed class Handler(SessionExpiryHttpFactory owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            owner.Mode switch
            {
                "http-401" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)),
                "http-403" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)),
                "meta-401" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"meta\":{\"code\":401},\"data\":{\"purchases\":[]}}", Encoding.UTF8, "application/json") }),
                "meta-403-detail" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"meta\":{\"code\":403},\"data\":[]}", Encoding.UTF8, "application/json") }),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") })
            };
    }
}

sealed class E2eNestApiHttpFactory(string downloadBaseUrl) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new Handler(downloadBaseUrl));
    sealed class Handler(string downloadBaseUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("/nest/purchases"))
            {
                if (url.Contains("page=1"))
                {
                    var items = Enumerable.Range(1, 50)
                        .Select(i => $"{{\"workno\":\"RJ_PAGE1_{i:D2}\",\"work_name\":\"Page1Work{i:D2}\",\"maker_name\":\"MakerP1\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-01-01 00:00:00\"}}");
                    var body = "{\"meta\":{\"code\":200},\"data\":{\"purchases\":[" + string.Join(",", items) + "]}}";
                    return JsonOk(body);
                }
                if (url.Contains("page=2"))
                {
                    var body = "{\"meta\":{\"code\":200},\"data\":{\"purchases\":["
                        + "{\"workno\":\"RJ_E2E_FRESH\",\"work_name\":\"FreshWork\",\"maker_name\":\"MakerE2E\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-02-01 00:00:00\"},"
                        + "{\"workno\":\"RJ_E2E_RESUME\",\"work_name\":\"ResumeWork\",\"maker_name\":\"MakerE2E\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-02-02 00:00:00\"},"
                        + "{\"workno\":\"RJ_E2E_416\",\"work_name\":\"Complete416\",\"maker_name\":\"MakerE2E\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-02-03 00:00:00\"},"
                        + "{\"workno\":\"RJ_E2E_CORRUPT\",\"work_name\":\"CorruptWork\",\"maker_name\":\"MakerE2E\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-02-04 00:00:00\"},"
                        + "{\"workno\":\"RJ_E2E_AUTH\",\"work_name\":\"AuthWork\",\"maker_name\":\"MakerE2E\",\"work_type\":\"RPG\",\"site_id\":\"maniax\",\"update_date\":\"2026-02-05 00:00:00\"}"
                        + "]}}";
                    return JsonOk(body);
                }
                return JsonOk("{\"meta\":{\"code\":200},\"data\":{\"purchases\":[]}}");
            }
            if (url.Contains("/nest/all/work/types"))
                return JsonOk("{\"meta\":{\"code\":200},\"data\":{\"all_work_types\":[{\"value\":\"RPG\",\"name\":\"ロールプレイング\"}]}}");
            if (url.Contains("/nest/product/detail"))
            {
                var (workno, fileName) =
                    url.Contains("RJ_E2E_FRESH") ? ("RJ_E2E_FRESH", "fresh.zip") :
                    url.Contains("RJ_E2E_RESUME") ? ("RJ_E2E_RESUME", "resume.zip") :
                    url.Contains("RJ_E2E_416") ? ("RJ_E2E_416", "complete416.zip") :
                    url.Contains("RJ_E2E_CORRUPT") ? ("RJ_E2E_CORRUPT", "corrupt.zip") :
                    ("RJ_E2E_AUTH", "auth-expire.zip");
                var body = $"[{{\"workno\":\"{workno}\",\"contents_with_url\":[{{\"file_name\":\"{fileName}\",\"url\":\"{downloadBaseUrl}/{fileName}\",\"file_size\":\"1024\"}}]}}]";
                return JsonOk(body);
            }
            return JsonOk("[]");
        }

        private static Task<HttpResponseMessage> JsonOk(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

sealed class LoopbackArchiveServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _payloads = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _unauthorized = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentBag<string>> _ranges = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentBag<string>> _cookies = new();

    public LoopbackArchiveServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public string BaseUrl { get; }
    public void SetPayload(string path, byte[] bytes) => _payloads[path] = bytes;
    public void SetUnauthorized(string path, bool value) => _unauthorized[path] = value;
    public IReadOnlyList<string> RangesFor(string path) => _ranges.TryGetValue(path, out var bag) ? bag.ToList() : [];
    public IReadOnlyList<string> CookiesFor(string path) => _cookies.TryGetValue(path, out var bag) ? bag.ToList() : [];

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine)) return;
                var parts = requestLine.Split(' ');
                var path = parts.Length >= 2 ? parts[1] : "/";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line)) break;
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                if (headers.TryGetValue("Cookie", out var cookie))
                    _cookies.GetOrAdd(path, _ => []).Add(cookie);
                if (headers.TryGetValue("Range", out var range))
                    _ranges.GetOrAdd(path, _ => []).Add(range);

                if (_unauthorized.TryGetValue(path, out var unauth) && unauth)
                {
                    await WriteResponseAsync(stream, "401 Unauthorized", [], null, ct).ConfigureAwait(false);
                    return;
                }
                if (!_payloads.TryGetValue(path, out var payload))
                {
                    await WriteResponseAsync(stream, "404 Not Found", [], null, ct).ConfigureAwait(false);
                    return;
                }

                if (headers.TryGetValue("Range", out var rangeHeader)
                    && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                {
                    var dash = rangeHeader.IndexOf('-');
                    if (dash > 6 && long.TryParse(rangeHeader[6..dash], out var start))
                    {
                        if (start >= payload.Length)
                        {
                            await WriteResponseAsync(stream, "416 Range Not Satisfiable", [], $"bytes */{payload.Length}", ct).ConfigureAwait(false);
                            return;
                        }
                        var slice = payload[(int)start..];
                        var contentRange = $"bytes {start}-{payload.Length - 1}/{payload.Length}";
                        await WriteResponseAsync(stream, "206 Partial Content", slice, contentRange, ct).ConfigureAwait(false);
                        return;
                    }
                }

                await WriteResponseAsync(stream, "200 OK", payload, null, ct).ConfigureAwait(false);
            }
            catch { /* client closed */ }
        }
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, byte[] body, string? contentRange, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (contentRange is not null)
            sb.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
