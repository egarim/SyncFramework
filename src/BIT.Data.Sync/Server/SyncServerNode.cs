
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BIT.Data.Sync.EventArgs;

namespace BIT.Data.Sync.Server
{

    public class SyncServerNode : IServerSyncEndpoint, ISyncServerNodeWithEvents, IGuardedSyncEndpoint, ICoordinatedSyncEndpoint, ISnapshotSyncEndpoint
    {
        IDeltaStore deltaStore;
        IDeltaProcessor deltaProcessor;
        public SyncServerNode(IDeltaStore deltaStore, IDeltaProcessor deltaProcessor,string ServerNodeId)
        {
            this.deltaStore = deltaStore;
            IDeltaStoreWithEvents deltaStoreWithEvents = deltaStore as IDeltaStoreWithEvents;
            if (deltaStoreWithEvents != null)
            {
                deltaStoreWithEvents.SavingDelta += (sender, e) => NodeSavingDelta?.Invoke(sender,new NodeSavingDeltaEventArgs(this,e));
                deltaStoreWithEvents.SavedDelta += (sender, e) => NodeSavedDelta?.Invoke(sender, new NodeSavedDeltaEventArgs(this, e));
            }      
            this.deltaProcessor = deltaProcessor;
            IDeltaProcessorWithEvents deltaProcessorWithEvents = deltaProcessor as IDeltaProcessorWithEvents;
            if (deltaProcessorWithEvents != null)
            {
                deltaProcessorWithEvents.ProcessingDelta += (sender, e) => NodeProcessingDelta?.Invoke(sender, new NodeProcessingDeltaEventArgs(this, e));
                deltaProcessorWithEvents.ProcessedDelta += (sender, e) => NodeProcessedDelta?.Invoke(sender, new NodeProcessedDeltaEventArgs(this,e));
            }
            this.NodeId = ServerNodeId;
        }

        public string NodeId { get; set; }

        public IDeltaStore DeltaStore => deltaStore;

        /// <summary>
        /// What looks into each pushed delta before it is saved, such as <see cref="TableWriteRules"/> and <see cref="RowChangesOnlyGuard"/>.
        /// Add them before the server starts. None by default.
        /// </summary>
        public IList<IDeltaGuard> Guards { get; } = new List<IDeltaGuard>();

        /// <summary>
        /// Gets or sets what checks the changes for conflicts and knows the devices; null to only store and forward deltas.
        /// </summary>
        public SyncCoordinator Coordinator
        {
            get => coordinator;
            set
            {
                coordinator = value;
                if (value != null)
                    value.SnapshotStore = () => Snapshots;
            }
        }
        private SyncCoordinator coordinator;

        /// <summary>
        /// Gets or sets where the snapshots of this node are; null for none.
        /// </summary>
        public ISyncSnapshotStore Snapshots { get; set; }

        /// <summary>
        /// Gets or sets what makes the snapshots; null when something else does.
        /// </summary>
        public ISyncSnapshotBuilder SnapshotBuilder { get; set; }

        /// <summary>
        /// Gets or sets what gets the deltas before the retention policy removes them; null to only remove them.
        /// </summary>
        public Func<IReadOnlyList<IDelta>, CancellationToken, Task> PurgeArchive { get; set; }

        public event EventHandler<NodeSavingDeltaEventArgs> NodeSavingDelta;
        public event EventHandler<NodeSavedDeltaEventArgs> NodeSavedDelta;
        public event EventHandler<NodeProcessingDeltaEventArgs> NodeProcessingDelta;
        public event EventHandler<NodeProcessedDeltaEventArgs> NodeProcessedDelta;

        public Task<IDelta> GetDeltaAsync(string deltaId, CancellationToken cancellationToken)
        {
           return this.deltaStore?.GetDeltaAsync(deltaId, cancellationToken);
        }

        public virtual Task<IEnumerable<IDelta>> GetDeltasAsync(string startIndex, CancellationToken cancellationToken)
        {
            return this.deltaStore?.GetDeltasAsync(startIndex ?? "", cancellationToken);
        }

        public virtual Task<IEnumerable<IDelta>> GetDeltasFromOtherNodes(string startIndex, string identity, CancellationToken cancellationToken)
        {
            if(string.IsNullOrEmpty(identity))
                throw new ArgumentNullException(nameof(identity));
            if(string.IsNullOrEmpty(startIndex))
                throw new ArgumentNullException(nameof(startIndex));

            return this.deltaStore?.GetDeltasFromOtherClients(startIndex, identity, cancellationToken);
        }

        public virtual Task ProcessDeltasAsync(IEnumerable<IDelta> deltas, CancellationToken cancellationToken)
        {
            return this.deltaProcessor?.ProcessDeltasAsync(deltas, cancellationToken);
        }

        public virtual Task SaveDeltasAsync(IEnumerable<IDelta> deltas, CancellationToken cancellationToken)
        {
            return this.deltaStore?.SaveDeltasAsync(deltas, cancellationToken);
        }
    }
}
