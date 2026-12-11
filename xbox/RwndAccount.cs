using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Authentication.Web;
using Windows.Security.Credentials;

namespace RwndXbox;

public enum SignInProvider { Discord, Steam }

public record RwndSession(string Token, string PlayerId, string DisplayName, string? RefreshToken);

// Port of src/core/account_client.cpp: sign-in, refresh, revoke, profile and invite check.
public sealed class RwndAccount
{
    const string ApiBase = "https://rwnd.gg/api/";
    const string Vault = "RWND", VaultUser = "refresh";
    // Never served: WebAuthenticationBroker stops at this address and hands back the URL with ?code=.
    const string Callback = "http://127.0.0.1:43219/callback/";

    static readonly HttpClient Http = new() { BaseAddress = new Uri(ApiBase), Timeout = TimeSpan.FromSeconds(20) };

    public RwndSession? Session { get; private set; }

    public static async Task<bool> SteamProviderOn()
    {
        try
        {
            using var cts = new CancellationTokenSource(5000);
            var body = await Http.GetFromJsonAsync<JsonObject>("auth/providers", cts.Token);
            return body?["steam"]?.GetValue<bool>() == true;
        }
        catch { return false; }
    }

    public async Task SignIn(SignInProvider provider, CancellationToken cancel)
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        bool pickup = false;
        if (provider == SignInProvider.Discord)
            using (var probe = await Post("auth/launcher/pickup", new { codeVerifier = verifier }, timeout.Token))
                pickup = (int)probe.StatusCode == 410;
        Keep(await (pickup ? Pickup(verifier, challenge, timeout.Token) : Broker(provider, verifier, challenge, timeout.Token)));
    }

    // Discord pickup: the console browser signs in, the app polls for the result.
    async Task<JsonObject> Pickup(string verifier, string challenge, CancellationToken cancel)
    {
        await Windows.System.Launcher.LaunchUriAsync(
            new Uri(ApiBase + "auth/discord/login?mode=launcher&codeChallenge=" + challenge));
        for (;;)
        {
            await Task.Delay(2000, cancel);
            HttpResponseMessage response;
            try { response = await Post("auth/launcher/pickup", new { codeVerifier = verifier, rememberMe = true }, cancel); }
            catch (HttpRequestException) { continue; }
            catch (TaskCanceledException) when (!cancel.IsCancellationRequested) { continue; }
            using (response)
            {
                int status = (int)response.StatusCode;
                if (status == 200) return (await response.Content.ReadFromJsonAsync<JsonObject>(cancel))!;
                if (status == 202 || status == 429 || status >= 500) continue;
                if (status is 409 or 403 or 410)
                {
                    JsonObject? body = null;
                    try { body = await response.Content.ReadFromJsonAsync<JsonObject>(cancel); } catch (JsonException) { }
                    string? state = Str(body, "status");
                    throw new InvalidOperationException(state switch
                    {
                        "cancelled" => "Discord sign-in was cancelled. Try again.",
                        "restricted" => Str(body, "error") ?? "This account or connection is restricted.",
                        "expired" => "Sign-in expired. Try again.",
                        _ => "Discord sign-in failed. Try again.",
                    });
                }
                throw new InvalidOperationException($"Unexpected sign-in answer {status}.");
            }
        }
    }

    // Replaces the desktop loopback listener: the broker shows the sign-in page and catches the redirect.
    async Task<JsonObject> Broker(SignInProvider provider, string verifier, string challenge, CancellationToken cancel)
    {
        string name = provider == SignInProvider.Steam ? "Steam" : "Discord";
        var start = new Uri(ApiBase + (provider == SignInProvider.Steam ? "auth/steam/login" : "auth/discord/login") +
                            "?returnUrl=" + Uri.EscapeDataString(Callback) + "&codeChallenge=" + challenge);
        var result = await WebAuthenticationBroker.AuthenticateAsync(WebAuthenticationOptions.None, start, new Uri(Callback))
            .AsTask(cancel);
        if (result.ResponseStatus == WebAuthenticationStatus.UserCancel)
            throw new InvalidOperationException($"{name} sign-in was cancelled. Try again.");
        if (result.ResponseStatus != WebAuthenticationStatus.Success)
            throw new InvalidOperationException($"{name} sign-in failed ({result.ResponseErrorDetail}). Try again.");
        var query = Query(new Uri(result.ResponseData).Query);
        if (query.TryGetValue("error", out var error))
            throw new InvalidOperationException(error == "access_denied" ? $"{name} sign-in was cancelled. Try again."
                : error == "restricted" ? "This account or connection is restricted." : $"{name} sign-in failed. Try again.");
        if (!query.TryGetValue("code", out var code) || code.Length != 43)
            throw new InvalidOperationException($"{name} sign-in returned no code. Try again.");
        using var response = await Post("auth/token", new { code, codeVerifier = verifier, rememberMe = true }, cancel);
        return await Json(response, cancel);
    }

    public async Task<bool> Resume(CancellationToken cancel)
    {
        string? refresh = Remembered();
        if (refresh == null) return false;
        using var response = await Post("auth/refresh", new { refreshToken = refresh }, cancel);
        if ((int)response.StatusCode is 400 or 401 or 403) { Forget(); return false; }
        Keep(await Json(response, cancel));
        return true;
    }

    public async Task SignOut()
    {
        string? refresh = Session?.RefreshToken ?? Remembered();
        Forget();
        Session = null;
        if (refresh == null) return;
        try { using var _ = await Post("auth/refresh/revoke", new { refreshToken = refresh }, CancellationToken.None); }
        catch (HttpRequestException) { } // signed out locally either way
    }

    public async Task<JsonObject> Me(CancellationToken cancel)
    {
        using var response = await Get("me", cancel);
        return await Json(response, cancel);
    }

    public async Task<bool> NeedsInvite(CancellationToken cancel)
    {
        try
        {
            using var response = await Get("social/download-access", cancel);
            if ((int)response.StatusCode != 200) return false;
            var body = await response.Content.ReadFromJsonAsync<JsonObject>(cancel);
            return body?["allowed"] is JsonValue v && v.TryGetValue<bool>(out var allowed) && !allowed;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    void Keep(JsonObject body)
    {
        Session = new RwndSession(Str(body, "token") ?? throw new InvalidOperationException("Empty login response."),
                                  Str(body, "playerId") ?? "", Str(body, "displayName") ?? "", Str(body, "refreshToken"));
        // shortcut: no access-token expiry tracking; the app refreshes on every launch, add expiry if sessions get long.
        Forget();
        if (Session.RefreshToken != null) new PasswordVault().Add(new PasswordCredential(Vault, VaultUser, Session.RefreshToken));
    }

    static string? Remembered()
    {
        try { var c = new PasswordVault().Retrieve(Vault, VaultUser); c.RetrievePassword(); return c.Password; }
        catch { return null; } // Retrieve throws when nothing is stored
    }

    static void Forget()
    {
        var vault = new PasswordVault();
        try { foreach (var c in vault.FindAllByResource(Vault)) vault.Remove(c); } catch { } // throws when empty
    }

    Task<HttpResponseMessage> Get(string path, CancellationToken cancel)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", Session?.Token);
        return Http.SendAsync(request, cancel);
    }

    static Task<HttpResponseMessage> Post(string path, object body, CancellationToken cancel) =>
        Http.PostAsJsonAsync(path, body, cancel);

    static async Task<JsonObject> Json(HttpResponseMessage response, CancellationToken cancel)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"RWND answered {(int)response.StatusCode}. Try again.");
        return await response.Content.ReadFromJsonAsync<JsonObject>(cancel)
               ?? throw new InvalidOperationException("Empty response from RWND.");
    }

    static string? Str(JsonObject? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static System.Collections.Generic.Dictionary<string, string> Query(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0]))
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString((g.First().ElementAtOrDefault(1) ?? "").Replace('+', ' ')));
}
