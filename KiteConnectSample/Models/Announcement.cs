#nullable enable
using System;
using System.Collections.Generic;

namespace KiteConnectSample.Models
{
    public class Announcement
    {
        public long AnnouncementId { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public long? StockSymbolId { get; set; }
        public CompanySymbol? StockSymbol { get; set; }
        public string? Publisher { get; set; }
        public string ProviderCode { get; set; } = string.Empty;
        public AnnouncementProvider Provider { get; set; } = null!;
        public string? ErrorMessage { get; set; }
        public string? Headline { get; set; }
        public string? AnnouncementCategory { get; set; }
        public string? AnnouncementBodyText { get; set; }
        public string? RawPayload { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? AnnouncementLink { get; set; }
        public ICollection<AnnouncementAiSummary> AiSummaries { get; set; } = new List<AnnouncementAiSummary>();
    }
}
