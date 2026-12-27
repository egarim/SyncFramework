using BIT.Data.Sync.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    public static class SyncServerPushExtensions
    {
        /// <summary>
        /// Handles a push as every transport must: the guards of the node look at each delta, the accepted ones are saved and
        /// the refused ones are reported. One refused delta does not hold back the others, so the push succeeds.
        /// </summary>
        /// <param name="server">The server</param>
        /// <param name="nodeId">The node that receives the push</param>
        /// <param name="deltas">The deltas, as they arrived</param>
        /// <param name="device">The logged-in device, or null without device login</param>
        /// <param name="cancellationToken">A cancellation token</param>
        public static async Task<PushOperationResponse> PushAsync(this ISyncFrameworkServer server, string nodeId, IReadOnlyCollection<IDelta> deltas, SyncDevice device, CancellationToken cancellationToken)
        {
            var response = new PushOperationResponse { ServerNodeId = nodeId, ClientNodeId = deltas.FirstOrDefault()?.Identity };
            var accepted = new List<IDelta>();
            var guards = (server.Nodes.FirstOrDefault(n => n.NodeId == nodeId) as IGuardedSyncEndpoint)?.Guards;
            foreach (var delta in deltas)
            {
                string reason = guards?.Select(g => g.Check(delta, device ?? new SyncDevice { Identity = delta.Identity })).FirstOrDefault(r => r != null);
                if (reason == null)
                    accepted.Add(delta);
                else
                    response.RefusedDeltas.Add(new RefusedDelta { DeltaId = delta.DeltaId, Reason = reason });
            }

            // Also with nothing to save, so an unknown node is reported.
            await server.SaveDeltasAsync(nodeId, accepted, cancellationToken).ConfigureAwait(false);
            response.ProcessedDeltasIds.AddRange(accepted.Select(d => d.DeltaId));
            response.Success = true;
            response.Message = $"Push to node:{nodeId}{Environment.NewLine}Deltas Received:{deltas.Count}{Environment.NewLine}Identity:{response.ClientNodeId}";
            if (response.RefusedDeltas.Count > 0)
                response.Message += $"{Environment.NewLine}Deltas Refused:{response.RefusedDeltas.Count}";
            return response;
        }
    }
}
