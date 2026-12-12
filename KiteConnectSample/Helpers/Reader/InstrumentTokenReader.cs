using System;
using System.Collections.Generic;
using System.Linq;
using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers.Reader
{
    public static class InstrumentTokenReader
    {
        public static string GetSymbolName(string instrumentToken)
        {
            if (!long.TryParse(instrumentToken, out var tokenValue))
                throw new ArgumentException("A numeric provider token is required.", nameof(instrumentToken));
            using var context = new AppDbContext();
            return ResolveProviderToken(context, tokenValue).TradingSymbol;
        }

        public static KiteInstrument ResolveProviderToken(AppDbContext context, long token)
        {
            var matches = context.KiteInstruments.AsNoTracking()
                .Where(i => i.IsActive && i.InstrumentToken == token).Take(2).ToList();
            return RequireSingle(matches, $"provider token {token}");
        }

        public static KiteInstrument ResolveSymbol(AppDbContext context, string symbol, string exchange = null, bool activeOnly = false)
        {
            if (string.IsNullOrWhiteSpace(symbol)) throw new ArgumentException("A trading symbol is required.", nameof(symbol));
            symbol = symbol.Trim().ToUpperInvariant();
            if (symbol.Contains(':'))
            {
                var parts = symbol.Split(':');
                if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                    throw new ArgumentException("Use EXCHANGE:SYMBOL for a qualified instrument.", nameof(symbol));
                if (exchange != null && !string.Equals(exchange.Trim(), parts[0], StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("The qualified symbol and exchange argument disagree.", nameof(exchange));
                exchange = parts[0];
                symbol = parts[1];
            }
            var query = context.KiteInstruments.AsNoTracking().Where(i => i.TradingSymbol == symbol);
            if (!string.IsNullOrWhiteSpace(exchange))
            {
                exchange = exchange.Trim().ToUpperInvariant();
                query = query.Where(i => i.Exchange == exchange);
            }
            if (activeOnly) query = query.Where(i => i.IsActive);
            return RequireSingle(query.Take(2).ToList(), symbol);
        }

        /// <summary>Resolves old workbook references without treating provider tokens as durable identities.</summary>
        public static KiteInstrument ResolveWorkbookInstrument(AppDbContext context, string symbol, string token, int? instrumentId = null)
        {
            return ResolveWorkbookInstrument(context.KiteInstruments.AsNoTracking().ToList(), symbol, token, instrumentId);
        }

        public static KiteInstrument ResolveWorkbookInstrument(IReadOnlyCollection<KiteInstrument> instruments, string symbol, string token, int? instrumentId = null)
        {
            if (instrumentId.HasValue)
            {
                var match = RequireSingle(instruments.Where(i => i.Id == instrumentId.Value).Take(2).ToList(), $"instrument ID {instrumentId.Value}");
                if (!string.Equals(match.TradingSymbol, symbol?.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Workbook instrument ID and symbol disagree; review the workbook identity.");
                return match;
            }
            if (!long.TryParse(token, out var tokenValue))
                throw new InvalidOperationException("Legacy workbook requires a valid symbol and numeric provider token.");
            var matches = instruments.Where(i => string.Equals(i.TradingSymbol, symbol?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                i.InstrumentToken == tokenValue).Take(2).ToList();
            return RequireSingle(matches, $"legacy workbook symbol {symbol} and token {token}");
        }

        public static KiteInstrument RequireSingle(IReadOnlyCollection<KiteInstrument> matches, string description)
        {
            if (matches.Count == 0) throw new InvalidOperationException($"No instrument found for {description}.");
            if (matches.Count > 1) throw new InvalidOperationException($"Ambiguous instrument {description}; specify its exchange or stable instrument ID.");
            return matches.Single();
        }
    }
}
