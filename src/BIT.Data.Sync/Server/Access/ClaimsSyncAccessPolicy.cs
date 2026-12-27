using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Server
{
    /// <summary>
    /// The claims that describe a device. Put them into the token of your own login (such as a JWT), or let the device tokens
    /// of AddSyncDeviceLogin do it.
    /// </summary>
    public static class SyncClaims
    {
        /// <summary>The identity of the device. Required.</summary>
        public const string Identity = "sync_identity";
        /// <summary>A node it may use, or "*". One claim per node; without any the device may use none.</summary>
        public const string Node = "sync_node";
        /// <summary>A group it belongs to. One claim per group.</summary>
        public const string Group = "sync_group";
        /// <summary>"true" for a device that may register nodes.</summary>
        public const string Administrator = "sync_admin";

        public static IEnumerable<Claim> For(SyncDevice device)
        {
            yield return new Claim(Identity, device.Identity);
            foreach (var node in device.Nodes)
                yield return new Claim(Node, node);
            foreach (var group in device.Groups)
                yield return new Claim(Group, group);
            if (device.IsAdministrator)
                yield return new Claim(Administrator, "true");
        }
    }

    /// <summary>
    /// Lets a device sync only as itself and only on its nodes, by the <see cref="SyncClaims"/> of the logged-in caller.
    /// </summary>
    public class ClaimsSyncAccessPolicy : ISyncAccessPolicy
    {
        public virtual Task<SyncAccessResult> AuthorizeAsync(SyncAccessRequest request, CancellationToken cancellationToken) => Task.FromResult(Authorize(request));

        private static SyncAccessResult Authorize(SyncAccessRequest request)
        {
            // Claims count only from an identity that was authenticated.
            var claims = request.User?.Identities.Where(i => i.IsAuthenticated).SelectMany(i => i.Claims).ToList() ?? new List<Claim>();
            if (request.User?.Identities.Any(i => i.IsAuthenticated) != true)
                return SyncAccessResult.NotAuthenticated();

            var identities = claims.Where(c => c.Type == SyncClaims.Identity).Select(c => c.Value).Distinct().ToList();
            if (identities.Count != 1 || string.IsNullOrEmpty(identities[0]))
                return SyncAccessResult.Forbid("This login does not belong to one device.");
            var device = new SyncDevice
            {
                Identity = identities[0],
                Nodes = claims.Where(c => c.Type == SyncClaims.Node).Select(c => c.Value).ToList(),
                Groups = claims.Where(c => c.Type == SyncClaims.Group).Select(c => c.Value).ToList(),
                IsAdministrator = claims.Any(c => c.Type == SyncClaims.Administrator && string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase))
            };

            if (request.Operation == SyncOperation.RegisterNode)
                return device.IsAdministrator ? SyncAccessResult.Allow(device) : SyncAccessResult.Forbid("This device may not register nodes.");
            if (!device.Nodes.Contains("*") && !device.Nodes.Contains(request.NodeId))
                return SyncAccessResult.Forbid($"This device may not use the node '{request.NodeId}'.");
            if (request.Identity != null && !string.Equals(request.Identity, device.Identity, StringComparison.Ordinal))
                return SyncAccessResult.Forbid($"This device may only sync as '{device.Identity}'.");
            return SyncAccessResult.Allow(device);
        }
    }
}
