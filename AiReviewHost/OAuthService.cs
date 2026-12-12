using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DreamAlpha.AiReview;

public sealed record VerifiedIdentity(string Subject, string? Email, string? AccountId = null, string? WorkspaceId = null);
public sealed class IdTokenValidator(HttpClient http, TimeProvider clock)
{
    public async Task<VerifiedIdentity> ValidateAsync(string token, string clientId, string? nonce, CancellationToken ct)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3 || token.Length > 64 * 1024) throw Invalid();
            using var header = JsonDocument.Parse(Decode(parts[0]));
            using var claims = JsonDocument.Parse(Decode(parts[1]));
            if (AiJson.Text(header.RootElement, "alg") != "RS256" || AiJson.Text(header.RootElement, "kid") is not { Length: > 0 } kid) throw Invalid();
            using var response = await http.GetAsync("https://auth.openai.com/.well-known/jwks.json", ct);
            await OpenAiProvider.EnsureSuccessAsync(response, ct);
            using var jwks = await OpenAiProvider.ReadJsonAsync(response, ct);
            if (!jwks.RootElement.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.Array) throw Invalid();
            var candidates = keys.EnumerateArray().Where(k => AiJson.Text(k, "kid") == kid && AiJson.Text(k, "kty") == "RSA").ToArray();
            if (candidates.Length != 1) throw Invalid();
            var key = candidates[0];
            if (AiJson.Text(key, "alg") is { } alg && alg != "RS256" || AiJson.Text(key, "use") is { } use && use != "sig") throw Invalid();
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = Decode(AiJson.Text(key, "n") ?? ""), Exponent = Decode(AiJson.Text(key, "e") ?? "") });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw Invalid();
            var c = claims.RootElement;
            var audValid = c.TryGetProperty("aud", out var aud) && (aud.ValueKind == JsonValueKind.String && aud.GetString() == clientId || aud.ValueKind == JsonValueKind.Array && aud.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == clientId));
            var now = clock.GetUtcNow().ToUnixTimeSeconds();
            if (AiJson.Text(c, "iss") != "https://auth.openai.com" || !audValid || AiJson.Integer(c, "exp") is not { } exp || exp <= now || AiJson.Integer(c, "nbf") is { } nbf && nbf > now + 60 || AiJson.Integer(c, "iat") is { } iat && iat > now + 60) throw Invalid();
            if (aud.ValueKind == JsonValueKind.Array && aud.GetArrayLength() > 1 && AiJson.Text(c, "azp") != clientId) throw Invalid();
            if (nonce != null && !FixedEquals(AiJson.Text(c, "nonce"), nonce)) throw Invalid();
            var subject = AiJson.Text(c, "sub");
            if (string.IsNullOrWhiteSpace(subject)) throw Invalid();
            // Optional provider namespaced claims are covered by the verified signature.
            // Issued client_id remains the required workspace-bound registration identifier.
            var auth = c.TryGetProperty("https://api.openai.com/auth", out var authClaims) && authClaims.ValueKind == JsonValueKind.Object ? authClaims : c;
            return new(subject, AiJson.Text(c, "email"), AiJson.Text(auth, "chatgpt_account_id"), AiJson.Text(auth, "workspace_id") ?? AiJson.Text(auth, "chatgpt_workspace_id"));
        }
        catch (Exception e) when (e is JsonException or FormatException or CryptographicException or ArgumentException)
        { throw Invalid(); }
    }
    private static AiFailure Invalid() => new("oauth_identity_invalid", "The AI sign-in identity could not be verified. The previous connection was retained.", 401);
    public static bool FixedEquals(string? a, string? b) => a != null && b != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    public static string Encode(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] Decode(string value) { var raw = value.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(raw.PadRight((raw.Length + 3) / 4 * 4, '=')); }
}

public sealed class OAuthService(HttpClient http, CredentialVault vault, IdTokenValidator validator, TimeProvider clock)
{
    public const string Callback = "http://127.0.0.1:8792/auth/callback";
    private const string Resource = "https://api.openai.com/v1";
    private static readonly string[] RequestedScopes = ["openid", "profile", "email", "offline_access", "resource.invoke", "chatgpt.tokens.use.direct"];
    private sealed record Pending(string State, string Nonce, string Verifier, string ClientId, CredentialProfile? Previous, DateTimeOffset Created);
    private readonly ConcurrentDictionary<string, Pending> pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim refreshGate = new(1, 1);

