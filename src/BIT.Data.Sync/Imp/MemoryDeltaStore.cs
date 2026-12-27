
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIT.Data.Sync.EventArgs;

namespace BIT.Data.Sync.Imp
{

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
    public class MemoryDeltaStore : DeltaStoreBase, IRetainedDeltaStore
    {
        readonly IList<IDelta> _Deltas;
        public IList<IDelta> Deltas => _Deltas;
        readonly IDictionary<string, SyncStatus> _syncStatus;
        readonly SemaphoreSlim saveGate = new SemaphoreSlim(1, 1);
        string LastPushedDelta;
        //string LastProcessedDelta;

        public MemoryDeltaStore(IEnumerable<IDelta> Deltas) : base(new MemorySequenceService(new YearSequencePrefixStrategy()))
        {
            this._Deltas = new List<IDelta>(Deltas);
            this._syncStatus = new Dictionary<string, SyncStatus>();

        }
        /// <inheritdoc/>
        public Task PurgeUpToAsync(string index, CancellationToken cancellationToken)
        {
            foreach (var delta in Deltas.Where(d => string.CompareOrdinal(d.Index, index) <= 0).ToList())
                Deltas.Remove(delta);
            return Task.CompletedTask;
        }

        public MemoryDeltaStore() : this(new List<IDelta>())
        {
          
        }

    
        public async override Task SaveDeltasAsync(IEnumerable<IDelta> deltas, CancellationToken cancellationToken = default)

        {
        
            cancellationToken.ThrowIfCancellationRequested();
            foreach (IDelta delta in deltas)
            {
                var SavingEventArgs = new SavingDeltaEventArgs(delta);

                // Raise the event
                OnSavingDelta(SavingEventArgs);

                // Check if the event handling should be canceled
                if (!SavingEventArgs.CustomHandled)
                {
                    // Taking an index and storing its delta must not interleave, or a reader could move past a delta that is stored late.
                    await saveGate.WaitAsync(cancellationToken);
                    try
                    {
                        // A push repeated after a lost reply brings deltas that are already here.
                        if (delta.DeltaId == null || !Deltas.Any(d => d.DeltaId == delta.DeltaId))
                        {
                            await SetDeltaIndex(delta);
                            Delta item = new Delta(delta);
                            item.Index = delta.Index;
                            Deltas.Add(item);
                        }
                    }
                    finally
                    {
                        saveGate.Release();
                    }
                }
                SavedDeltaEventArgs saveDeltaBaseEventArgs = new SavedDeltaEventArgs(delta, SavingEventArgs.CustomHandled);
                OnSavedDelta(saveDeltaBaseEventArgs);
            }
           
        }

        public override Task<IEnumerable<IDelta>> GetDeltasFromOtherClients(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = Deltas.Where(d => string.Compare(d.Index, startIndex) > 0 && string.Compare(d.Identity, identity, StringComparison.Ordinal) != 0);
            return Task.FromResult(result.Cast<IDelta>());
        }
        public override Task<IEnumerable<IDelta>> GetDeltasByIdentityAsync(string startIndex, string identity, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Deltas.Where(d => string.Compare(d.Index, startIndex) > 0 && d.Identity == identity) .ToList().Cast<IDelta>());
        }
        public override Task<IEnumerable<IDelta>> GetDeltasAsync(string startIndex, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Deltas.Where(d => string.Compare(d.Index, startIndex) > 0).ToList().Cast<IDelta>());
        }

        public override async Task<string> GetLastProcessedDeltaAsync(string identity, CancellationToken cancellationToken = default)
        {

            if(_syncStatus.ContainsKey(identity) && _syncStatus[identity].LastProcessedDelta != null)
            {
                // A status created by a push has no pull cursor yet: start from the beginning, as for an identity never seen.
                return _syncStatus[identity].LastProcessedDelta;
            }

            return "-1";
        }
        public async override Task SetLastPushedDeltaAsync(string Index, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_syncStatus.ContainsKey(identity))
            {
                _syncStatus.Add(identity, new SyncStatus());
            }
               
            _syncStatus[identity].LastPushedDelta = Index;
            // The pull cursor (LastProcessedDelta) counts in the server's index space; a push index counts in this store's own, so a push must not move it.


        }
        public override async Task SetLastProcessedDeltaAsync(string Index, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(_syncStatus.ContainsKey(identity))
            {
                _syncStatus[identity].LastProcessedDelta = Index;
            }
            else
            {
                // Only the pull cursor: it counts in the server's index space, the push cursor in this store's own, so a
                // pull that comes before the first push must not move the push cursor past this store's own deltas.
                _syncStatus.Add(identity, new SyncStatus() { LastProcessedDelta = Index });
            }

        }

        public async override Task<string> GetLastPushedDeltaAsync(string identity, CancellationToken cancellationToken)
        {
            if (!_syncStatus.ContainsKey(identity))
                return string.Empty;

            // A status made by a pull has no push cursor yet: nothing pushed, as for an identity never seen.
            return _syncStatus[identity].LastPushedDelta ?? string.Empty;
        }



        public async override Task<int> GetDeltaCountAsync(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Deltas.Count(d => d.Index.CompareTo(startIndex) > 0 && d.Identity == identity);
        }

        public async override Task PurgeDeltasAsync(string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var deltas = Deltas.Where(d => d.Identity == identity);
            foreach (var delta in deltas)
            {
                Deltas.Remove(delta);
            }
        }

        public override Task ResetDeltasStatusAsync(string identity, CancellationToken cancellationToken = default)
        {
           _syncStatus.Remove(identity);
            return Task.CompletedTask;
        }

        public override Task<IDelta> GetDeltaAsync(string deltaId, CancellationToken cancellationToken)
        {
            return Task.FromResult(Deltas.FirstOrDefault(delta => delta.DeltaId == deltaId));
        }

        public  async override Task PurgeDeltaStoreAsync(CancellationToken cancellationToken)
        {
            this.Deltas.Clear();
            await Task.CompletedTask;
        }



#pragma warning restore CS1998 // Async method lacks 'await' operators and will run synchronously
    }
    class SyncStatus
    {
        public int LastTransactionLogProcessed { get; set; }
        public string LastProcessedDelta { get; set; }
        public string LastPushedDelta { get; set; }

    }
}
