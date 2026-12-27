using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>Makes the snapshots of one node. BIT.Data.Sync.EfCore.Sqlite has SqliteSnapshotBuilder.</summary>
    public interface ISyncSnapshotBuilder
    {
        /// <summary>Publishes a snapshot with the newest deltas, or returns the last one when there are none.</summary>
        Task<SyncSnapshotInfo> BuildAsync(bool rebuild = false, CancellationToken cancellationToken = default);
    }
}
