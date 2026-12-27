using BIT.Data.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace BIT.EfCore.Sync
{
    /// <summary>
    /// How a client database writes its deltas and which ones it applies.
    /// </summary>
    public sealed class SyncDeltaOptions
    {
        /// <summary>The format of new deltas. SQL (format 1) by default, so a network with older clients keeps working.</summary>
        public DeltaFormat Format { get; set; } = DeltaFormat.Sql;

        /// <summary>
        /// True (the default) to apply deltas in format 1, which run the SQL text of the sender. Turn it off once every client
        /// writes format 2.
        /// </summary>
        public bool AcceptSqlDeltas { get; set; } = true;

        /// <summary>The version of the app's database schema, written into each delta in format 2. Any text the app understands.</summary>
        public string SchemaVersion { get; set; }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    public static class SyncDeltaOptionsExtensions
    {
        /// <summary>
        /// Write deltas as row changes, with no SQL text (format 2). Call it next to AddEfSynchronization or AddSyncFrameworkFor...;
        /// every client that pulls must already run a version that reads format 2. No delta generators are needed for it.
        /// </summary>
        /// <param name="serviceCollection">The current service collection</param>
        /// <param name="schemaVersion">The version of the app's database schema, or null</param>
        /// <param name="acceptSqlDeltas">False to refuse deltas in format 1, which run SQL text of the sender</param>
        public static IServiceCollection AddRowChangeDeltas(this IServiceCollection serviceCollection, string schemaVersion = null, bool acceptSqlDeltas = true)
            => serviceCollection.AddSingleton(new BIT.EfCore.Sync.SyncDeltaOptions { Format = DeltaFormat.RowChanges, AcceptSqlDeltas = acceptSqlDeltas, SchemaVersion = schemaVersion });
    }
}
