using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace KiteConnectSample.Helpers
{
    /// <summary>Capture one current provider master without exposing authentication or modifying SQL.</summary>
    public static class InstrumentMasterCapture
    {
        public static async Task<string> RunAsync(string outputDirectory)
        {
            var token = AppConfig.AccessToken;
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("A fresh local Kite login is required before capturing instruments.");
            var directory = Path.GetFullPath(outputDirectory);
            if (Directory.Exists(directory) && Directory.GetFileSystemEntries(directory).Length != 0)
                throw new IOException("Capture requires a new or empty output directory; existing snapshots are retained.");
            Directory.CreateDirectory(directory);
            var started = DateTimeOffset.UtcNow;
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.kite.trade/instruments");
            request.Headers.Add("X-Kite-Version", "3");
            request.Headers.Authorization = new AuthenticationHeaderValue("token", AppConfig.APIKey + ":" + token);
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Instrument capture returned HTTP {(int)response.StatusCode}; response bodies and credentials are not logged.");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 100 * 1024 * 1024)
                throw new InvalidDataException("Instrument response size is outside the expected bounds.");
            int rows;
            using (var stream = new MemoryStream(bytes))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false, true), true))
                rows = ZerodhaInstrumentsReader.ParseCsv(reader).Count;
            var path = Path.Combine(directory, "instruments.csv");
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            var manifest = new
            {
                producer = "DreamAlpha.MarketData.InstrumentMasterCapture/v1",
                started_at_utc = started,
                captured_at_utc = DateTimeOffset.UtcNow,
                endpoint = "https://api.kite.trade/instruments",
                http_status = (int)response.StatusCode,
                content_type = response.Content.Headers.ContentType?.ToString(),
                last_modified = response.Content.Headers.LastModified,
                source_bytes = bytes.Length,
                source_sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                source_rows = rows,
                requests = 1,
                sql_changed = false
            };
            File.WriteAllText(Path.Combine(directory, "capture-manifest.json"),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Captured and validated {rows:N0} current instruments. SQL is unchanged. Source: {path}");
            return path;
        }
    }
}
