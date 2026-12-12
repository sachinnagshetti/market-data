using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using CsvHelper;
using KiteConnectSample.Models;
using Microsoft.EntityFrameworkCore;

namespace KiteConnectSample.Helpers
{
    public static class ZerodhaInstrumentsReader
    {
        private static readonly string[] RequiredHeaders =
        {
            "instrument_token", "exchange_token", "tradingsymbol", "name", "last_price", "expiry",
            "strike", "tick_size", "lot_size", "instrument_type", "segment", "exchange"
        };

        /// <summary>Imports a validated CSV. Missing instruments are retained unless this is explicitly a complete master snapshot.</summary>
        public static void ReadAndInsertFromCsv(string filePath = null, bool completeSnapshot = false)
        {
            filePath ??= Environment.GetEnvironmentVariable("MARKETDATA_INSTRUMENTS_CSV");
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Supply an instrument CSV path or set MARKETDATA_INSTRUMENTS_CSV.");

            using var reader = File.OpenText(filePath);
            var instruments = ParseCsv(reader); // Validate the complete file before opening a write transaction.
            using var context = new AppDbContext();
            var result = Synchronize(context, instruments, completeSnapshot);
            Console.WriteLine($"Instrument snapshot saved: {result.Inserted} inserted, {result.Updated} updated, {result.Inactivated} inactivated. No instruments deleted.");
        }

        public static IReadOnlyList<KiteInstrument> ParseCsv(TextReader reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            using var csv = new CsvReader(reader, CultureInfo.InvariantCulture, leaveOpen: true);
            if (!csv.Read()) throw new InvalidDataException("The instrument CSV is empty.");
            csv.ReadHeader();
            var header = csv.HeaderRecord ?? Array.Empty<string>();
            if (header.Distinct(StringComparer.Ordinal).Count() != header.Length || RequiredHeaders.Except(header).Any())
                throw new InvalidDataException("The CSV must contain each required Kite instrument header exactly once.");

            var instruments = new List<KiteInstrument>();
            while (csv.Read())
            {
                try
                {
                    string Field(string name) => csv.GetField(name)?.Trim() ?? "";
                    decimal Decimal(string name) => string.IsNullOrEmpty(Field(name)) ? 0m : decimal.Parse(Field(name), NumberStyles.Float, CultureInfo.InvariantCulture);
                    instruments.Add(new KiteInstrument
                    {
                        InstrumentToken = long.Parse(Field("instrument_token"), NumberStyles.None, CultureInfo.InvariantCulture),
                        ExchangeToken = int.Parse(Field("exchange_token"), NumberStyles.None, CultureInfo.InvariantCulture),
                        TradingSymbol = Field("tradingsymbol").ToUpperInvariant(),
                        Name = Field("name"),
                        LastPrice = Decimal("last_price"),
                        Expiry = string.IsNullOrEmpty(Field("expiry")) ? null : DateTime.ParseExact(Field("expiry"), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        Strike = Decimal("strike"),
                        TickSize = Decimal("tick_size"),
                        LotSize = int.Parse(Field("lot_size"), NumberStyles.None, CultureInfo.InvariantCulture),
                        InstrumentType = Field("instrument_type").ToUpperInvariant(),
                        Segment = Field("segment").ToUpperInvariant(),
                        Exchange = Field("exchange").ToUpperInvariant(),
                        IsActive = true
                    });
                }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is CsvHelperException)
                {
                    throw new InvalidDataException($"Invalid instrument CSV row {csv.Parser.Row}; nothing has been imported.", ex);
                }
            }
            ValidateSnapshot(instruments);
            return instruments;
        }

