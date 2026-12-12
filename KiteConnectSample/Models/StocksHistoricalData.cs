using System;
using System.ComponentModel.DataAnnotations.Schema;

namespace KiteConnectSample.Models
{
    /// <summary>A completed daily candle. TimeStamp is its exchange-local trading date.</summary>
    public class StocksHistoricalData
    {
        public int Id { get; set; }
        public int InstrumentId { get; set; }
        public KiteInstrument Instrument { get; set; } = null!;
        public string Interval { get; set; } = "day";
        public DateTime TimeStamp { get; set; }
        public decimal Open { get; set; }
        public decimal High { get; set; }
        public decimal Low { get; set; }
        public decimal Close { get; set; }
        public ulong Volume { get; set; }
        public ulong? OI { get; set; }
        public DateTime createdDateTime { get; set; } = DateTime.UtcNow;

        // Compatibility fields for existing strategy projections and workbook labels.
        [NotMapped]
        public string StockName { get; set; } = string.Empty;
        [NotMapped]
        public string InstrumentationKey { get; set; } = string.Empty;
        [NotMapped]
        public bool isDayInterval { get; set; } = true;
    }
}