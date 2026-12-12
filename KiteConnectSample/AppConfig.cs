using System;
using KiteConnectSample.Helpers;
using Microsoft.Data.SqlClient;

namespace KiteConnectSample
{
    public static class AppConfig
    {
        private static string runtimeAccessToken;

        public static string APIKey => ResolveApiKey(Environment.GetEnvironmentVariable, KiteAuthStore.Load());
        public static string Secret => ResolveSecret(Environment.GetEnvironmentVariable, KiteAuthStore.Load());
        public static string AccessToken
        {
            get => ResolveAccessToken(Environment.GetEnvironmentVariable, KiteAuthStore.Load(),
                DateTimeOffset.UtcNow, runtimeAccessToken);
            set => runtimeAccessToken = value;
        }
        public static string PublicToken { get; set; }
        public static string ConnectionString
        {
            get
            {
                var value = Environment.GetEnvironmentVariable("MARKETDATA_CONNECTION_STRING")
                    ?? @"Server=.\SQLEXPRESS;Database=MarketData;Integrated Security=True;TrustServerCertificate=True;Connect Timeout=5;";
                var builder = new SqlConnectionStringBuilder(value);
                if (!string.Equals(builder.InitialCatalog, "MarketData", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The application connection must explicitly target MarketData.");
                return builder.ConnectionString;
            }
        }
        // These pure resolution helpers let callers test precedence without changing process environment.
        public static string ResolveApiKey(Func<string, string> environment, KiteAuthSession session) =>
            RequiredValue("KITE_API_KEY", FirstValue(environment("KITE_API_KEY"), session?.APIKey));

        public static string ResolveSecret(Func<string, string> environment, KiteAuthSession session) =>
            RequiredValue("KITE_API_SECRET", FirstValue(environment("KITE_API_SECRET"),
                StoredKeyMatchesEnvironment(environment, session) ? session?.Secret : null));

        public static string ResolveAccessToken(Func<string, string> environment, KiteAuthSession session,
            DateTimeOffset now, string runtimeOverride = null) => FirstValue(runtimeOverride,
                environment("KITE_ACCESS_TOKEN"), session != null && StoredKeyMatchesEnvironment(environment, session)
                    && !session.IsExpired(now) ? session.AccessToken : null);

        private static bool StoredKeyMatchesEnvironment(Func<string, string> environment, KiteAuthSession session)
        {
            string explicitKey = environment("KITE_API_KEY");
            return string.IsNullOrWhiteSpace(explicitKey)
                || session != null && string.Equals(explicitKey, session.APIKey, StringComparison.Ordinal);
        }

        private static string FirstValue(params string[] values)
        {
            foreach (string value in values)
                if (!string.IsNullOrWhiteSpace(value)) return value;
            return null;
        }

        private static string RequiredValue(string variable, string value) => value
            ?? throw new InvalidOperationException($"Set {variable} or save a Kite login session first.");
    }
}
