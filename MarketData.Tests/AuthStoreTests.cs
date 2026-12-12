using KiteConnectSample;
using KiteConnectSample.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MarketData.Tests;

[TestClass]
public class AuthStoreTests
{
    [DataTestMethod]
    [DataRow("2026-11-29T20:00:00+00:00", "2026-12-01T06:00:00+05:30")]
    [DataRow("2026-11-29T05:00:00+05:30", "2026-11-30T06:00:00+05:30")]
    [DataRow("2026-11-29T18:00:00+05:30", "2026-11-30T06:00:00+05:30")]
    [DataRow("2027-12-31T22:00:00+05:30", "2028-01-01T06:00:00+05:30")]
    public void ExpiryUsesTheNextIndiaCalendarDateRegardlessOfInputOffset(string input, string expected)
    {
        var actual = KiteAuthStore.SessionExpiry(DateTimeOffset.Parse(input));
        Assert.AreEqual(DateTimeOffset.Parse(expected), actual);
        Assert.AreEqual(TimeSpan.FromMinutes(330), actual.Offset);
    }

    [TestMethod]
    public void ExplicitEnvironmentAndRuntimeValuesTakePrecedenceWithoutChangingProcessEnvironment()
    {
        var session = FakeSession();
        var environment = new Dictionary<string, string>
        {
            ["KITE_API_KEY"] = "test-environment-key",
            ["KITE_API_SECRET"] = "test-environment-secret",
            ["KITE_ACCESS_TOKEN"] = "test-environment-token"
        };
        string Read(string name) => environment.GetValueOrDefault(name);
        var now = session.CreatedAtUtc.AddMinutes(1);
        Assert.AreEqual("test-environment-key", AppConfig.ResolveApiKey(Read, session));
        Assert.AreEqual("test-environment-secret", AppConfig.ResolveSecret(Read, session));
        Assert.AreEqual("test-runtime-token", AppConfig.ResolveAccessToken(Read, session, now, "test-runtime-token"));
        Assert.AreEqual("test-environment-token", AppConfig.ResolveAccessToken(Read, session, now));

        environment.Clear();
        Assert.AreEqual(session.APIKey, AppConfig.ResolveApiKey(Read, session));
        Assert.AreEqual(session.Secret, AppConfig.ResolveSecret(Read, session));
        Assert.AreEqual(session.AccessToken, AppConfig.ResolveAccessToken(Read, session, now));
        environment["KITE_ACCESS_TOKEN"] = "  ";
        Assert.AreEqual(session.AccessToken, AppConfig.ResolveAccessToken(Read, session, now, ""));
    }

    [TestMethod]
    public void DifferentEnvironmentApiKeyCannotReuseStoredSecretsOrTokens()
    {
        var session = FakeSession();
        var environment = new Dictionary<string, string> { ["KITE_API_KEY"] = "test-other-app-key" };
        string Read(string name) => environment.GetValueOrDefault(name);
        var now = session.CreatedAtUtc.AddMinutes(1);
        Assert.AreEqual("test-other-app-key", AppConfig.ResolveApiKey(Read, session));
        Assert.ThrowsException<InvalidOperationException>(() => AppConfig.ResolveSecret(Read, session));
        Assert.IsNull(AppConfig.ResolveAccessToken(Read, session, now));

        environment["KITE_API_SECRET"] = "test-other-app-secret";
        environment["KITE_ACCESS_TOKEN"] = "test-other-app-token";
        Assert.AreEqual("test-other-app-secret", AppConfig.ResolveSecret(Read, session));
        Assert.AreEqual("test-other-app-token", AppConfig.ResolveAccessToken(Read, session, now));
        Assert.AreEqual("test-runtime-token", AppConfig.ResolveAccessToken(Read, session, now, "test-runtime-token"));
    }

    [TestMethod]
    public void MatchingEnvironmentApiKeyCanReuseItsStoredCredentials()
    {
        var session = FakeSession();
        string Read(string name) => name == "KITE_API_KEY" ? session.APIKey : null;
        Assert.AreEqual(session.Secret, AppConfig.ResolveSecret(Read, session));
        Assert.AreEqual(session.AccessToken,
            AppConfig.ResolveAccessToken(Read, session, session.CreatedAtUtc.AddMinutes(1)));
    }

    [TestMethod]
    public void ExpiredStoredTokenIsIgnoredButItsKeysRemainAvailable()
    {
        var session = FakeSession();
        string NoEnvironment(string name) => null;
        Assert.IsNull(AppConfig.ResolveAccessToken(NoEnvironment, session, session.ExpiresAtUtc));
        Assert.IsTrue(session.IsExpired(session.ExpiresAtUtc));
        Assert.AreEqual(session.APIKey, AppConfig.ResolveApiKey(NoEnvironment, session));
        Assert.AreEqual(session.Secret, AppConfig.ResolveSecret(NoEnvironment, session));
        Assert.AreEqual("test-explicit-token",
            AppConfig.ResolveAccessToken(_ => "test-explicit-token", session, session.ExpiresAtUtc));
    }