        public static void ValidateSnapshot(IReadOnlyCollection<KiteInstrument> instruments)
        {
            ArgumentNullException.ThrowIfNull(instruments);
            if (instruments.Count == 0) throw new InvalidDataException("An empty instrument snapshot cannot be imported.");
            foreach (var instrument in instruments)
            {
                if (instrument.InstrumentToken <= 0 || instrument.ExchangeToken < 0 || instrument.LotSize < 0 ||
                    instrument.LastPrice < 0 || instrument.Strike < 0 || instrument.TickSize < 0)
                    throw new InvalidDataException("Instrument tokens and numeric metadata must be valid non-negative values.");
                CheckText(instrument.Exchange, 16, true, "exchange");
                CheckText(instrument.TradingSymbol, 128, true, "tradingsymbol");
                CheckText(instrument.Name, 256, false, "name");
                CheckText(instrument.InstrumentType, 32, true, "instrument_type");
                CheckText(instrument.Segment, 32, true, "segment");
                foreach (var price in new[] { instrument.LastPrice, instrument.Strike, instrument.TickSize })
                    if (price > 9999999999999.999999m || decimal.Round(price, 6) != price)
                        throw new InvalidDataException("Instrument prices must fit decimal(19,6) without rounding.");
            }
            if (instruments.GroupBy(Key, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw new InvalidDataException("The snapshot contains duplicate exchange/symbol identities.");
            if (instruments.GroupBy(i => i.InstrumentToken).Any(g => g.Count() > 1))
                throw new InvalidDataException("The snapshot assigns one provider token to multiple instruments.");
        }

        public static InstrumentSyncResult Synchronize(AppDbContext context, IReadOnlyCollection<KiteInstrument> instruments, bool completeSnapshot = false, bool retireMissingIdentities = false)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (retireMissingIdentities && !completeSnapshot)
                throw new ArgumentException("Retiring missing identities requires an explicitly complete instrument snapshot.", nameof(retireMissingIdentities));
            ValidateSnapshot(instruments);
            using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
            var existing = context.KiteInstruments.ToList();
            var byIdentity = existing.ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
            var incomingByIdentity = instruments.ToDictionary(Key, StringComparer.OrdinalIgnoreCase);

            int retiredMissingIdentities = 0;
            if (retireMissingIdentities)
            {
                // This opt-in operation is justified only by the validated complete source set.
                // It preserves historical identities and their candle foreign keys. Saving here
                // releases absent identities' active-token assignments inside the SAME transaction.
                foreach (var current in existing)
                    if (current.IsActive && !incomingByIdentity.ContainsKey(Key(current)))
                    {
                        current.IsActive = false;
                        retiredMissingIdentities++;
                    }
                context.SaveChanges();
            }
            var activeByToken = existing.Where(e => e.IsActive).ToDictionary(e => e.InstrumentToken);

            // Never silently assign an active instrument's token to another identity.
            foreach (var incoming in instruments)
            {
                if (activeByToken.TryGetValue(incoming.InstrumentToken, out var conflicting) &&
                    !StringComparer.OrdinalIgnoreCase.Equals(Key(conflicting), Key(incoming)))
                    throw new InvalidDataException($"Provider token {incoming.InstrumentToken} is still assigned to another active identity. Resolve or inactivate it explicitly first.");
            }

            int inactivated = retiredMissingIdentities;
            foreach (var current in existing)
            {
                if (!incomingByIdentity.TryGetValue(Key(current), out var incoming))
                {
                    if (completeSnapshot && current.IsActive)
                    {
                        current.IsActive = false;
                        inactivated++;
                    }
                }
                else if (current.IsActive && current.InstrumentToken != incoming.InstrumentToken)
                {
                    // Only changed token assignments need a staged deactivation; unchanged metadata does not.
                    current.IsActive = false;
                }
            }
            context.SaveChanges();

            int inserted = 0, updated = 0;
            foreach (var incoming in instruments)
            {
                if (!byIdentity.TryGetValue(Key(incoming), out var current))
                {
                    current = new KiteInstrument();
                    context.KiteInstruments.Add(current);
                    inserted++;
                }
                else updated++;

                current.InstrumentToken = incoming.InstrumentToken;
                current.ExchangeToken = incoming.ExchangeToken;
                current.TradingSymbol = incoming.TradingSymbol.Trim().ToUpperInvariant();
                current.Name = incoming.Name ?? "";
                current.LastPrice = incoming.LastPrice;
                current.Expiry = incoming.Expiry;
                current.Strike = incoming.Strike;
                current.TickSize = incoming.TickSize;
                current.LotSize = incoming.LotSize;
                current.InstrumentType = incoming.InstrumentType;
                current.Segment = incoming.Segment;
                current.Exchange = incoming.Exchange.Trim().ToUpperInvariant();
                current.IsActive = true;
            }
            context.SaveChanges();
            transaction.Commit();
            return new InstrumentSyncResult(inserted, updated, inactivated, retiredMissingIdentities);
        }

        private static string Key(KiteInstrument instrument) => $"{instrument.Exchange?.Trim()}\0{instrument.TradingSymbol?.Trim()}";

        private static void CheckText(string value, int limit, bool required, string field)
        {
            if ((required && string.IsNullOrWhiteSpace(value)) || (value?.Length ?? 0) > limit)
                throw new InvalidDataException($"Invalid or overlong instrument field: {field}.");
        }
    }

    public sealed record InstrumentSyncResult(int Inserted, int Updated, int Inactivated, int RetiredMissingIdentities = 0);
}
