using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;
using Windows.Security.Credentials;

namespace RwndXbox;

// In-process replacement for the DepotDownloader.exe run in src/core/steam_download.cpp.
// UWP on Xbox can't start other executables, so this talks to Steam directly through SteamKit2.
public sealed class SteamGame : IAuthenticator
{
    // Same build as game_build in src/core/game.h: Para Bellum (Y3S2).
    const uint App = 359550, SkuWw = 377237, SkuRus = 377238;
    static readonly (uint Depot, ulong Manifest)[] Depots =
        { (SkuRus, 7612896943642733404), (SkuWw, 7727030782821676747), (359551, 4479992811705865482) };
    const string Vault = "RWND-Steam";

    public required Func<string, bool, Task<string>> AskCode { get; init; } // (prompt, previous code was wrong)
    public required Action<string> Status { get; init; }
    public required Action<string?> QrUrl { get; init; } // null hides the QR code
    public required IProgress<(long Done, long Total, string File)> Progress { get; init; }

    public static string? RememberedAccount()
    {
        try { return new PasswordVault().FindAllByResource(Vault).FirstOrDefault()?.UserName; }
        catch { return null; } // throws when nothing is stored
    }

    public static void Forget()
    {
        var vault = new PasswordVault();
        try { foreach (var c in vault.FindAllByResource(Vault)) vault.Remove(c); } catch { }
    }

