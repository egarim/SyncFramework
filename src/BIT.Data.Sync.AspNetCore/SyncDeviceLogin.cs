using BIT.Data.Sync;
using BIT.Data.Sync.AspNetCore;
using BIT.Data.Sync.Server;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.AspNetCore
{
    /// <summary>
    /// Where the server keeps its devices. Implement it over the application's database.
    /// </summary>
    public interface ISyncDeviceStore
    {
        /// <summary>The device with this token hash (see <see cref="SyncDeviceToken.Hash"/>), or null when there is none or it may not log in any more.</summary>
        Task<SyncDevice> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Devices kept in memory, for tests and for servers that read them from their configuration.
    /// </summary>
    public sealed class InMemorySyncDeviceStore : ISyncDeviceStore
    {
        private readonly ConcurrentDictionary<string, SyncDevice> devices = new ConcurrentDictionary<string, SyncDevice>(StringComparer.OrdinalIgnoreCase);

        public InMemorySyncDeviceStore Add(SyncDevice device, string tokenHash)
        {
            if (string.IsNullOrEmpty(device?.Identity))
                throw new ArgumentException("A device needs an identity.", nameof(device));
            if (string.IsNullOrEmpty(tokenHash))
                throw new ArgumentException("A device needs the hash of its token.", nameof(tokenHash));
            devices[tokenHash] = device;
            return this;
        }

        /// <summary>Removes every login of a device, for example when it was stolen.</summary>
        public void Remove(string identity)
        {
            foreach (var pair in devices.Where(d => d.Value.Identity == identity).ToList())
                devices.TryRemove(pair.Key, out _);
        }

        public Task<SyncDevice> FindByTokenHashAsync(string tokenHash, CancellationToken cancellationToken)
            => Task.FromResult(devices.TryGetValue(tokenHash, out var device) ? device : null);
    }

    internal sealed class SyncDeviceTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        private readonly ISyncDeviceStore devices;

        public SyncDeviceTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ISyncDeviceStore devices)
            : base(options, logger, encoder)
        {
            this.devices = devices;
        }

        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string header = Request.Headers.Authorization;
            string prefix = SyncDeviceToken.Scheme + " ";
            if (header == null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || header.Length == prefix.Length)
                return AuthenticateResult.NoResult();
            var device = await devices.FindByTokenHashAsync(SyncDeviceToken.Hash(header.Substring(prefix.Length).Trim()), Context.RequestAborted).ConfigureAwait(false);
            if (device == null)
                return AuthenticateResult.Fail("Unknown device token.");
            var identity = new ClaimsIdentity(SyncClaims.For(device), Scheme.Name, SyncClaims.Identity, SyncClaims.Group);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    public static class SyncDeviceLoginExtensions
    {
        /// <summary>
        /// Lets a device sync only as itself and on its own nodes, by the <see cref="SyncClaims"/> that the application's own
        /// login gives it. The application must call UseAuthentication before its endpoints.
        /// </summary>
        public static IServiceCollection AddSyncAccessControl(this IServiceCollection serviceCollection)
        {
            serviceCollection.TryAddSingleton<ISyncAccessPolicy, ClaimsSyncAccessPolicy>();
            return serviceCollection;
        }

        /// <summary>
        /// Turns device login on with one token per device, for servers without a login of their own. Devices send
        /// <c>Authorization: SyncDevice {token}</c>. The sync controller checks it; the default login of the application, if it
        /// has one, does not change.
        /// </summary>
        public static IServiceCollection AddSyncDeviceLogin(this IServiceCollection serviceCollection, ISyncDeviceStore devices)
        {
            serviceCollection.AddSingleton(devices ?? throw new ArgumentNullException(nameof(devices)));
            // No default scheme here: it would replace the one of the application.
            serviceCollection.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, SyncDeviceTokenHandler>(SyncDeviceToken.Scheme, null);
            return serviceCollection.AddSyncAccessControl();
        }
    }
}
