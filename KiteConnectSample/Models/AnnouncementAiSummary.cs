#nullable enable
using System;

namespace KiteConnectSample.Models
{
    public class AnnouncementAiSummary
    {
        public long AnalysisId { get; set; }
        public long AnnouncementId { get; set; }
        public Announcement Announcement { get; set; } = null!;
        public string? AiSummary { get; set; }
        public string? ImpactDirection { get; set; }
        public string? ImpactLevel { get; set; }
        public string? AnalysisJson { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public string? ErrorMessage { get; set; }
        public string Status { get; set; } = "pending";
    }
}
