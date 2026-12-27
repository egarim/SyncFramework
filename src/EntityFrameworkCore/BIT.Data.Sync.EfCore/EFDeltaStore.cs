using BIT.Data.Sync;
using BIT.Data.Sync.EfCore.Data;
using BIT.Data.Sync.EventArgs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.EfCore.Sync
{
    /// <summary>
    /// A delta store backed by a <see cref="BIT.EfCore.Sync.DeltaDbContext"/>.
    /// Every operation creates and disposes its own context, so one instance (for example a DI singleton) can serve concurrent calls.
    /// </summary>
    public class EfDeltaStore : DeltaStoreBase, IRetainedDeltaStore
    {


        public static bool EnsureDeleted { get; set; }
        /// <summary>
        /// The context passed to the constructor, kept for existing callers. The store never uses it for queries or saves;
        /// it only reads its type and options to create a new context per operation. Null when the store was built from a factory.
        /// </summary>
        public DeltaDbContext DeltaDbContext { get; protected set; }

        private readonly Func<DeltaDbContext> contextFactory;

        [Obsolete("use the constructor with DbContextOptionsBuilder or DeltaDbContext directly instead. This constructor is for testing purposes only and may be removed in future versions.",true)]
        public EfDeltaStore(DeltaDbContext DeltaDbContext):base(DeltaDbContext.GetService<ISequenceService>())
        {
            this.DeltaDbContext = DeltaDbContext;
            this.contextFactory = DeltaDbContextFactory.FromTemplate(DeltaDbContext);
            EnsureDatabase();
        }
        /// <summary>
        /// Creates a store that uses the type and options of <paramref name="DeltaDbContext"/> to create a new context for each operation.
        /// </summary>
        public EfDeltaStore(DeltaDbContext DeltaDbContext, ISequenceService sequenceService) : base(sequenceService)
        {
            this.DeltaDbContext = DeltaDbContext;
            this.contextFactory = DeltaDbContextFactory.FromTemplate(DeltaDbContext);
            EnsureDatabase();
        }
        /// <summary>
        /// Creates a store that calls <paramref name="contextFactory"/> for a new context in each operation and disposes it afterwards.
        /// </summary>
        public EfDeltaStore(Func<DeltaDbContext> contextFactory, ISequenceService sequenceService) : base(sequenceService)
        {
            this.contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
            EnsureDatabase();
        }

        private void EnsureDatabase()
        {
            using var context = CreateContext();
            // Two stores opened at once on a new database must not both try to create its tables.
            var gate = GateFor(context);
            gate.Wait();
            try
            {
                //HACK TEST set EnsureDeleted to ensure a clean delta database for testing
                if (EnsureDeleted)
                {
                    context.Database.EnsureDeleted();
                }

                context.Database.EnsureCreated();
            }
            finally
            {
                gate.Release();
            }
        }

        /// <inheritdoc/>
        public async Task PurgeUpToAsync(string index, CancellationToken cancellationToken)
        {
            await using var context = CreateContext();
            if (context.Database.IsRelational())
                await context.Deltas.Where(d => d.Index.CompareTo(index) <= 0).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            else
            {
                context.RemoveRange(context.Deltas.Where(d => d.Index.CompareTo(index) <= 0));
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static SemaphoreSlim GateFor(DeltaDbContext context)
            => saveGates.GetOrAdd(context.Database.IsRelational() ? context.Database.GetConnectionString() ?? "" : "<non-relational>", _ => new SemaphoreSlim(1, 1));

        /// <summary>
        /// A new context for one operation; the caller disposes it.
        /// </summary>
        protected virtual DeltaDbContext CreateContext() => contextFactory();

        // One gate per database, shared by every store in the process: taking an index and saving its delta must not interleave.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> saveGates = new ConcurrentDictionary<string, SemaphoreSlim>();

        /// <summary>
        /// Saves the deltas that are not in the store yet, each with the next index. A delta whose <see cref="IDelta.DeltaId"/> is
        /// already stored is skipped, so a push that is repeated after a lost reply succeeds and leaves one copy.
        /// </summary>
        /// <remarks>
        /// Indexes become visible in order: no reader can see an index while a lower one is still being saved, so a client
        /// that moves its position forward never leaves a delta behind. With an <see cref="EfSequenceService"/> on the same
        /// database the index and the delta share a transaction, which also holds across server processes; with any other
        /// sequence service it holds inside one process.
        /// SavingDelta is raised for every delta before the first one is saved, and SavedDelta after all of them are.
        /// </remarks>
        public async override Task SaveDeltasAsync(IEnumerable<IDelta> deltas, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = new List<(IDelta Delta, bool CustomHandled)>();
            foreach (IDelta delta in deltas)
            {
                var savingEventArgs = new SavingDeltaEventArgs(delta);
                OnSavingDelta(savingEventArgs);
                batch.Add((delta, savingEventArgs.CustomHandled));
            }

            var toSave = batch.Where(d => !d.CustomHandled).Select(d => d.Delta).ToList();
            if (toSave.Count > 0)
            {
                await using var context = CreateContext();
                var gate = GateFor(context);
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (SequenceService is EfSequenceService sequence && sequence.CanJoin(context))
                        await SaveInOneTransactionAsync(context, sequence, toSave, cancellationToken).ConfigureAwait(false);
                    else
                        await SaveOneByOneAsync(context, toSave, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }

            foreach (var (delta, customHandled) in batch)
                OnSavedDelta(new SavedDeltaEventArgs(delta, customHandled));
        }

        private static async Task SaveInOneTransactionAsync(DeltaDbContext context, EfSequenceService sequence, List<IDelta> deltas, CancellationToken cancellationToken)
        {
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // Lock the sequence before looking for repeated deltas, so another server process cannot save the same delta in between.
            await sequence.LockAsync(context).ConfigureAwait(false);
            foreach (var delta in await WithoutStoredAsync(context, deltas, cancellationToken).ConfigureAwait(false))
            {
                delta.Index = await sequence.NextAsync(context).ConfigureAwait(false);
                context.Deltas.Add(new EfDelta(delta));
            }
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task SaveOneByOneAsync(DeltaDbContext context, List<IDelta> deltas, CancellationToken cancellationToken)
        {
            foreach (var delta in await WithoutStoredAsync(context, deltas, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await SetDeltaIndex(delta).ConfigureAwait(false);
                context.Deltas.Add(new EfDelta(delta));
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<List<IDelta>> WithoutStoredAsync(DeltaDbContext context, List<IDelta> deltas, CancellationToken cancellationToken)
        {
            var result = new List<IDelta>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var delta in deltas)
            {
                string id = delta.DeltaId;
                if (id != null && (!seen.Add(id) || await context.Deltas.AnyAsync(d => d.DeltaId == id, cancellationToken).ConfigureAwait(false)))
                    continue;
                result.Add(delta);
            }
            return result;
        }

        public override async Task<string> GetLastProcessedDeltaAsync(string identity, CancellationToken cancellationToken = default)
        {
            
            cancellationToken.ThrowIfCancellationRequested();
            EfSyncStatus CurrentDeltaIndex;
            await using (var context = CreateContext())
            {
                CurrentDeltaIndex = await context.EFSyncStatus.AsNoTracking().FirstOrDefaultAsync(f => f.Identity == identity, cancellationToken).ConfigureAwait(false);
            }
            if (CurrentDeltaIndex == null)
                return await this.SequenceService.GetFirstIndexValue().ConfigureAwait(false);
            if (CurrentDeltaIndex.LastProcessedDelta==default)
                return await this.SequenceService.GetFirstIndexValue().ConfigureAwait(false);
            else
                return CurrentDeltaIndex.LastProcessedDelta;
        }

        public override async Task SetLastProcessedDeltaAsync(string Index, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var CurrentDeltaIndex = await context.EFSyncStatus.FirstOrDefaultAsync(f => f.Identity == identity, cancellationToken).ConfigureAwait(false);
            if (CurrentDeltaIndex == null)
            {
                CurrentDeltaIndex = new EfSyncStatus()
                {
                    Identity = identity
                };
                context.Add(CurrentDeltaIndex);
            }

            CurrentDeltaIndex.LastProcessedDelta = Index;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        public override async Task<IEnumerable<IDelta>> GetDeltasAsync(string startIndex, CancellationToken cancellationToken = default)
        {
            startIndex = GuardStartIndex(startIndex);
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var deltas = await context.Deltas.AsNoTracking().Where(d => d.Index.CompareTo(startIndex) > 0).OrderBy(d => d.Index).ToListAsync(cancellationToken).ConfigureAwait(false);
            return deltas.Cast<IDelta>();
        }
  
        public override async Task<IEnumerable<IDelta>> GetDeltasByIdentityAsync(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
          
            cancellationToken.ThrowIfCancellationRequested();
            startIndex=GuardStartIndex(startIndex);
            await using var context = CreateContext();
            var deltas = await context.Deltas.AsNoTracking().Where(d => string.Compare(d.Index, startIndex) > 0 && d.Identity == identity).OrderBy(d => d.Index).ToListAsync(cancellationToken).ConfigureAwait(false);
            return deltas.Cast<IDelta>();
        }

        public async override Task<string> GetLastPushedDeltaAsync(string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EfSyncStatus CurrentDeltaIndex;
            await using (var context = CreateContext())
            {
                CurrentDeltaIndex = await context.EFSyncStatus.AsNoTracking().FirstOrDefaultAsync(f => f.Identity == identity, cancellationToken).ConfigureAwait(false);
            }
            if (CurrentDeltaIndex == null)
                return await this.SequenceService.GetFirstIndexValue().ConfigureAwait(false);
            else
                return CurrentDeltaIndex.LastPushedDelta;
        }

        public async override Task SetLastPushedDeltaAsync(string Index, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var CurrentDeltaIndex = await context.EFSyncStatus.FirstOrDefaultAsync(f => f.Identity == identity, cancellationToken).ConfigureAwait(false);
            if (CurrentDeltaIndex == null)
            {
                CurrentDeltaIndex = new EfSyncStatus()
                {
                    Identity = identity
                };
                context.Add(CurrentDeltaIndex);
            }

            CurrentDeltaIndex.LastPushedDelta = Index;

            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        public async override Task<int> GetDeltaCountAsync(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            return await context.Deltas.CountAsync(d => d.Index.CompareTo(startIndex) > 0 && d.Identity == identity, cancellationToken).ConfigureAwait(false);
        }

        public async override Task PurgeDeltasAsync(string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var deltas = context.Deltas.Where(d => d.Identity == identity);
            context.RemoveRange(deltas);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        }

        public override async Task<IEnumerable<IDelta>> GetDeltasFromOtherClients(string startIndex, string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            /* By default there is no Ef translation set for string.Compare in PostgreSql. luckily the PostgreSql is by default case sensitive */
            //IQueryable<EFDelta> result = DeltaDbContext.Deltas.Where(d => d.Index.CompareTo(startIndex) > 0 && string.Compare(d.Identity, identity, StringComparison.Ordinal) != 0);
            IQueryable<EfDelta> result = context.Deltas.AsNoTracking().Where(d => d.Index.CompareTo(startIndex) > 0 && d.Identity != identity).OrderBy(d => d.Index);
            List<EfDelta> eFDeltas = await result.ToListAsync(cancellationToken).ConfigureAwait(false);
            return eFDeltas.Cast<IDelta>();
        }

        public override async Task ResetDeltasStatusAsync(string identity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var context = CreateContext();
            var status = await context.EFSyncStatus.FirstOrDefaultAsync(d => d.Identity == identity, cancellationToken).ConfigureAwait(false);
            if (status != null)
            {
                context.RemoveRange(status);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override async Task<IDelta> GetDeltaAsync(string deltaId, CancellationToken cancellationToken)
        {
            await using var context = CreateContext();
            return await context.Deltas.AsNoTracking().FirstOrDefaultAsync(d => d.DeltaId == deltaId, cancellationToken).ConfigureAwait(false);
        }

        public async override Task PurgeDeltaStoreAsync(CancellationToken cancellationToken)
        {
            await using var context = CreateContext();
            await context.Deltas.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await context.EFSyncStatus.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await context.EfSequence.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return; 
        }
    }


}
