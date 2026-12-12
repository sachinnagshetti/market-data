using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DreamAlpha.AiReview;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AiReviewHost.Tests;

internal sealed class FixedClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}
internal sealed class TestProtection : ICredentialProtection
{
    // Tests never persist a real credential. Prefix prevents accidentally reading the fixture as JSON.
    public byte[] Protect(byte[] plaintext) => [1, 2, 3, .. plaintext.Select(x => (byte)(x ^ 0x5a))];
    public byte[] Unprotect(byte[] ciphertext) => ciphertext.Skip(3).Select(x => (byte)(x ^ 0x5a)).ToArray();
}
internal sealed class TestFolder : IDisposable
{
    private static readonly string Parent = Path.Combine(AppContext.BaseDirectory, "fixture-data");
    public string Root { get; } = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
    public TestFolder() => Directory.CreateDirectory(Root);
    public void Dispose() { if (Path.GetFullPath(Root).StartsWith(Path.GetFullPath(Parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(Root)) Directory.Delete(Root, true); }
}
internal sealed class SigningFixture : IDisposable
{
    public RSA Rsa { get; } = RSA.Create(2048);
    public string Jwks { get { var k = Rsa.ExportParameters(false); return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "fixture", alg = "RS256", use = "sig", n = IdTokenValidator.Encode(k.Modulus!), e = IdTokenValidator.Encode(k.Exponent!) } } }); } }
    public string Token(FixedClock clock, string nonce, string subject = "subject-1", string audience = "oaiapp_fixture", string issuer = "https://auth.openai.com", string account = "account-1", int expiry = 3600)
    {
        var h = IdTokenValidator.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"kid\":\"fixture\"}"));
        var p = IdTokenValidator.Encode(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["iss"] = issuer, ["sub"] = subject, ["aud"] = audience, ["exp"] = clock.Now.ToUnixTimeSeconds() + expiry, ["nonce"] = nonce, ["email"] = "fixture@example.invalid", ["https://api.openai.com/auth"] = new { chatgpt_account_id = account, workspace_id = "workspace-1" } }));
        return h + "." + p + "." + IdTokenValidator.Encode(Rsa.SignData(Encoding.ASCII.GetBytes(h + "." + p), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
    public void Dispose() => Rsa.Dispose();
}

[TestClass]
public sealed class OAuthTests
{
    [TestMethod]
    public async Task DynamicRegistrationHasStableHostFreshStateNonceAndPkce()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        var http = new HttpClient(new FakeHttp((r, c) => throw new AssertFailedException("Authorization URL creation must not perform network requests.")));
        var oauth = new OAuthService(http, vault, new(http, clock), clock);
        var first = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query);
        var second = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query);
        Assert.AreEqual("dynamic_agent_client", first["client_id"].ToString()); Assert.AreEqual("Dream Alpha", first["agent_name_hint"].ToString());
        Assert.AreEqual(first["ext_agent_host_id"].ToString(), second["ext_agent_host_id"].ToString()); Assert.AreNotEqual(first["state"].ToString(), second["state"].ToString());
        Assert.AreEqual("S256", first["code_challenge_method"].ToString()); Assert.AreEqual(OAuthService.Callback, first["redirect_uri"].ToString());
        StringAssert.Contains(first["scope"].ToString(), "chatgpt.tokens.use.direct"); Assert.IsNull(await vault.LoadAsync(AiRoutes.Allowance));
    }
    [TestMethod]
    public async Task InvalidStateNeverExchangesCode()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var handler = new FakeHttp((r, c) => throw new AssertFailedException("Tampered state must not access token server.")); var http = new HttpClient(handler);
        var oauth = new OAuthService(http, new(folder.Root, new TestProtection()), new(http, clock), clock);
        await oauth.StartAsync(default);
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => oauth.CompleteAsync("tampered", "code", "client", null, default));
        Assert.AreEqual("oauth_state_invalid", error.Code); Assert.AreEqual(0, handler.Calls);
    }
    [DataTestMethod]
    [DataRow("nonce")]
    [DataRow("audience")]
    [DataRow("issuer")]
    [DataRow("expired")]
    [DataRow("signature")]
    public async Task IdTokenRejectsTamperedSignatureAndOidcClaims(string tamper)
    {
        using var signing = new SigningFixture(); var clock = new FixedClock();
        var http = new HttpClient(new FakeHttp((r, c) => Task.FromResult(FakeHttp.Json(signing.Jwks))));
        var token = signing.Token(clock, tamper == "nonce" ? "wrong" : "nonce", audience: tamper == "audience" ? "wrong" : "oaiapp_fixture", issuer: tamper == "issuer" ? "https://evil.invalid" : "https://auth.openai.com", expiry: tamper == "expired" ? -10 : 3600);
        if (tamper == "signature") { var parts = token.Split('.'); var bytes = IdTokenValidator.Decode(parts[2]); bytes[0] ^= 1; token = parts[0] + "." + parts[1] + "." + IdTokenValidator.Encode(bytes); }
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => new IdTokenValidator(http, clock).ValidateAsync(token, "oaiapp_fixture", "nonce", default));
        Assert.AreEqual("oauth_identity_invalid", error.Code);
    }
    [TestMethod]
    public async Task ValidCallbackPersistsVerifiedIdentityAndCannotReplayCode()
    {
        using var folder = new TestFolder(); using var signing = new SigningFixture(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        string nonce = ""; string? tokenForm = null;
        var handler = new FakeHttp(async (r, ct) =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("jwks.json")) return FakeHttp.Json(signing.Jwks);
            tokenForm = await r.Content!.ReadAsStringAsync(ct);
            return FakeHttp.Json(JsonSerializer.Serialize(new { access_token = "fake-access", refresh_token = "fake-refresh", id_token = signing.Token(clock, nonce), expires_in = 3600, token_type = "Bearer", scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct" }));
        });
        var http = new HttpClient(handler); var oauth = new OAuthService(http, vault, new(http, clock), clock);
        var args = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query); nonce = args["nonce"].ToString();
        var result = await oauth.CompleteAsync(args["state"], "fixture-code", "oaiapp_fixture", null, default);
        Assert.AreEqual("subject-1", result.Subject); Assert.AreEqual("account-1", result.AccountId); Assert.AreEqual("workspace-1", result.WorkspaceId);
        var saved = await vault.LoadAsync(AiRoutes.Allowance); Assert.AreEqual("fake-access", saved!.AccessToken); Assert.IsFalse(saved.AllowanceOnlyConfirmed);
        var form = QueryHelpers.ParseQuery(tokenForm); Assert.AreEqual("oaiapp_fixture", form["client_id"].ToString()); Assert.AreEqual(OAuthService.Callback, form["redirect_uri"].ToString());
        Assert.AreEqual(args["code_challenge"].ToString(), IdTokenValidator.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))));
        await Assert.ThrowsExceptionAsync<AiFailure>(() => oauth.CompleteAsync(args["state"], "fixture-code", "oaiapp_fixture", null, default)); Assert.AreEqual(2, handler.Calls);
        var returning = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query); Assert.AreEqual("oaiapp_fixture", returning["client_id"].ToString()); Assert.IsFalse(returning.ContainsKey("agent_name_hint")); Assert.IsTrue(returning.ContainsKey("id_token_hint"));
    }
    [TestMethod]
    public async Task RotatingRefreshPreservesConcurrentPolicyAndCatalogChanges()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        var p = new CredentialProfile { BillingRoute = AiRoutes.Allowance, AccessToken = "old-access", RefreshToken = "old-refresh", ClientId = "oaiapp_fixture", Subject = "subject-1", ExpiresAt = clock.Now.AddMinutes(-1), Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"] }; await vault.SaveAsync(p);
        var handler = new FakeHttp(async (r, ct) =>
        {
            var form = QueryHelpers.ParseQuery(await r.Content!.ReadAsStringAsync(ct)); Assert.AreEqual("refresh_token", form["grant_type"].ToString()); Assert.AreEqual("old-refresh", form["refresh_token"].ToString()); Assert.IsFalse(form.ContainsKey("scope"));
            await vault.UpdateAsync(AiRoutes.Allowance, p.ProfileId, active => { active.AllowanceOnlyConfirmed = true; active.CatalogOrder = ["x"]; });
            return FakeHttp.Json("{\"access_token\":\"new-access\",\"refresh_token\":\"rotated-refresh\",\"expires_in\":3600}");
        });
        var http = new HttpClient(handler); var oauth = new OAuthService(http, vault, new(http, clock), clock);
        await oauth.AuthorizedProfileAsync(AiRoutes.Allowance, default);
        var saved = (await vault.LoadAsync(AiRoutes.Allowance))!;
        Assert.AreEqual("rotated-refresh", saved.RefreshToken); Assert.AreEqual("new-access", saved.AccessToken); Assert.IsTrue(saved.AllowanceOnlyConfirmed); CollectionAssert.AreEqual(new[] { "x" }, saved.CatalogOrder); Assert.AreEqual(1, handler.Calls);
        await oauth.ConfirmPolicyAsync(false, default); Assert.IsFalse((await vault.LoadAsync(AiRoutes.Allowance))!.AllowanceOnlyConfirmed);
    }
    [TestMethod]
    public async Task FailedRefreshRetainsProtectedCredentialsAndNeverRetries()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        await vault.SaveAsync(new() { BillingRoute = AiRoutes.Allowance, AccessToken = "old", RefreshToken = "refresh", ClientId = "client", ExpiresAt = clock.Now.AddMinutes(-1), Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"] });
        var handler = new FakeHttp((r, c) => Task.FromResult(FakeHttp.Json("{}", HttpStatusCode.BadRequest))); var http = new HttpClient(handler);
        await Assert.ThrowsExceptionAsync<AiFailure>(() => new OAuthService(http, vault, new(http, clock), clock).AuthorizedProfileAsync(AiRoutes.Allowance, default));
        Assert.AreEqual("old", (await vault.LoadAsync(AiRoutes.Allowance))!.AccessToken); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod]
    public async Task UnknownExpiryDoesNotInventExpirationOrRefresh()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        await vault.SaveAsync(new() { BillingRoute = AiRoutes.Allowance, AccessToken = "current", ExpiresAt = null, Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"] });
        var handler = new FakeHttp((r, c) => throw new AssertFailedException("An unknown expiry must not be invented.")); var http = new HttpClient(handler);
        var p = await new OAuthService(http, vault, new(http, clock), clock).AuthorizedProfileAsync(AiRoutes.Allowance, default);
        Assert.AreEqual("current", p.AccessToken); Assert.AreEqual(0, handler.Calls);
    }
    [TestMethod]
    public async Task FailedInitialCodeExchangeRetainsIssuedRegistrationWithoutActivatingConnection()
    {
        using var folder = new TestFolder(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        var handler = new FakeHttp((r, c) => Task.FromResult(FakeHttp.Json("{\"error\":\"invalid_grant\"}", HttpStatusCode.BadRequest))); var http = new HttpClient(handler);
        var oauth = new OAuthService(http, vault, new(http, clock), clock);
        var args = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query);
        await Assert.ThrowsExceptionAsync<AiFailure>(() => oauth.CompleteAsync(args["state"], "one-use-code", "oaiapp_retained", null, default));
        Assert.IsNull(await vault.LoadAsync(AiRoutes.Allowance)); Assert.AreEqual("oaiapp_retained", await vault.RegistrationAsync());
        var retry = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query); Assert.AreEqual("oaiapp_retained", retry["client_id"].ToString()); Assert.IsFalse(retry.ContainsKey("agent_name_hint")); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod]
    public async Task SameSubjectWithChangedSignedAccountCannotReplaceConnection()
    {
        using var folder = new TestFolder(); using var signing = new SigningFixture(); var clock = new FixedClock(); var vault = new CredentialVault(folder.Root, new TestProtection());
        var p = new CredentialProfile { BillingRoute = AiRoutes.Allowance, AccessToken = "old-token", Subject = "subject-1", ClientId = "oaiapp_fixture", AccountId = "account-1", WorkspaceId = "workspace-1", Scopes = ["resource.invoke", "chatgpt.tokens.use.direct"] }; await vault.SaveAsync(p);
        string nonce = "";
        var http = new HttpClient(new FakeHttp((r, c) => Task.FromResult(r.RequestUri!.AbsolutePath.EndsWith("jwks.json") ? FakeHttp.Json(signing.Jwks) : FakeHttp.Json(JsonSerializer.Serialize(new { access_token = "new-token", id_token = signing.Token(clock, nonce, account: "different-account"), scope = "resource.invoke chatgpt.tokens.use.direct", expires_in = 3600 })))));
        var oauth = new OAuthService(http, vault, new(http, clock), clock); var args = QueryHelpers.ParseQuery(new Uri(await oauth.StartAsync(default)).Query); nonce = args["nonce"].ToString();
        var error = await Assert.ThrowsExceptionAsync<AiFailure>(() => oauth.CompleteAsync(args["state"], "code", "oaiapp_fixture", null, default)); Assert.AreEqual("oauth_account_changed", error.Code);
        Assert.AreEqual("old-token", (await vault.LoadAsync(AiRoutes.Allowance))!.AccessToken);
    }
    [TestMethod]
    public async Task WindowsDpapiRoundtripDoesNotPersistPlaintext()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Windows DPAPI test."); return; }
        using var folder = new TestFolder(); var vault = new CredentialVault(folder.Root, new WindowsCredentialProtection());
        var p = new CredentialProfile { BillingRoute = AiRoutes.Api, AccessToken = "fixture-only-secret" }; await vault.SaveAsync(p);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(folder.Root, ".local", "ai-auth", "api.dpapi")); Assert.IsFalse(Encoding.UTF8.GetString(bytes).Contains("fixture-only-secret"));
        Assert.AreEqual("fixture-only-secret", (await vault.LoadAsync(AiRoutes.Api))!.AccessToken); Assert.IsFalse(p.ToString().Contains("fixture-only-secret"));
    }
}
