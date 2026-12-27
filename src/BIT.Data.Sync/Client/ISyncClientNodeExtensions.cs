using BIT.Data.Sync;
using BIT.Data.Sync.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class ISyncClientNodeExtensions
    {

        public static async Task<FetchOperationResponse> FetchAsync(this IClientSyncDatabase instance, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var LastDeltaIndex = await instance.DeltaStore.GetLastProcessedDeltaAsync(instance.Identity, cancellationToken).ConfigureAwait(false);
            return await instance.SyncFrameworkClient.FetchAsync(LastDeltaIndex, instance.Identity, cancellationToken).ConfigureAwait(false);
        }
        public static async Task<FetchOperationResponse> PullAsync(this IClientSyncDatabase instance, CancellationToken cancellationToken = default)
        {            
            cancellationToken.ThrowIfCancellationRequested();
            var Response = await instance.FetchAsync(cancellationToken).ConfigureAwait(false);
          
            if (Response.Success && Response.Deltas.Any())
            {
                await instance.DeltaProcessor.ProcessDeltasAsync(Response.Deltas, cancellationToken).ConfigureAwait(false);
                string index = Response.Deltas.Max(d => d.Index);
                await instance.DeltaStore.SetLastProcessedDeltaAsync(index, instance.Identity, cancellationToken).ConfigureAwait(false);
                Response.Message= $"Received {Response.Deltas.Count()} deltas";
            }
            // A failed fetch keeps its own message.
            if (Response.Success && !Response.Deltas.Any())
            {
                Response.Message = "Nothing to receive";
            }

            return Response;

        }
        /// <summary>
        /// Pulls every delta on the server from the beginning, including the ones this node pushed itself.
        /// Use it to restore a new or crashed node that shares the identity of an existing one.
        /// </summary>
        public static async Task<FetchOperationResponse> RestoreAsync(this IClientSyncDatabase instance, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var Response = await instance.SyncFrameworkClient.FetchAsync("", null, cancellationToken).ConfigureAwait(false);

            if (Response.Success && Response.Deltas.Any())
            {
                await instance.DeltaProcessor.ProcessDeltasAsync(Response.Deltas, cancellationToken).ConfigureAwait(false);
                string index = Response.Deltas.Max(d => d.Index);
                await instance.DeltaStore.SetLastProcessedDeltaAsync(index, instance.Identity, cancellationToken).ConfigureAwait(false);
                Response.Message = $"Restored {Response.Deltas.Count()} deltas";
            }
            if (Response.Success && !Response.Deltas.Any())
            {
                Response.Message = "Nothing to restore";
            }

            return Response;
        }
        public static async Task<PushOperationResponse> PushAsync(this IClientSyncDatabase instance, CancellationToken cancellationToken = default)
        {
            PushOperationResponse Response = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (instance is IDeltaOutbox outbox)
                await outbox.FlushDeltasAsync(cancellationToken).ConfigureAwait(false);
            var LastPushedDelta = await instance.DeltaStore.GetLastPushedDeltaAsync(instance.Identity, cancellationToken).ConfigureAwait(false);
            var Deltas = await instance.DeltaStore.GetDeltasByIdentityAsync( LastPushedDelta, instance.Identity, cancellationToken).ConfigureAwait(false);
            if (Deltas.Any())
            {
                var Max = Deltas.Max(d => d.Index);
                Response = await instance.SyncFrameworkClient.PushAsync(Deltas, cancellationToken).ConfigureAwait(false)
                    ?? new PushOperationResponse { Success = false, Message = "The sync client returned no response to the push." };
                if(Response.Success)
                    await instance.DeltaStore.SetLastPushedDeltaAsync(Max, instance.Identity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Response = new PushOperationResponse();
                Response.Success = true;
                Response.Message = "Nothing to send";
            }
            return Response;



        }
    }
}