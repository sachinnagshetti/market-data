#nullable enable
using System.Collections.Generic;

namespace KiteConnectSample.Models
{
    public class CompanySymbol
    {
        public long Id { get; set; }
        public string Symbol { get; set; } = string.Empty;
        public ICollection<Announcement> Announcements { get; set; } = new List<Announcement>();
    }
}
