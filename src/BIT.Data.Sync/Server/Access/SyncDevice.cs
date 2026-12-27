using System.Collections.Generic;

namespace BIT.Data.Sync.Server
{
    /// <summary>
    /// A device that the server knows, and what it may do.
    /// </summary>
    public sealed class SyncDevice
    {
        /// <summary>The identity that the device writes into its deltas.</summary>
        public string Identity { get; set; }

        /// <summary>The server nodes it may push to and fetch from; "*" for every node. None by default.</summary>
        public ICollection<string> Nodes { get; set; } = new List<string>();

        /// <summary>Groups such as "Phones", to give several devices the same permissions.</summary>
        public ICollection<string> Groups { get; set; } = new List<string>();

        /// <summary>True for a device that may register new nodes.</summary>
        public bool IsAdministrator { get; set; }
    }
}
