using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KiteConnectSample.Helpers
{
    public sealed record KiteAuthSession
    {
        public int SchemaVersion { get; init; } = 1;
        public string APIKey { get; init; } = string.Empty;
        public string Secret { get; init; } = string.Empty;
        public string AccessToken { get; init; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset ExpiresAtUtc { get; init; }

        public bool IsExpired(DateTimeOffset now) => ExpiresAtUtc <= now;

        // Record-generated ToString would otherwise expose every credential.
        public override string ToString() => $"KiteAuthSession {{ SchemaVersion = {SchemaVersion}, CreatedAtUtc = {CreatedAtUtc:O}, ExpiresAtUtc = {ExpiresAtUtc:O}, Credentials = [redacted] }}";
    }

    /// <summary>A Windows-current-user DPAPI store, separate from source code and the market database.</summary>
    public static class KiteAuthStore
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DreamAlpha.MarketData.KiteAuth.v1");
        private static readonly TimeSpan IndiaOffset = TimeSpan.FromMinutes(330);
        private const long MaximumFileBytes = 64 * 1024;

        public static string DefaultPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DreamAlpha", "MarketData", "kite-auth.dat");

        /// <summary>Returns null for a missing, corrupt, inaccessible, or incompatible session. Expired sessions retain their keys.</summary>
        public static KiteAuthSession Load(string path = null)
        {
            byte[] plaintext = null;
            try
            {
                string file = path ?? DefaultPath;
                if (!File.Exists(file) || new FileInfo(file).Length > MaximumFileBytes)
                    return null;
                byte[] encrypted = Convert.FromBase64String(File.ReadAllText(file));
                plaintext = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                var session = JsonSerializer.Deserialize<KiteAuthSession>(plaintext);
                return IsValid(session) ? session : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or CryptographicException or FormatException or JsonException or NotSupportedException
                or ArgumentException)
            {
                // The caller receives an ordinary missing-session result; no decrypted values enter an error.
                return null;
            }
            finally
            {
                if (plaintext != null) CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        public static void Save(KiteAuthSession session, string path = null)
        {
            if (!IsValid(session))
                throw new ArgumentException("A complete version-1 Kite session with a valid creation and expiry time is required.", nameof(session));
            byte[] plaintext = null;
            string temporaryFile = null;
            try
            {
                string file = Path.GetFullPath(path ?? DefaultPath);
                string directory = Path.GetDirectoryName(file)!;
                Directory.CreateDirectory(directory);
                plaintext = JsonSerializer.SerializeToUtf8Bytes(session with
                {
                    CreatedAtUtc = session.CreatedAtUtc.ToUniversalTime(),
                    ExpiresAtUtc = session.ExpiresAtUtc.ToUniversalTime()
                });
                byte[] encrypted = ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);
                byte[] encoded = Encoding.UTF8.GetBytes(Convert.ToBase64String(encrypted));
                temporaryFile = Path.Combine(directory, Path.GetFileName(file) + "." + Guid.NewGuid().ToString("N") + ".tmp");
                using (var output = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    output.Write(encoded);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporaryFile, file, overwrite: true);
                temporaryFile = null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or CryptographicException or NotSupportedException or ArgumentException)
            {
                throw new InvalidOperationException("The encrypted Kite session could not be saved.");
            }
            finally
            {
                if (plaintext != null) CryptographicOperations.ZeroMemory(plaintext);
                if (temporaryFile != null)
                {
                    try { File.Delete(temporaryFile); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        /// <summary>Next calendar day at 06:00 IST, independent of the host's timezone.</summary>
        public static DateTimeOffset SessionExpiry(DateTimeOffset now)
        {
            DateTime nextDate = now.ToOffset(IndiaOffset).Date.AddDays(1);
            return new DateTimeOffset(nextDate.AddHours(6), IndiaOffset);
        }

        private static bool IsValid(KiteAuthSession session) => session != null
            && session.SchemaVersion == 1
            && !string.IsNullOrWhiteSpace(session.APIKey)
            && !string.IsNullOrWhiteSpace(session.Secret)
            && !string.IsNullOrWhiteSpace(session.AccessToken)
            && session.CreatedAtUtc != default
            && session.ExpiresAtUtc > session.CreatedAtUtc;
    }
}
