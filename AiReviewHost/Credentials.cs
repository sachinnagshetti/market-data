using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DreamAlpha.AiReview;

public sealed class CredentialProfile
{
    public Guid ProfileId { get; set; } = Guid.NewGuid();
    public string BillingRoute { get; set; } = "";
    public string Label { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string? RefreshToken { get; set; }
    public string? IdToken { get; set; }
    public string? ClientId { get; set; }
    public string? Subject { get; set; }
    public string? Email { get; set; }
    public string? AccountId { get; set; }
    public string? WorkspaceId { get; set; }
    public string[] Scopes { get; set; } = [];
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool AllowanceOnlyConfirmed { get; set; }
    public DateTimeOffset? CatalogRefreshedAt { get; set; }
    public string[] CatalogOrder { get; set; } = [];
    public override string ToString() => $"CredentialProfile {{ ProfileId={ProfileId}, BillingRoute={BillingRoute}, Credentials=[redacted] }}";
}

public interface ICredentialProtection
{
    byte[] Protect(byte[] plaintext);
    byte[] Unprotect(byte[] ciphertext);
}

public sealed class WindowsCredentialProtection : ICredentialProtection
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DreamAlpha.AiReview.Credentials.v1");
    public byte[] Protect(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new AiFailure("secure_storage_unavailable", "Windows DPAPI is required for AI credentials.");
        return ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }
    public byte[] Unprotect(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new AiFailure("secure_storage_unavailable", "Windows DPAPI is required for AI credentials.");
        return ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
    }
}

public sealed class CredentialVault(string root, ICredentialProtection protection)
{
    private readonly string directory = Path.Combine(Path.GetFullPath(root), ".local", "ai-auth");
    private readonly SemaphoreSlim gate = new(1, 1);
    private string FileFor(string route) => Path.Combine(directory, AiRoutes.Check(route) + ".dpapi");
    public async Task<CredentialProfile?> LoadAsync(string route, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try { return await ReadAsync(route, ct); }
        finally { gate.Release(); }
    }
    private async Task<CredentialProfile?> ReadAsync(string route, CancellationToken ct)
    {
            var file = FileFor(route);
            if (!File.Exists(file)) return null;
            if (new FileInfo(file).Length > 2 * 1024 * 1024) throw new AiFailure("credential_store_invalid", "The saved AI connection needs to be reconnected.");
            byte[]? plain = null;
            try
            {
                plain = protection.Unprotect(await File.ReadAllBytesAsync(file, ct));
                var p = JsonSerializer.Deserialize<CredentialProfile>(plain, AiJson.Options);
                if (p is null || p.BillingRoute != route || p.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(p.AccessToken))
                    throw new AiFailure("credential_store_invalid", "The saved AI connection needs to be reconnected.");
                return p;
            }
            catch (Exception e) when (e is CryptographicException or JsonException)
            { throw new AiFailure("credential_store_unavailable", "The saved AI connection cannot be opened by this Windows account."); }
            finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); }
    }
    public async Task SaveAsync(CredentialProfile profile, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try { await WriteAsync(profile, ct); }
        finally { gate.Release(); }
    }
    public async Task<CredentialProfile> UpdateAsync(string route, Guid expectedProfile, Action<CredentialProfile> update, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var current = await ReadAsync(route, ct);
            if (current is null || current.ProfileId != expectedProfile) throw new AiFailure("account_changed", "The selected AI connection changed; reload the connection and models.", 409);
            update(current); await WriteAsync(current, ct); return current;
        }
        finally { gate.Release(); }
    }
    private async Task WriteAsync(CredentialProfile profile, CancellationToken ct)
    {
        byte[]? plain = null; string? temp = null;
        try
        {
            if (profile.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(profile.AccessToken)) throw new AiFailure("invalid_credentials", "A complete authorized connection is required.");
            Directory.CreateDirectory(directory);
            plain = JsonSerializer.SerializeToUtf8Bytes(profile, AiJson.Options);
            var encrypted = protection.Protect(plain);
            var file = FileFor(profile.BillingRoute);
            temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { await stream.WriteAsync(encrypted, ct); stream.Flush(true); }
            // Retain each registration under its own protected profile as well as the active route.
            var registration = Path.Combine(directory, profile.ProfileId.ToString("N") + ".dpapi");
            var registrationTemp = registration + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { await File.WriteAllBytesAsync(registrationTemp, encrypted, ct); File.Move(registrationTemp, registration, true); }
            finally { if (File.Exists(registrationTemp)) File.Delete(registrationTemp); }
            File.Move(temp, file, true); temp = null;
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
            if (temp != null) { try { File.Delete(temp); } catch (IOException) { } }
        }
    }
    public async Task<string?> RegistrationAsync(string? issuedClientId = null, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        byte[]? plain = null; string? temp = null;
        try
        {
            var file = Path.Combine(directory, "pending-registration.dpapi");
            if (issuedClientId is null)
            {
                if (!File.Exists(file)) return null;
                plain = protection.Unprotect(await File.ReadAllBytesAsync(file, ct));
                return Encoding.UTF8.GetString(plain);
            }
            if (issuedClientId.Length > 512 || issuedClientId.Length == 0 || issuedClientId == "dynamic_agent_client" || issuedClientId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                throw new AiFailure("oauth_registration_invalid", "The AI sign-in returned an invalid registration identifier.");
            Directory.CreateDirectory(directory); plain = Encoding.UTF8.GetBytes(issuedClientId);
            temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { await stream.WriteAsync(protection.Protect(plain), ct); stream.Flush(true); }
            File.Move(temp, file, true); temp = null; return issuedClientId;
        }
        catch (CryptographicException) { throw new AiFailure("credential_store_unavailable", "The pending AI registration cannot be opened by this Windows account."); }
        finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); if (temp != null && File.Exists(temp)) File.Delete(temp); gate.Release(); }
    }
    public async Task<string> HostIdAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(directory);
            var file = Path.Combine(directory, "host-id.txt");
            if (File.Exists(file))
            {
                var value = (await File.ReadAllTextAsync(file, ct)).Trim();
                if (!value.StartsWith("urn:uuid:", StringComparison.Ordinal) || !Guid.TryParse(value[9..], out _)) throw new AiFailure("host_identity_invalid", "The saved AI host identity is invalid.");
                return value;
            }
            var id = "urn:uuid:" + Guid.NewGuid();
            await File.WriteAllTextAsync(file, id, ct); return id;
        }
        finally { gate.Release(); }
    }
}