    [TestMethod]
    public void MissingRequiredKeysFailWithEnvironmentNamesAndNoSessionValues()
    {
        var keyError = Assert.ThrowsException<InvalidOperationException>(() =>
            AppConfig.ResolveApiKey(_ => null, null));
        StringAssert.Contains(keyError.Message, "KITE_API_KEY");
        var secretError = Assert.ThrowsException<InvalidOperationException>(() =>
            AppConfig.ResolveSecret(_ => " ", null));
        StringAssert.Contains(secretError.Message, "KITE_API_SECRET");
        Assert.IsNull(AppConfig.ResolveAccessToken(_ => null, null, DateTimeOffset.UtcNow));
    }

    [TestMethod]
    public void SessionDiagnosticStringNeverIncludesCredentials()
    {
        var session = FakeSession();
        string diagnostic = session.ToString();
        Assert.IsFalse(diagnostic.Contains(session.APIKey, StringComparison.Ordinal));
        Assert.IsFalse(diagnostic.Contains(session.Secret, StringComparison.Ordinal));
        Assert.IsFalse(diagnostic.Contains(session.AccessToken, StringComparison.Ordinal));
        StringAssert.Contains(diagnostic, "[redacted]");
    }

    [TestMethod]
    public void DpapiRoundTripUsesOnlyTheInjectedTemporaryPath()
    {
        RequireWindows();
        using var directory = new AuthDirectory();
        var session = FakeSession();
        KiteAuthStore.Save(session, directory.FilePath);
        Assert.AreEqual(session, KiteAuthStore.Load(directory.FilePath));
        string ciphertext = File.ReadAllText(directory.FilePath);
        Assert.IsFalse(ciphertext.Contains(session.APIKey, StringComparison.Ordinal));
        Assert.IsFalse(ciphertext.Contains(session.Secret, StringComparison.Ordinal));
        Assert.IsFalse(ciphertext.Contains(session.AccessToken, StringComparison.Ordinal));
        Assert.IsTrue(Convert.FromBase64String(ciphertext).Length > 0);
        Assert.AreEqual(1, Directory.GetFiles(directory.DirectoryPath).Length);
    }

    [TestMethod]
    public void LoadAcceptsTheExistingVersionOneDpapiWireFormatIncludingExpiredKeys()
    {
        RequireWindows();
        using var directory = new AuthDirectory();
        var session = FakeSession();
        WriteWireFormat(session, directory.FilePath);
        var loaded = KiteAuthStore.Load(directory.FilePath);
        Assert.AreEqual(session, loaded);
        Assert.IsTrue(loaded!.IsExpired(session.ExpiresAtUtc.AddDays(1)));
        Assert.AreEqual(session.APIKey, AppConfig.ResolveApiKey(_ => null, loaded));
        Assert.AreEqual(session.Secret, AppConfig.ResolveSecret(_ => null, loaded));
    }

    [TestMethod]
    public void MissingCorruptAndUnsupportedSessionsReturnNoCredentials()
    {
        RequireWindows();
        using var directory = new AuthDirectory();
        Assert.IsNull(KiteAuthStore.Load(directory.FilePath));
        File.WriteAllText(directory.FilePath, "not-base64!");
        Assert.IsNull(KiteAuthStore.Load(directory.FilePath));
        File.WriteAllText(directory.FilePath, Convert.ToBase64String(new byte[] { 1, 2, 3 }));
        Assert.IsNull(KiteAuthStore.Load(directory.FilePath));
        WriteWireFormat(FakeSession() with { SchemaVersion = 2 }, directory.FilePath);
        Assert.IsNull(KiteAuthStore.Load(directory.FilePath));
        WriteWireFormat(FakeSession() with { Secret = "" }, directory.FilePath);
        Assert.IsNull(KiteAuthStore.Load(directory.FilePath));
    }

    [TestMethod]
    public void InvalidSaveLeavesAnExistingEncryptedSessionUnchanged()
    {
        RequireWindows();
        using var directory = new AuthDirectory();
        var session = FakeSession();
        KiteAuthStore.Save(session, directory.FilePath);
        byte[] original = File.ReadAllBytes(directory.FilePath);
        Assert.ThrowsException<ArgumentException>(() =>
            KiteAuthStore.Save(session with { AccessToken = "" }, directory.FilePath));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(directory.FilePath));
        Assert.AreEqual(session, KiteAuthStore.Load(directory.FilePath));
    }

    private static KiteAuthSession FakeSession() => new()
    {
        APIKey = "test-store-api-key", Secret = "test-store-api-secret", AccessToken = "test-store-access-token",
        CreatedAtUtc = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero),
        ExpiresAtUtc = new DateTimeOffset(2026, 11, 30, 0, 30, 0, TimeSpan.Zero)
    };

    private static void WriteWireFormat(KiteAuthSession session, string path)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(session);
        try
        {
            byte[] ciphertext = ProtectedData.Protect(plaintext,
                Encoding.UTF8.GetBytes("DreamAlpha.MarketData.KiteAuth.v1"), DataProtectionScope.CurrentUser);
            File.WriteAllText(path, Convert.ToBase64String(ciphertext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Inconclusive("Current-user DPAPI integration requires Windows.");
    }

    private sealed class AuthDirectory : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "DreamAlphaAuthTests", Guid.NewGuid().ToString("N"));
        public string FilePath => Path.Combine(DirectoryPath, "kite-auth.dat");
        public AuthDirectory() => Directory.CreateDirectory(DirectoryPath);
        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }
}
