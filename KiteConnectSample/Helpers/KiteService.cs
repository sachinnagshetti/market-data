using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using KiteConnect;

namespace KiteConnectSample.Helpers
{
    public class KiteService
    {
        public Kite Kite { get; }
        public Ticker Ticker { get; private set; }

        public KiteService()
        {
            Kite = new Kite(AppConfig.APIKey, Debug: false);
            Kite.SetSessionExpiryHook(OnTokenExpire);
        }

        public Task InitSessionAsync()
        {
            if (!string.IsNullOrWhiteSpace(AppConfig.AccessToken))
            {
                Kite.SetAccessToken(AppConfig.AccessToken);
                return Task.CompletedTask;
            }
            Console.WriteLine("Goto " + Kite.GetLoginURL());
            Console.WriteLine("Enter request token or redirect URL (input hidden): ");
            LoginWithRequestToken(ReadTokenInput());
            return Task.CompletedTask;
        }

        public void LoginWithRequestToken(string input)
        {
            var apiKey = AppConfig.APIKey;
            var secret = AppConfig.Secret;
            var user = Kite.GenerateSession(ExtractRequestToken(input), secret);
            var now = DateTimeOffset.UtcNow;
            KiteAuthStore.Save(new KiteAuthSession
            {
                APIKey = apiKey, Secret = secret, AccessToken = user.AccessToken,
                CreatedAtUtc = now, ExpiresAtUtc = KiteAuthStore.SessionExpiry(now)
            });
            AppConfig.AccessToken = user.AccessToken;
            AppConfig.PublicToken = user.PublicToken;
            Kite.SetAccessToken(user.AccessToken);
        }

        public static string ExtractRequestToken(string input)
        {
            input = input?.Trim();
            if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("A request token is required.");
            if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
            {
                if (uri.Scheme != "http" && uri.Scheme != "https") throw new ArgumentException("Invalid redirect URL.");
                var pairs = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(pair => pair.Split('=', 2)).ToArray();
                var tokens = pairs.Where(p => Uri.UnescapeDataString(p[0]) == "request_token").ToArray();
                if (tokens.Length != 1 || tokens[0].Length != 2) throw new ArgumentException("The redirect must contain one request token.");
                if (pairs.Any(p => p[0] == "status" && (p.Length != 2 || p[1] != "success")))
                    throw new ArgumentException("The redirect did not report a successful login.");
                input = Uri.UnescapeDataString(tokens[0][1]);
            }
            if (!Regex.IsMatch(input, "^[A-Za-z0-9]+$", RegexOptions.CultureInvariant))
                throw new ArgumentException("Invalid request token format.");
            return input;
        }

        public static string ReadTokenInput()
        {
            if (Console.IsInputRedirected) return Console.ReadLine();
            var input = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return input.ToString(); }
                if (key.Key == ConsoleKey.Backspace) { if (input.Length > 0) input.Length--; }
                else if (!char.IsControl(key.KeyChar)) input.Append(key.KeyChar);
            }
        }

        public void InitTicker()
        {
            Ticker = new Ticker(AppConfig.APIKey, AppConfig.AccessToken);

            Ticker.OnTick += OnTick;
            Ticker.OnReconnect += OnReconnect;
            Ticker.OnNoReconnect += OnNoReconnect;
            Ticker.OnError += OnError;
            Ticker.OnClose += OnClose;
            Ticker.OnConnect += OnConnect;
            Ticker.OnOrderUpdate += OnOrderUpdate;

            Ticker.EnableReconnect(Interval: 5, Retries: 50);
            Ticker.Connect();

            Ticker.Subscribe(Tokens: new UInt32[] { 256265 });
            Ticker.SetMode(Tokens: new UInt32[] { 256265 }, Mode: KiteConnect.Constants.MODE_LTP);
        }

        private static void OnTokenExpire()
        {
            Console.WriteLine("Need to login again");
        }

        private static void OnConnect()
        {
            Console.WriteLine("Connected ticker");
        }

        private static void OnClose()
        {
            Console.WriteLine("Closed ticker");
        }

        private static void OnError(string Message)
        {
            Console.WriteLine("Error: " + Message);
        }

        private static void OnNoReconnect()
        {
            Console.WriteLine("Not reconnecting");
        }

        private static void OnReconnect()
        {
            Console.WriteLine("Reconnecting");
        }

        private static void OnTick(Tick TickData)
        {
            Console.WriteLine("Tick " + Utils.JsonSerialize(TickData));
        }

        private static void OnOrderUpdate(Order OrderData)
        {
            Console.WriteLine("OrderUpdate " + Utils.JsonSerialize(OrderData));
        }
    }
}
