using BIT.Data.Sync.Client;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    public enum PushFault
    {
        None,
        /// <summary>The push never reaches the server.</summary>
        RequestLost,
        /// <summary>The server saves the deltas, but the client never gets the reply.</summary>
        ReplyLost
    }

    /// <summary>
    /// The connection of one device. It fails as <see cref="SyncFrameworkHttpClient"/> does: with a response whose Success is false.
    /// </summary>
    public class UnreliableConnection : ISyncFrameworkClient, ISyncSnapshotClient
    {
        private readonly ISyncFrameworkClient inner;

        public UnreliableConnection(ISyncFrameworkClient inner)
        {
            this.inner = inner;
        }

        /// <summary>Decides what happens to each push; by default nothing fails.</summary>
        public Func<PushFault> NextPushFault { get; set; } = () => PushFault.None;

        public async Task<PushOperationResponse> PushAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken)
        {
            var fault = NextPushFault();
            if (fault == PushFault.RequestLost)
                return new PushOperationResponse { Success = false, Message = "Simulated: the request was lost" };
            var response = await inner.PushAsync(Deltas, cancellationToken);
            return fault == PushFault.ReplyLost
                ? new PushOperationResponse { Success = false, Message = "Simulated: the reply was lost" }
                : response;
        }

        public Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, CancellationToken cancellationToken)
            => inner.FetchAsync(startIndex, identity, cancellationToken);

        public Task<SnapshotOperationResponse> GetSnapshotAsync(string identity, CancellationToken cancellationToken)
            => ((ISyncSnapshotClient)inner).GetSnapshotAsync(identity, cancellationToken);

        public Task DownloadSnapshotAsync(string identity, string snapshotId, long from, System.IO.Stream destination, CancellationToken cancellationToken)
            => ((ISyncSnapshotClient)inner).DownloadSnapshotAsync(identity, snapshotId, from, destination, cancellationToken);

        public Task<FetchOperationResponse> HandShake(CancellationToken cancellationToken) => inner.HandShake(cancellationToken);
    }
}
