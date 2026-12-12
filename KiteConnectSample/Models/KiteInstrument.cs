using System;

namespace KiteConnectSample.Models
{
    public class KiteInstrument
    {
        public int Id { get; set; }
        public long InstrumentToken { get; set; }
        public int ExchangeToken { get; set; }
        public string TradingSymbol { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public decimal LastPrice { get; set; }
        public DateTime? Expiry { get; set; }
        public decimal Strike { get; set; }
        public decimal TickSize { get; set; }
        public int LotSize { get; set; }
        public string InstrumentType { get; set; } = string.Empty;
        public string Segment { get; set; } = string.Empty;
        public string Exchange { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
    }
}