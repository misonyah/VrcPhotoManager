using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VrcPhotoManager.Data;

namespace VrcPhotoManager.Services;

/// <summary>
/// Encrypts the VRCDN session cookie with Windows DPAPI (tied to the current Windows
/// account, no password needed) by default. If the user sets a password, an additional
/// AES layer (key derived via PBKDF2) wraps the DPAPI blob before it's persisted, so even
/// another process running as the same Windows user can't read it without the password too.
/// </summary>
public class CredentialStore
{
    private const string CookieKey = "vrcdn_session_cookie";
    private const string PasswordSaltKey = "password_salt";
    private const int Pbkdf2Iterations = 200_000;
    private const string GistTokenKey = "github_gist_token";
    private const string DiscordBotTokenKey = "discord_bot_token";
    private const string R2KeyKey = "r2_api_key";
    private const string McpHttpKeyKey = "mcp_http_key";
    private const string GoogleAccountKey = "google_account";

    private readonly PhotoRepository _repo;

    public CredentialStore(PhotoRepository repo)
    {
        _repo = repo;
    }

    public bool IsPasswordProtected => _repo.GetSetting(PasswordSaltKey) is not null;

    public void SaveCookie(string cookieValue, string? password)
    {
        byte[] plain = Encoding.UTF8.GetBytes(cookieValue);
        byte[] dpapiProtected = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

        if (string.IsNullOrEmpty(password))
        {
            _repo.SetSetting(CookieKey, dpapiProtected);
            return;
        }

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        byte[] encrypted = AesEncrypt(dpapiProtected, key);

        _repo.SetSetting(PasswordSaltKey, salt);
        _repo.SetSetting(CookieKey, encrypted);
    }

    public string? LoadCookie(string? password)
    {
        byte[]? stored = _repo.GetSetting(CookieKey);
        if (stored is null) return null;

        byte[]? salt = _repo.GetSetting(PasswordSaltKey);
        byte[] dpapiProtected;
        if (salt is not null)
        {
            if (string.IsNullOrEmpty(password))
                throw new InvalidOperationException("This credential is password-protected; a password is required.");
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
            dpapiProtected = AesDecrypt(stored, key);
        }
        else
        {
            dpapiProtected = stored;
        }

        byte[] plain = ProtectedData.Unprotect(dpapiProtected, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>DPAPI-only (no password layer, unlike SaveCookie/LoadCookie) - the gist-scope
    /// GitHub token is real but lower-stakes than the VRCDN session (it can only read/write this
    /// app's own gists, nothing else), so YAGNI on the extra password-protection option unless
    /// asked for later.</summary>
    public void SaveGistToken(string token)
    {
        byte[] plain = Encoding.UTF8.GetBytes(token);
        byte[] dpapiProtected = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        _repo.SetSetting(GistTokenKey, dpapiProtected);
    }

    public string? LoadGistToken()
    {
        byte[]? stored = _repo.GetSetting(GistTokenKey);
        if (stored is null) return null;
        byte[] plain = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>DPAPI-only (no password layer, unlike SaveCookie/LoadCookie) - the Discord bot
    /// token is scoped to a single bot and lower-stakes than the VRCDN session, so YAGNI on the
    /// extra password-protection option unless asked for later.</summary>
    public void SaveDiscordBotToken(string token)
    {
        byte[] plain = Encoding.UTF8.GetBytes(token);
        byte[] dpapiProtected = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        _repo.SetSetting(DiscordBotTokenKey, dpapiProtected);
    }

    public string? LoadDiscordBotToken()
    {
        byte[]? stored = _repo.GetSetting(DiscordBotTokenKey);
        if (stored is null) return null;
        byte[] plain = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>The Cloudflare R2 key pair for gallery videos. DPAPI-only like the gist token: it should be a
    /// token for one bucket. Null removes it.</summary>
    public void SaveR2Key(Gallery.R2Key? key) => _repo.SetSetting(R2KeyKey, key is null ? []
        : ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(key), null, DataProtectionScope.CurrentUser));

    /// <summary>Null when none is saved, or when it can't be decrypted (database copied from another account).</summary>
    public Gallery.R2Key? LoadR2Key()
    {
        if (_repo.GetSetting(R2KeyKey) is not { Length: > 0 } stored) return null;
        try { return JsonSerializer.Deserialize<Gallery.R2Key>(ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>The user's own Google app and its login, for Google Photos. DPAPI-only: it can only read photos the user picks. Null removes it.</summary>
    public void SaveGoogleAccount(GooglePhotos.GoogleAccount? account) => _repo.SetSetting(GoogleAccountKey, account is null ? []
        : ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(account), null, DataProtectionScope.CurrentUser));

    /// <summary>Null when none is saved, or when it can't be decrypted (database copied from another account).</summary>
    public GooglePhotos.GoogleAccount? LoadGoogleAccount()
    {
        if (_repo.GetSetting(GoogleAccountKey) is not { Length: > 0 } stored) return null;
        try { return JsonSerializer.Deserialize<GooglePhotos.GoogleAccount>(ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>The key Claude must send to McpHttpHost, made on first use. DPAPI-only: it is useless
    /// off this PC. One that can't be decrypted (database copied from another account) is replaced.</summary>
    public string GetOrCreateMcpHttpKey()
    {
        if (_repo.GetSetting(McpHttpKeyKey) is { } stored)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { }
        }
        string key = Mcp.McpHttpHost.NewKey();
        _repo.SetSetting(McpHttpKeyKey, ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser));
        return key;
    }

    private static byte[] AesEncrypt(byte[] data, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();
        using var encryptor = aes.CreateEncryptor();
        byte[] cipher = encryptor.TransformFinalBlock(data, 0, data.Length);
        return [.. aes.IV, .. cipher];
    }

    private static byte[] AesDecrypt(byte[] ivAndCipher, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] iv = ivAndCipher[..16];
        byte[] cipher = ivAndCipher[16..];
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
    }
}