    public async Task<string> StartAsync(CancellationToken ct)
    {
        var previous = await vault.LoadAsync(AiRoutes.Allowance, ct);
        var id = previous?.ClientId ?? await vault.RegistrationAsync(ct: ct) ?? "dynamic_agent_client";
        var state = IdTokenValidator.Encode(RandomNumberGenerator.GetBytes(32));
        var nonce = IdTokenValidator.Encode(RandomNumberGenerator.GetBytes(32));
        var verifier = IdTokenValidator.Encode(RandomNumberGenerator.GetBytes(48));
        foreach (var old in pending.Where(p => clock.GetUtcNow() - p.Value.Created > TimeSpan.FromMinutes(15))) pending.TryRemove(old.Key, out _);
        if (pending.Count >= 10) throw new AiFailure("oauth_pending", "Finish an existing AI sign-in attempt before starting another.", 409);
        pending[state] = new(state, nonce, verifier, id, previous, clock.GetUtcNow());
        var args = new Dictionary<string, string>
        {
            ["client_id"] = id, ["ext_agent_host_id"] = await vault.HostIdAsync(ct), ["response_type"] = "code",
            ["redirect_uri"] = Callback, ["scope"] = string.Join(' ', RequestedScopes), ["resource"] = Resource,
            ["state"] = state, ["nonce"] = nonce, ["code_challenge_method"] = "S256",
            ["code_challenge"] = IdTokenValidator.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (id == "dynamic_agent_client") args["agent_name_hint"] = "Dream Alpha";
        else
        {
            if (previous?.IdToken is { } hint) args["id_token_hint"] = hint;
            if (previous?.Email is { } email) args["login_hint"] = email;
        }
        return "https://auth.openai.com/api/accounts/authorize?" + string.Join('&', args.Select(k => Uri.EscapeDataString(k.Key) + "=" + Uri.EscapeDataString(k.Value)));
    }

    public async Task<CredentialProfile> CompleteAsync(string? state, string? code, string? issuedClientId, string? error, CancellationToken ct)
    {
        if (state is null || !pending.TryGetValue(state, out var p) || !IdTokenValidator.FixedEquals(p.State, state) || clock.GetUtcNow() - p.Created > TimeSpan.FromMinutes(15))
            throw new AiFailure("oauth_state_invalid", "This AI sign-in attempt is invalid or expired. Start a new sign-in.", 400);
        if (!pending.TryRemove(state, out _)) throw new AiFailure("oauth_state_invalid", "This AI sign-in attempt has already been used.", 400);
        if (!string.IsNullOrEmpty(error)) throw new AiFailure("oauth_cancelled", "AI sign-in was not authorized. The previous connection was retained.", 400);
        if (string.IsNullOrWhiteSpace(code) || code.Length > 8192) throw new AiFailure("oauth_code_missing", "The AI authorization response was incomplete.", 400);
        var clientId = p.ClientId == "dynamic_agent_client" ? issuedClientId : p.ClientId;
        if (string.IsNullOrWhiteSpace(clientId) || clientId == "dynamic_agent_client" || clientId.Length > 512 || p.ClientId != "dynamic_agent_client" && issuedClientId != null && issuedClientId != p.ClientId)
            throw new AiFailure("oauth_registration_invalid", "The AI registration did not return the expected client identity.", 400);
        // Retain issued registration even if this one-use code cannot be exchanged.
        // It remains inactive until signature, identity and plan scopes validate.
        if (p.Previous is null) await vault.RegistrationAsync(clientId, ct);
        using var tokens = await TokenAsync(new() { ["grant_type"] = "authorization_code", ["client_id"] = clientId, ["code"] = code, ["code_verifier"] = p.Verifier, ["redirect_uri"] = Callback, ["resource"] = Resource }, ct);
        var root = tokens.RootElement;
        var idToken = AiJson.Text(root, "id_token") ?? throw new AiFailure("oauth_identity_missing", "AI sign-in did not return an identity token.", 401);
        var identity = await validator.ValidateAsync(idToken, clientId, p.Nonce, ct);
        if (p.Previous?.Subject is { } prior && (identity.Subject != prior || clientId != p.Previous.ClientId || !SameScope(p.Previous, identity)))
            throw new AiFailure("oauth_account_changed", "The returned account does not match the selected saved connection. The previous connection was retained.", 401);
        var scopes = ParseScopes(root, null);
        EnsurePlanScopes(scopes);
        var profile = new CredentialProfile
        {
            ProfileId = p.Previous?.ProfileId ?? Guid.NewGuid(), BillingRoute = AiRoutes.Allowance,
            Label = identity.Email ?? "ChatGPT account", Subject = identity.Subject, Email = identity.Email, ClientId = clientId,
            AccessToken = Access(root), RefreshToken = AiJson.Text(root, "refresh_token"), IdToken = idToken,
            AccountId = identity.AccountId, WorkspaceId = identity.WorkspaceId,
            Scopes = scopes, ExpiresAt = Expiry(root), AllowanceOnlyConfirmed = p.Previous?.AllowanceOnlyConfirmed ?? false,
            CatalogOrder = p.Previous?.CatalogOrder ?? [], CatalogRefreshedAt = p.Previous?.CatalogRefreshedAt
        };
        if (p.Previous != null)
            profile = await vault.UpdateAsync(AiRoutes.Allowance, p.Previous.ProfileId, active => CopyTokens(profile, active), ct);
        else await vault.SaveAsync(profile, ct);
        return profile;
    }

    public async Task<CredentialProfile> AuthorizedProfileAsync(string route, CancellationToken ct)
    {
        AiRoutes.Check(route);
        await refreshGate.WaitAsync(ct);
        try
        {
            var profile = await vault.LoadAsync(route, ct) ?? throw new AiFailure("connection_required", "Connect the selected billing route before requesting AI research.", 401);
            if (route == AiRoutes.Api) return profile;
            EnsurePlanScopes(profile.Scopes);
            // No invented expiry: only refresh using the expiry returned by the authorization server.
            if (profile.ExpiresAt is null || profile.ExpiresAt > clock.GetUtcNow().AddSeconds(60)) return profile;
            if (string.IsNullOrEmpty(profile.RefreshToken) || string.IsNullOrEmpty(profile.ClientId)) throw new AiFailure("reauthorization_required", "The ChatGPT access token expired and needs sign-in again.", 401);
            using var tokens = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["client_id"] = profile.ClientId, ["refresh_token"] = profile.RefreshToken, ["resource"] = Resource }, ct);
            var root = tokens.RootElement;
            if (AiJson.Text(root, "id_token") is { } id)
            {
                var identity = await validator.ValidateAsync(id, profile.ClientId, null, ct);
                if (identity.Subject != profile.Subject || !SameScope(profile, identity)) throw new AiFailure("oauth_account_changed", "Refreshed credentials did not match the saved AI identity or workspace.", 401);
                profile.IdToken = id;
                profile.AccountId = identity.AccountId; profile.WorkspaceId = identity.WorkspaceId;
            }
            profile.AccessToken = Access(root);
            profile.RefreshToken = AiJson.Text(root, "refresh_token") ?? profile.RefreshToken;
            profile.Scopes = ParseScopes(root, profile.Scopes); EnsurePlanScopes(profile.Scopes);
            profile.ExpiresAt = Expiry(root);
            return await vault.UpdateAsync(route, profile.ProfileId, active => CopyTokens(profile, active), ct);
        }
        finally { refreshGate.Release(); }
    }

    public async Task ConfirmPolicyAsync(bool confirmed, CancellationToken ct)
    {
        await refreshGate.WaitAsync(ct);
        try
        {
            var p = await vault.LoadAsync(AiRoutes.Allowance, ct) ?? throw new AiFailure("connection_required", "Connect ChatGPT before confirming the allowance policy.", 401);
            await vault.UpdateAsync(AiRoutes.Allowance, p.ProfileId, current => current.AllowanceOnlyConfirmed = confirmed, ct);
        }
        finally { refreshGate.Release(); }
    }
    private async Task<JsonDocument> TokenAsync(Dictionary<string, string> values, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://auth.openai.com/api/accounts/oauth/token") { Content = new FormUrlEncodedContent(values) };
        using var response = await http.SendAsync(request, deadline.Token);
        if (!response.IsSuccessStatusCode) throw new AiFailure("reauthorization_required", "The AI authorization server rejected the token request. Sign in again; no retry was submitted and the previous credentials were retained.", 401);
        return await OpenAiProvider.ReadJsonAsync(response, deadline.Token);
    }
    private static string Access(JsonElement root)
    {
        if (AiJson.Text(root, "token_type") is { } type && !type.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) throw new AiFailure("oauth_token_invalid", "The authorization server returned an unsupported token type.", 401);
        return AiJson.Text(root, "access_token") is { Length: > 0 } token ? token : throw new AiFailure("oauth_token_invalid", "The authorization server returned incomplete credentials.", 401);
    }
    private DateTimeOffset? Expiry(JsonElement root) => AiJson.Integer(root, "expires_in") is > 0 and < 31536000 ? clock.GetUtcNow().AddSeconds(AiJson.Integer(root, "expires_in")!.Value) : null;
    private static string[] ParseScopes(JsonElement root, string[]? previous) => AiJson.Text(root, "scope") is { } scope ? scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray() : previous ?? [];
    private static void EnsurePlanScopes(string[] scopes)
    { if (!scopes.Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal) || !scopes.Contains("resource.invoke", StringComparer.Ordinal)) throw new AiFailure("plan_permission_required", "This connection has not granted ChatGPT plan usage permission. Reconnect and grant plan usage.", 403); }
    private static bool SameScope(CredentialProfile profile, VerifiedIdentity identity) =>
        (profile.AccountId is null || profile.AccountId == identity.AccountId) && (profile.WorkspaceId is null || profile.WorkspaceId == identity.WorkspaceId);
    private static void CopyTokens(CredentialProfile source, CredentialProfile target)
    {
        target.AccessToken = source.AccessToken; target.RefreshToken = source.RefreshToken; target.IdToken = source.IdToken;
        target.ClientId = source.ClientId; target.Subject = source.Subject; target.Email = source.Email; target.Label = source.Label;
        target.AccountId = source.AccountId; target.WorkspaceId = source.WorkspaceId; target.Scopes = source.Scopes; target.ExpiresAt = source.ExpiresAt;
    }
}
