using System;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.AspNetCore
{
    public sealed class SyncConsoleOptions
    {
        /// <summary>
        /// True to let everybody in who can reach the server. By default the console needs RequireAuthorization, and without it answers only
        /// during development, on the computer that it runs on.
        /// </summary>
        public bool AllowEverybody { get; set; }

        /// <summary>
        /// True to answer browsers on this computer also outside of development. Not for a server behind a proxy on the same computer,
        /// because everybody who comes through it looks local.
        /// </summary>
        public bool AllowThisComputer { get; set; }

        /// <summary>Adds a node with this id, for hosts that can; null to not offer it.</summary>
        public Func<string, CancellationToken, Task> AddNode { get; set; }
    }
}
