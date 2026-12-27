using BIT.Data.Sync.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.AspNetCore
{
    public sealed class SyncMaintenanceOptions
    {
        public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// Does what a node needs from time to time: shows new conflicts to the agent, updates the snapshot, and removes old deltas when the
    /// policy says after how many days.
    /// </summary>
    public sealed class SyncMaintenance : BackgroundService
    {
        private readonly ISyncFrameworkServer server;
        private readonly IServiceProvider services;
        private readonly SyncMaintenanceOptions options;
        private readonly ILogger<SyncMaintenance> logger;

        public SyncMaintenance(ISyncFrameworkServer server, IServiceProvider services, SyncMaintenanceOptions options, ILogger<SyncMaintenance> logger)
        {
            this.server = server;
            this.services = services;
            this.options = options;
            this.logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(options.Interval);
            try
            {
                do
                    await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                // The application stops.
            }
        }

        /// <summary>Runs every task once for every node. A task that fails is logged and does not stop the others.</summary>
        public async Task RunOnceAsync(CancellationToken cancellationToken)
        {
            foreach (var node in server.Nodes.OfType<SyncServerNode>().ToList())
            {
                async Task TryAsync(string task, Func<Task> run)
                {
                    try
                    {
                        await run().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        logger.LogError(ex, "{Task} of node {NodeId} failed", task, node.NodeId);
                    }
                }
                if (node.Coordinator != null && services.GetService<SyncAgentRunner>() is SyncAgentRunner agent)
                    await TryAsync("The agent run", () => agent.RunAsync(node.Coordinator, cancellationToken)).ConfigureAwait(false);
                if (node.SnapshotBuilder != null)
                    await TryAsync("The snapshot", () => node.SnapshotBuilder.BuildAsync(false, cancellationToken)).ConfigureAwait(false);
                if (node.Coordinator?.Policy.PurgeAfter != null)
                    await TryAsync("The purge", () => node.Coordinator.PurgeAsync(null, false, "the policy", node.PurgeArchive, cancellationToken)).ConfigureAwait(false);
            }
        }
    }
}

namespace Microsoft.Extensions.DependencyInjection
{
    public static class SyncMaintenanceExtensions
    {
        /// <summary>
        /// Runs the agent, the snapshots and the retention policy of every node in the background.
        /// </summary>
        public static IServiceCollection AddSyncMaintenance(this IServiceCollection services, Action<BIT.Data.Sync.AspNetCore.SyncMaintenanceOptions> configure = null)
        {
            var options = new BIT.Data.Sync.AspNetCore.SyncMaintenanceOptions();
            configure?.Invoke(options);
            services.AddSingleton(options);
            services.AddSingleton<BIT.Data.Sync.AspNetCore.SyncMaintenance>();
            return services.AddHostedService(s => s.GetRequiredService<BIT.Data.Sync.AspNetCore.SyncMaintenance>());
        }

        /// <summary>
        /// Lets an agent look at conflicts that no rule settles, in the tables whose policy allows it. <see cref="AddSyncMaintenance"/> runs it.
        /// </summary>
        public static IServiceCollection AddSyncAgent(this IServiceCollection services, ISyncAgent agent, SyncAgentOptions options = null)
            => services.AddSingleton(new SyncAgentRunner(agent, options));
    }
}
