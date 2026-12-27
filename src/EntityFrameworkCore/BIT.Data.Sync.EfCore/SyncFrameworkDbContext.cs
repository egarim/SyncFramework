using BIT.Data.Sync;
using BIT.Data.Sync.Client;
using BIT.Data.Sync.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Update;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.EfCore.Sync
{
    public abstract class SyncFrameworkDbContext : DbContext, IRoutedClientSyncDatabase, IDeltaOutbox, IEnableDeltaTracking, IEnableRowChangeCapture
    {
        private IReadOnlyList<DeltaRoute> routes;
        /// <summary>
        /// The <see cref="DeltaRoute"/>s registered with AddDeltaRoute; empty when every change goes to the default server node.
        /// </summary>
        public IReadOnlyList<DeltaRoute> Routes => routes ??= DeltaRoute.Validate(serviceProvider?.GetServices<DeltaRoute>().ToList() ?? new List<DeltaRoute>());

        /// <summary>
        /// True (the default) to record a delta for every SaveChanges; false to save changes without creating deltas.
        /// </summary>
        public bool EnableDeltaTracking { get; set; } = true;

        /// <summary>
        /// False (the default) to record only the provider SQL commands of each change; true to also record a
        /// provider-neutral <see cref="RowChange"/> per row, read back with <see cref="DeltaRowChanges.GetRowChanges"/>.
        /// </summary>
        public bool EnableRowChangeCapture { get; set; }

        /// <summary>
        /// <para>
        /// Initializes a new instance of the <see cref="SyncFrameworkDbContext" /> class. The
        /// <see cref="M:Microsoft.EntityFrameworkCore.DbContext.OnConfiguring(Microsoft.EntityFrameworkCore.DbContextOptionsBuilder)" />
        /// method will be called to configure the database (and other options) to be used for this context.
        /// </para>
        /// </summary>
        #region ctor
        protected SyncFrameworkDbContext()
        {

        }
        public SyncFrameworkDbContext(DbContextOptions options,
            IServiceProvider serviceProvider
            ) : base(options)
        {
            this.serviceProvider = serviceProvider;
            this.DeltaProcessor = new EfDeltaProcessor(this, serviceProvider.GetRequiredService<ISequenceService>());
        }

        protected SyncFrameworkDbContext(DbContextOptions options) : base(options)
        {
        }
        #endregion
        public ISyncFrameworkClient SyncFrameworkClient { get; private set; }
        public IDeltaStore DeltaStore { get; private set; }
        public IDeltaProcessor DeltaProcessor { get; private set; }

        protected IServiceProvider serviceProvider;
        public string Identity { get; private set; }
  


        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            this.Identity = serviceProvider.GetService<ISyncIdentityService>()?.Identity;
            this.DeltaStore = serviceProvider.GetService<IDeltaStore>();
            this.SyncFrameworkClient = serviceProvider.GetService<ISyncFrameworkClient>();
            var IEFSyncFrameworkService = serviceProvider.GetService<IModificationCommandToCommandDataService>();
            IEFSyncFrameworkService.RegisterDeltaGenerators(serviceProvider);
            optionsBuilder.UseInternalServiceProvider(serviceProvider);
        }

        private SyncDeltaOptions deltaOptions;

        /// <summary>
        /// The format of the deltas this database writes and the ones it applies; see AddRowChangeDeltas.
        /// </summary>
        public SyncDeltaOptions DeltaOptions => deltaOptions ??= serviceProvider?.GetService<SyncDeltaOptions>() ?? new SyncDeltaOptions();

        /// <summary>
        /// True (the default) to save each change and its delta in one transaction, through the table BitSyncOutbox of the data
        /// database, created when it is missing. Turn it off when the database user may not create tables; a crash between the
        /// two saves can then leave a change that never syncs.
        /// </summary>
        public bool UseDeltaOutbox { get; set; } = true;

        // One gate per data database, so deltas reach their store in the order they were made.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> flushGates = new ConcurrentDictionary<string, SemaphoreSlim>();

        /// <inheritdoc/>
        public async Task FlushDeltasAsync(CancellationToken cancellationToken = default)
        {
            if (!UseDeltaOutbox || !Database.IsRelational() || Database.CurrentTransaction != null || System.Transactions.Transaction.Current != null)
                return;
            var aliasService = this.GetService<IUpdaterAliasService>();
            var outbox = DeltaOutboxTable.For(aliasService.GetAlias(this.GetService<IUpdateSqlGenerator>().GetType().FullName));
            if (outbox == null)
                return;

            var gate = flushGates.GetOrAdd(Database.GetConnectionString() ?? "", _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var connection = Database.GetDbConnection();
                    outbox.Create(connection, null);
                    foreach (var (routeName, delta) in outbox.Read(connection, Identity))
                    {
                        var store = routeName.Length == 0 ? DeltaStore : Routes.FirstOrDefault(r => r.Name == routeName)?.DeltaStore;
                        if (store == null)
                            throw new InvalidOperationException($"A delta waits for the route '{routeName}', which is not registered any more.");
                        // When the app closes between these two lines the delta is moved again; the stores keep one copy per DeltaId.
                        await store.SaveDeltasAsync(new IDelta[] { delta }, cancellationToken).ConfigureAwait(false);
                        outbox.Remove(connection, delta.DeltaId);
                    }
                }
                finally
                {
                    await Database.CloseConnectionAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Saves changes with no SynchronizationContext installed, so the async delta work behind it never
        /// tries to resume on a blocked caller thread (UI threads) and cannot deadlock.
        /// The work stays on the calling thread, so ambient transactions keep working.
        /// </summary>
        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            var callerContext = SynchronizationContext.Current;
            if (callerContext == null)
                return base.SaveChanges(acceptAllChangesOnSuccess);
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                return base.SaveChanges(acceptAllChangesOnSuccess);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(callerContext);
            }
        }

    }
}
