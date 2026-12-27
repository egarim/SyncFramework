using System;

namespace BIT.Data.Sync.Server
{
    /// <summary>One line of the history of a node.</summary>
    public sealed class SyncEvent
    {
        public DateTime Utc { get; set; }

        /// <summary>"late", "clock", "signature", "device", "policy", "purge" or "snapshot".</summary>
        public string Type { get; set; }
        public string Device { get; set; }
        public string Text { get; set; }
    }
}
