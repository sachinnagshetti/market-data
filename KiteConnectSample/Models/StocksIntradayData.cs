using System;

namespace KiteConnectSample.Models
{
    /// <summary>An intraday OHLCV candle; timestamps identify instants, not local wall times.</summary>
    public class StocksIntradayData
    {
        public long Id { get; set; }
        public int InstrumentId { get; set; }
        public KiteInstrument Instrument { get; set; } = null!;
        public string Interval { get; set; } = string.Empty;
        public DateTimeOffset TimeStamp { get; set; }
        public decimal Open { get; set; }
        public decimal High { get; set; }
        public decimal Low { get; set; }
        public decimal Close { get; set; }
        public ulong Volume { get; set; }
        public ulong? OI { get; set; }
        public DateTime createdDateTime { get; set; } = DateTime.UtcNow;
    }
}