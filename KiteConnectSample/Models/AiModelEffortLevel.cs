#nullable enable
namespace KiteConnectSample.Models
{
    /// <summary>A provider-specific effort supported by one exact account-scoped model.</summary>
    public class AiModelEffortLevel
    {
        public long Id { get; set; }
        public long AiModelId { get; set; }
        public string EffortCode { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public int SortOrder { get; set; }
        public bool IsDefault { get; set; }
        public bool IsCurrent { get; set; } = true;
        public AiModel AiModel { get; set; } = null!;
    }
}
