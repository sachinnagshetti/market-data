#nullable enable
using System;
using System.Collections.Generic;

namespace KiteConnectSample.Models
{
    /// <summary>A model discovered for one account and funding route. Credentials live in a protected profile, never here.</summary>
    public class AiModel
    {
        public long Id { get; set; }
        public string Provider { get; set; } = "OpenAI";
        public string ModelName { get; set; } = "";
        public string? ModelVersion { get; set; }
        public string ModelId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid CredentialProfileId { get; set; }
        public string BillingRoute { get; set; } = "chatgpt_allowance";
        public string RawMetadataJson { get; set; } = "{}";
        public bool IsCurrent { get; set; } = true;
        public DateTimeOffset LastSeenAtUtc { get; set; }
        public ICollection<AiModelEffortLevel> EffortLevels { get; set; } = new List<AiModelEffortLevel>();
    }
}
