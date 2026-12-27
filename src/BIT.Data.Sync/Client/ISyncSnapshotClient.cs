using BIT.Data.Sync.Server;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Client
{
    public class SnapshotOperationResponse : SyncServerResponseBase
    {
        /// <summary>The newest snapshot; null when the node has none.</summary>
        public SyncSnapshotInfo Snapshot { get; set; }
    }

    /// <summary>
    /// A sync client that can get snapshots.
    /// </summary>
    public interface ISyncSnapshotClient
    {
        Task<SnapshotOperationResponse> GetSnapshotAsync(string identity, CancellationToken cancellationToken);

        /// <summary>
        /// Writes the file of a snapshot, from a position on, so a download that broke off can go on.
        /// </summary>
        Task DownloadSnapshotAsync(string identity, string snapshotId, long from, Stream destination, CancellationToken cancellationToken);
    }
}