    // user == null && !qr uses the remembered sign-in.
    public async Task Download(string? user, string? password, bool qr, bool remember, string folder, CancellationToken cancel)
    {
        var client = new SteamClient();
        var manager = new CallbackManager(client);
        var connected = Waiter<SteamClient.ConnectedCallback>(manager);
        bool pumping = true;
        var pump = Task.Run(() => { while (pumping) manager.RunWaitCallbacks(TimeSpan.FromMilliseconds(250)); });
        try
        {
            Status("Connecting to Steam");
            client.Connect();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), cancel);
            await LogOn(client, manager, user, password, qr, remember, cancel);
            await Fetch(client, folder, cancel);
            Status("Download finished");
        }
        catch (TimeoutException) { throw new InvalidOperationException("Couldn't connect to Steam. Check your connection and try again."); }
        finally
        {
            QrUrl(null);
            client.Disconnect();
            pumping = false;
            await pump;
        }
    }

    async Task LogOn(SteamClient client, CallbackManager manager, string? user, string? password, bool qr, bool remember,
                     CancellationToken cancel)
    {
        string account, refreshToken;
        bool saved = !qr && user == null;
        if (saved)
        {
            var credential = new PasswordVault().FindAllByResource(Vault).FirstOrDefault()
                             ?? throw new InvalidOperationException("Enter your Steam account name and password.");
            credential.RetrievePassword();
            (account, refreshToken) = (credential.UserName, credential.Password);
            Status("Signing in to Steam");
        }
        else
        {
            var details = new AuthSessionDetails
            {
                Username = user, Password = password, IsPersistentSession = remember, Authenticator = this,
                DeviceFriendlyName = "RWND for XBOX",
            };
            AuthPollResult result;
            try
            {
                if (qr)
                {
                    Status("Getting a sign-in code from Steam");
                    var session = await client.Authentication.BeginAuthSessionViaQRAsync(details);
                    session.ChallengeURLChanged = () => QrUrl(session.ChallengeURL);
                    QrUrl(session.ChallengeURL);
                    Status("Scan the QR code with the Steam app");
                    result = await session.PollingWaitForResultAsync(cancel);
                }
                else
                {
                    Status("Signing in to Steam");
                    var session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(details);
                    result = await session.PollingWaitForResultAsync(cancel);
                }
            }
            catch (AuthenticationException e) { throw new InvalidOperationException(SignInError(e.Result)); }
            QrUrl(null);
            (account, refreshToken) = (result.AccountName, result.RefreshToken);
            if (remember)
            {
                Forget();
                new PasswordVault().Add(new PasswordCredential(Vault, account, refreshToken));
            }
        }

        var loggedOn = Waiter<SteamUser.LoggedOnCallback>(manager);
        client.GetHandler<SteamUser>()!.LogOn(new SteamUser.LogOnDetails
        {
            Username = account, AccessToken = refreshToken, ShouldRememberPassword = remember || saved,
        });
        var logon = await loggedOn.Task.WaitAsync(TimeSpan.FromSeconds(60), cancel);
        if (logon.Result == EResult.OK) return;
        if (saved && logon.Result is EResult.AccessDenied or EResult.InvalidPassword or EResult.Expired)
        {
            Forget();
            throw new InvalidOperationException("Your saved Steam sign-in expired. Sign in again with your password.");
        }
        throw new InvalidOperationException(SignInError(logon.Result));
    }

    async Task Fetch(SteamClient client, string folder, CancellationToken cancel)
    {
        var apps = client.GetHandler<SteamApps>()!;
        var content = client.GetHandler<SteamContent>()!;
        Status("Signed in. Getting the game files list");

        var keys = new Dictionary<uint, byte[]>();
        foreach (var (depot, _) in Depots)
        {
            var key = await apps.GetDepotDecryptionKey(depot, App).ToTask().WaitAsync(cancel);
            if (key.Result == EResult.OK) keys[depot] = key.DepotKey;
        }
        // One region depot is enough, like SteamDownload::Refused.
        if (!keys.ContainsKey(359551) || !(keys.ContainsKey(SkuWw) || keys.ContainsKey(SkuRus)))
            throw new InvalidOperationException(
                "This Steam account doesn't own Rainbow Six Siege, so Steam won't let it download the game.");

        var servers = (await content.GetServersForSteamPipe())
            .Where(s => (s.Type == "SteamCache" || s.Type == "CDN") &&
                        (s.AllowedAppIds.Length == 0 || s.AllowedAppIds.Contains(App)))
            .OrderBy(_ => Random.Shared.Next()).ToList();
        if (servers.Count == 0) throw new InvalidOperationException("Steam didn't offer a download server. Try again later.");

        using var cdn = new Client(client);
        int next = 0;
        async Task<T> AnyServer<T>(Func<Server, Task<T>> call, CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                var server = servers[Interlocked.Increment(ref next) % servers.Count];
                try { return await call(server).WaitAsync(ct); }
                catch (Exception) when (attempt < 8 && !ct.IsCancellationRequested)
                {
                    await Task.Delay(500 * attempt, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is not OperationCanceledException)
                {
                    throw new InvalidOperationException(
                        "Steam's servers didn't send the game files. Check your connection, then start again to resume.", e);
                }
            }
        }

        var manifests = new List<(uint Depot, byte[] Key, DepotManifest Manifest)>();
        foreach (var (depot, manifestId) in Depots)
        {
            if (!keys.TryGetValue(depot, out var key)) continue;
            ulong code = await content.GetManifestRequestCode(depot, App, manifestId, "public");
            var manifest = await AnyServer(s => cdn.DownloadManifestAsync(depot, manifestId, code, s, key), cancel);
            if (manifest.FilenamesEncrypted) manifest.DecryptFilenames(key);
            manifests.Add((depot, key, manifest));
        }

        long total = manifests.Sum(m => m.Manifest.Files!.Sum(f => (long)f.TotalSize)), done = 0;
        string root = Path.GetFullPath(folder);
        Directory.CreateDirectory(root);
        try
        {
            long free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
            long have = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            if (total - have > free)
                throw new InvalidOperationException(
                    $"Not enough space. The download needs {Gb(total - have)} more and {Gb(free)} is free.");
        }
        catch (Exception e) when (e is not InvalidOperationException) { } // free space unknown in this sandbox: try anyway

        var clock = Stopwatch.StartNew();
        long reportedAt = 0;
        void Add(long bytes, string file)
        {
            long now = Interlocked.Add(ref done, bytes), ms = clock.ElapsedMilliseconds;
            if (ms - Interlocked.Read(ref reportedAt) < 250 && now != total) return;
            Interlocked.Exchange(ref reportedAt, ms);
            Progress.Report((now, total, file));
        }

        Status("Downloading");
        foreach (var (depot, key, manifest) in manifests)
            foreach (var file in manifest.Files!)
            {
                string path = Path.GetFullPath(Path.Combine(root, file.FileName.Replace('/', '\\')));
                if (!path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Steam sent a file path outside the game folder.");
                if (file.Flags.HasFlag(EDepotFileFlag.Directory)) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string name = Path.GetFileName(path);
                bool existed = File.Exists(path);
                using var handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                                                   FileOptions.Asynchronous);
                if (RandomAccess.GetLength(handle) != (long)file.TotalSize) RandomAccess.SetLength(handle, (long)file.TotalSize);
                await Parallel.ForEachAsync(file.Chunks, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancel },
                    async (chunk, ct) =>
                    {
                        var buffer = new byte[chunk.UncompressedLength];
                        // Resume and repair: keep chunks already on disk that match Steam's checksum (DepotDownloader -validate).
                        if (existed && await RandomAccess.ReadAsync(handle, buffer, (long)chunk.Offset, ct) == buffer.Length &&
                            Adler(buffer) == chunk.Checksum)
                        {
                            Add(buffer.Length, name);
                            return;
                        }
                        int written = await AnyServer(s => cdn.DownloadDepotChunkAsync(depot, chunk, s, buffer, key), ct);
                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, written), (long)chunk.Offset, ct);
                        Add(written, name);
                    });
            }
    }

    // Steam's chunk checksum: Adler-32 seeded with 0, not 1.
    public static uint Adler(ReadOnlySpan<byte> data)
    {
        uint a = 0, b = 0;
        foreach (byte x in data) { a = (a + x) % 65521; b = (b + a) % 65521; }
        return a | (b << 16);
    }

    static string Gb(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";

    static string SignInError(EResult result) => result switch
    {
        EResult.InvalidPassword => "Steam didn't accept that username and password.",
        EResult.RateLimitExceeded or EResult.AccountLoginDeniedThrottle =>
            "Steam is limiting sign-in attempts. Wait a while, then try again.",
        EResult.TwoFactorCodeMismatch or EResult.InvalidLoginAuthCode =>
            "Steam didn't accept the Steam Guard code. Try again with a new code.",
        EResult.AccountLoginDeniedNeedTwoFactor or EResult.FileNotFound =>
            "Steam didn't finish the sign-in. Try again and approve it in the Steam Mobile app.",
        _ => $"Steam sign-in failed ({result}).",
    };

    static TaskCompletionSource<T> Waiter<T>(CallbackManager manager) where T : CallbackMsg
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? subscription = null;
        subscription = manager.Subscribe<T>(cb => { tcs.TrySetResult(cb); subscription?.Dispose(); });
        return tcs;
    }

    // IAuthenticator: SteamKit2 asks for Steam Guard codes here.
    Task<string> IAuthenticator.GetDeviceCodeAsync(bool previousCodeWasIncorrect) =>
        AskCode("Enter the code from the Steam Mobile app", previousCodeWasIncorrect);

    Task<string> IAuthenticator.GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) =>
        AskCode($"Enter the code Steam emailed to {email}", previousCodeWasIncorrect);

    Task<bool> IAuthenticator.AcceptDeviceConfirmationAsync()
    {
        Status("Approve the sign-in in the Steam Mobile app");
        return Task.FromResult(true);
    }
}
