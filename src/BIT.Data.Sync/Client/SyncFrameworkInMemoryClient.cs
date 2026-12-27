using BIT.Data.Sync.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Client
{
    /// <summary>
    /// An <see cref="ISyncFrameworkClient"/> that talks to an <see cref="ISyncFrameworkServer"/> in the same process, with
    /// no HTTP in between: for tests, simulations, and an app that hosts its own server. It answers exactly as the HTTP
    /// controller (<c>SyncControllerBase</c>) does for Push, Fetch and HandShake, and copies every delta on the way in and
    /// out, as serialization over HTTP would: the server re-indexes the deltas it saves, and without the copy it would
    /// renumber the client's own stored deltas under it.
    /// </summary>
    public class SyncFrameworkInMemoryClient : ISyncFrameworkClient, ISyncSnapshotClient
    {
        private readonly ISyncFrameworkServer _server;

        public SyncFrameworkInMemoryClient(ISyncFrameworkServer server, string serverNodeId)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            ServerNodeId = serverNodeId ?? throw new ArgumentNullException(nameof(serverNodeId));
        }

        /// <summary>The node on the server this client pushes to and fetches from (the HTTP client's "NodeId" header).</summary>
        public string ServerNodeId { get; }

        /// <summary>
        /// The device that this client stands for, for the guards of the node. Null (the default) as without device login.
        /// </summary>
        public SyncDevice Device { get; set; }

        /// <summary>The version of the app's schema, which the server compares with its policy.</summary>
        public string SchemaVersion { get; set; }

        /// <summary>The clock of the device.</summary>
        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <inheritdoc/>
        public Task<SnapshotOperationResponse> GetSnapshotAsync(string identity, CancellationToken cancellationToken) => _server.GetSnapshotAsync(ServerNodeId, identity, cancellationToken);

        /// <inheritdoc/>
        public async Task DownloadSnapshotAsync(string identity, string snapshotId, long from, System.IO.Stream destination, CancellationToken cancellationToken)
        {
            using var file = await _server.OpenSnapshotAsync(ServerNodeId, snapshotId, cancellationToken).ConfigureAwait(false) ?? throw new System.IO.FileNotFoundException("The server does not have this snapshot any more.");
            file.Position = from;
            await file.CopyToAsync(destination, 81920, cancellationToken).ConfigureAwait(false);
        }

        private SyncClientInfo ClientInfo() => new SyncClientInfo { SchemaVersion = SchemaVersion, SentUtc = UtcNow() };

        public async Task<PushOperationResponse> PushAsync(IEnumerable<IDelta> Deltas, CancellationToken cancellationToken)
        {
            var response = new PushOperationResponse { ServerNodeId = ServerNodeId };
            try
            {
                var copies = Deltas.Select(d => (IDelta)new Delta(d)).ToList();
                response = await _server.PushAsync(ServerNodeId, copies, Device, cancellationToken, ClientInfo()).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                response.Success = false;
                response.Message = ex.Message;
            }
            return response;
        }

        public async Task<FetchOperationResponse> FetchAsync(string startIndex, string identity, CancellationToken cancellationToken)
        {
            var response = new FetchOperationResponse { ServerNodeId = ServerNodeId, ClientNodeId = identity };
            try
            {
                response = await _server.FetchAsync(ServerNodeId, startIndex, identity, cancellationToken, ClientInfo()).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                response.Success = false;
                response.Message = ex.Message;
            }
            return response;
        }

        public Task<FetchOperationResponse> HandShake(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _server.HandShake();
            return Task.FromResult(new FetchOperationResponse { Success = true, ServerNodeId = ServerNodeId });
        }
    }
}
