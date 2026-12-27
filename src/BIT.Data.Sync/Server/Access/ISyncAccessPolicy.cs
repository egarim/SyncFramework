using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    public enum SyncOperation
    {
        Push,
        /// <summary>Fetch the deltas of the other devices.</summary>
        Fetch,
        /// <summary>Fetch every delta of a node, the caller's own included.</summary>
        Restore,
        RegisterNode
    }

    /// <summary>
    /// What a caller asks for. <see cref="Identity"/> is only what the caller claims to be.
    /// </summary>
    public sealed class SyncAccessRequest
    {
        public SyncAccessRequest(SyncOperation operation, string nodeId, string identity, ClaimsPrincipal user)
        {
            Operation = operation;
            NodeId = nodeId;
            Identity = identity;
            User = user;
        }

        public SyncOperation Operation { get; }
        public string NodeId { get; }

        /// <summary>The identity in the request, or null when the request does not name one.</summary>
        public string Identity { get; }

        /// <summary>The caller as the application authenticated it.</summary>
        public ClaimsPrincipal User { get; }
    }

    public enum SyncAccessStatus
    {
        Allowed,
        /// <summary>The caller did not log in, or its login is not valid (HTTP 401).</summary>
        NotAuthenticated,
        /// <summary>The caller is known but may not do this (HTTP 403).</summary>
        Forbidden
    }

    public sealed class SyncAccessResult
    {
        private SyncAccessResult(SyncAccessStatus status, SyncDevice device, string reason)
        {
            Status = status;
            Device = device;
            Reason = reason;
        }

        public SyncAccessStatus Status { get; }

        /// <summary>The device that is allowed; null otherwise.</summary>
        public SyncDevice Device { get; }

        /// <summary>Why not, in words that the caller may read.</summary>
        public string Reason { get; }

        public static SyncAccessResult Allow(SyncDevice device) => new SyncAccessResult(SyncAccessStatus.Allowed, device, null);
        public static SyncAccessResult NotAuthenticated(string reason = "This server needs a device login.") => new SyncAccessResult(SyncAccessStatus.NotAuthenticated, null, reason);
        public static SyncAccessResult Forbid(string reason) => new SyncAccessResult(SyncAccessStatus.Forbidden, null, reason);
    }

    /// <summary>
    /// Decides who may push to and fetch from a node. Register one in the server's services to turn device login on; without
    /// it the sync endpoints accept every caller, and only the application's own authorization protects them.
    /// </summary>
    public interface ISyncAccessPolicy
    {
        Task<SyncAccessResult> AuthorizeAsync(SyncAccessRequest request, CancellationToken cancellationToken);
    }
}
