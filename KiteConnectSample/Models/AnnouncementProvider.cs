#nullable enable
using System.Collections.Generic;

namespace KiteConnectSample.Models
{
    public class AnnouncementProvider
    {
        public string ProviderCode { get; set; } = string.Empty;
        public ICollection<Announcement> Announcements { get; set; } = new List<Announcement>();
    }
}
