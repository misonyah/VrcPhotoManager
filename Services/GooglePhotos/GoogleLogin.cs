using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VrcPhotoManager.Services.GooglePhotos;

/// <summary>The user's own Google Cloud app (its downloaded client file), and what a login left: a refresh token.</summary>
public sealed record GoogleAccount(string ClientId, string ClientSecret, string? RefreshToken = null)
{
    // Never the secrets, not even by accident in a message.
    public override string ToString() => RefreshToken is null ? "Google app, not logged in" : "Google app, logged in";

    /// <summary>Reads the JSON file Google offers when an OAuth client is made.</summary>
    public static GoogleAccount FromClientFile(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("web", out _))
                throw new InvalidDataException("This client is for a website. Make one of the type Desktop app.");
            if (doc.RootElement.TryGetProperty("installed", out var app)
                && app.TryGetProperty("client_id", out var id) && id.GetString() is { Length: > 0 } clientId
                && app.TryGetProperty("client_secret", out var secret) && secret.GetString() is { Length: > 0 } clientSecret)
                return new(clientId, clientSecret);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        throw new InvalidDataException("This isn't a client file of Google. It is the JSON file you can download right after making the OAuth client.");
    }
}

/// <summary>The saved login doesn't work any more, or was refused.</summary>
public sealed class GoogleLoginException(string message) : Exception(message);

/// <summary>Logs in to Google in the user's own browser (OAuth 2.0 for desktop apps, with PKCE): the app never sees the password.
/// The browser brings the answer to an address on this PC that exists only while the login runs.</summary>
public sealed class GoogleLogin(HttpClient http, Action<string> openBrowser)
{
    /// <summary>Only the photos the user picks, only reading.</summary>
    public const string Scope = "https://www.googleapis.com/auth/photospicker.mediaitems.readonly";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";

    private string? _accessToken;
    private DateTime _expires;

    /// <summary>The account with its new refresh token.</summary>
    public async Task<GoogleAccount> LogInAsync(GoogleAccount account, CancellationToken token)
    {
        string verifier = Random(), state = Random();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        openBrowser("https://accounts.google.com/o/oauth2/v2/auth?" + Form(
            ("client_id", account.ClientId), ("redirect_uri", redirect), ("response_type", "code"), ("scope", Scope), ("state", state),
            ("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))), ("code_challenge_method", "S256"),
            ("access_type", "offline"), ("prompt", "consent")));

        string code = await WaitForCodeAsync(listener, state, token);
        var answer = await AskTokenAsync(token, ("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirect),
            ("client_id", account.ClientId), ("client_secret", account.ClientSecret), ("code_verifier", verifier));
        if (!answer.TryGetProperty("refresh_token", out var refresh) || refresh.GetString() is not { Length: > 0 } saved)
            throw new GoogleLoginException("Google sent no lasting login. Log in again.");
        if (!answer.TryGetProperty("scope", out var scope) || !(scope.GetString() ?? "").Split(' ').Contains(Scope))
            throw new GoogleLoginException("The login worked, but without access to picked photos. Log in again and leave that box ticked.");
        return account with { RefreshToken = saved };
    }

    /// <summary>A token for one hour, renewed when it is nearly over.</summary>
    public async Task<string> AccessTokenAsync(GoogleAccount account, CancellationToken token)
    {
        if (_accessToken is not null && DateTime.UtcNow < _expires) return _accessToken;
        if (account.RefreshToken is null) throw new GoogleLoginException("Log in to Google first.");
        await AskTokenAsync(token, ("grant_type", "refresh_token"), ("refresh_token", account.RefreshToken),
            ("client_id", account.ClientId), ("client_secret", account.ClientSecret));
        return _accessToken!;
    }

    /// <summary>Ends the login at Google too. Best effort: without a connection the user can do it in their Google account.</summary>
    public async Task<bool> LogOutAsync(GoogleAccount account, CancellationToken token)
    {
        _accessToken = null;
        if (account.RefreshToken is null) return true;
        try
        {
            using var answer = await http.PostAsync("https://oauth2.googleapis.com/revoke", Body(("token", account.RefreshToken)), token);
            return answer.IsSuccessStatusCode;
        }
        catch (HttpRequestException) { return false; }
    }

    private async Task<JsonElement> AskTokenAsync(CancellationToken token, params (string, string)[] fields)
    {
        using var answer = await http.PostAsync(TokenUrl, Body(fields), token);
        JsonElement json;
        try { json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(token)).RootElement.Clone(); }
        catch (JsonException) { throw new HttpRequestException($"Google answered with {(int)answer.StatusCode}."); }
        if (!answer.IsSuccessStatusCode)
        {
            string error = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e.ToString() : ((int)answer.StatusCode).ToString();
            throw error switch
            {
                "invalid_grant" => new GoogleLoginException("The Google login has expired. Log in again. (While your Google app is in testing, a login lasts 7 days.)"),
                "invalid_client" or "unauthorized_client" => new GoogleLoginException("Google doesn't know this client file any more. Choose a new one."),
                _ => new HttpRequestException($"Google refused the login: {error}."),
            };
        }
        _accessToken = json.GetProperty("access_token").GetString();
        _expires = DateTime.UtcNow.AddSeconds((json.TryGetProperty("expires_in", out var seconds) ? seconds.GetInt32() : 3600) - 120);
        return json;
    }

    private static async Task<string> WaitForCodeAsync(TcpListener listener, string state, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var one = CancellationTokenSource.CreateLinkedTokenSource(token);
            one.CancelAfter(TimeSpan.FromSeconds(10)); // browsers also open connections they never use
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string? line = await reader.ReadLineAsync(one.Token);
                while (await reader.ReadLineAsync(one.Token) is { Length: > 0 }) { }
                var query = Query(line);
                bool mine = query.GetValueOrDefault("state") == state;
                string? code = mine ? query.GetValueOrDefault("code") : null, error = mine ? query.GetValueOrDefault("error") : null;
                string text = code is not null ? "Logged in. You can close this tab and go back to VRC Photo Manager."
                    : error is not null ? "Not logged in. You can close this tab." : "Nothing here.";
                byte[] page = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>VRC Photo Manager</title><p style=\"font:18px sans-serif;margin:3em\">{text}</p>");
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {(mine ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {page.Length}\r\nConnection: close\r\n\r\n"), one.Token);
                await stream.WriteAsync(page, one.Token);
                if (code is not null) return code;
                if (error is not null) throw new GoogleLoginException(error == "access_denied" ? "You didn't allow access, so nothing was saved." : $"Google refused the login: {error}.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    private static Dictionary<string, string> Query(string? requestLine)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (requestLine?.Split(' ') is not ["GET", var path, ..] || path.IndexOf('?') is not (>= 0 and var at)) return result;
        foreach (string pair in path[(at + 1)..].Split('&'))
            if (pair.Split('=', 2) is [var name, var value]) result[Uri.UnescapeDataString(name)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        return result;
    }

    private static string Random() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Form(params (string Name, string Value)[] fields) => string.Join('&', fields.Select(f => $"{f.Name}={Uri.EscapeDataString(f.Value)}"));
    private static FormUrlEncodedContent Body(params (string Name, string Value)[] fields) => new(fields.Select(f => KeyValuePair.Create(f.Name, f.Value)));

    public static void OpenBrowser(string address) => Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();
}
