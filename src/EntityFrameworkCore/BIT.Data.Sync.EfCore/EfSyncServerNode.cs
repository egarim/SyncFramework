using BIT.Data.Sync.Imp;
using BIT.Data.Sync.Server;
using Microsoft.EntityFrameworkCore;
using System;

namespace BIT.EfCore.Sync
{
    /// <summary>
    /// Creates server nodes that keep everything in a relational database.
    /// </summary>
    public static class EfSyncServerNode
    {
        /// <param name="nodeId">The id of the node</param>
        /// <param name="database">The database for its deltas, for example o => o.UseNpgsql(...). Its tables are created</param>
        /// <param name="coordination">How it checks changes; null to only store and forward deltas</param>
        public static SyncServerNode Create(string nodeId, Action<DbContextOptionsBuilder> database, SyncCoordinatorOptions coordination = null)
        {
            var builder = new DbContextOptionsBuilder<DeltaDbContext>();
            database(builder);
            var options = builder.Options;
            DeltaDbContext NewContext() => new DeltaDbContext(options);
            var store = new EfDeltaStore(NewContext, new EfSequenceService(new YearSequencePrefixStrategy(), NewContext));
            var node = new SyncServerNode(store, null, nodeId);
            if (coordination != null)
                node.Coordinator = new SyncCoordinator(nodeId, store, new EfSyncDocumentStore(NewContext), coordination);
            return node;
        }
    }
}
