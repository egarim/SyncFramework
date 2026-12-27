using BIT.Data.Sync;
using BIT.Data.Sync.AspNetCore;
using BIT.Data.Sync.Server;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.AspNetCore.Builder
{
    public static class SyncConsoleExtensions
    {
        /// <summary>
        /// Adds the console of the sync server: conflicts, devices, snapshots, the agent and the policies.
        /// Say who may use it: <c>app.MapSyncConsole().RequireAuthorization("Administrators")</c>.
        /// Without that it answers only during development, on the computer that it runs on.
        /// </summary>
        /// <param name="endpoints">The application</param>
        /// <param name="pattern">Where it is</param>
        /// <param name="configure">Sets options</param>
        public static RouteGroupBuilder MapSyncConsole(this IEndpointRouteBuilder endpoints, string pattern = "/sync-console", Action<SyncConsoleOptions> configure = null)
        {
            var options = new SyncConsoleOptions();
            configure?.Invoke(options);
            var group = endpoints.MapGroup(pattern.TrimEnd('/'));
            group.ExcludeFromDescription();
            group.AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                bool local = (options.AllowThisComputer || http.RequestServices.GetService<IHostEnvironment>()?.IsDevelopment() == true) && IsLocal(http);
                if (!options.AllowEverybody && !IsProtected(http) && !local)
                    return Results.Text("The sync console is closed here. Say who may use it: app.MapSyncConsole().RequireAuthorization(\"Administrators\").", statusCode: 403);
                // A page of another site cannot send this header without asking first, so it cannot use somebody's login here.
                if (!HttpMethods.IsGet(http.Request.Method) && !http.Request.Headers.ContainsKey("X-Sync-Console"))
                    return Results.Text("The header X-Sync-Console is missing.", statusCode: 400);
                var headers = http.Response.Headers;
                headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
                headers.XContentTypeOptions = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (InvalidOperationException ex)
                {
                    // These messages are written for the person at the screen.
                    return Results.Json(new { message = ex.Message }, statusCode: 409);
                }
                catch (ArgumentException ex)
                {
                    return Results.Json(new { message = ex.Message }, statusCode: 400);
                }
            });

            // The page uses relative addresses, so it needs the slash at the end.
            group.MapGet("/", (HttpContext http) => http.Request.Path.Value.EndsWith('/') ? Asset("index.html") : Results.Redirect($"{http.Request.PathBase}{http.Request.Path}/"));
            foreach (var name in new[] { "app.js", "style.css", "geist.woff2", "geist-mono.woff2" })
                group.MapGet("/" + name, () => Asset(name));
            MapApi(group.MapGroup("/api"), options);
            return group;
        }

        private static bool IsProtected(HttpContext http) => http.GetEndpoint()?.Metadata.GetMetadata<IAuthorizeData>() != null || http.GetEndpoint()?.Metadata.GetMetadata<AuthorizationPolicy>() != null;

        // A proxy on the same computer also connects from there, but most of them ask for another host or say for whom.
        private static bool IsLocal(HttpContext http)
        {
            var address = http.Connection.RemoteIpAddress;
            var headers = http.Request.Headers;
            string host = http.Request.Host.Host;
            return (address == null || IPAddress.IsLoopback(address))
                && !headers.ContainsKey("X-Forwarded-For") && !headers.ContainsKey("X-Forwarded-Host") && !headers.ContainsKey("Forwarded")
                && (host == "localhost" || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip)));
        }

        private static IResult Asset(string name)
        {
            var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
            string type = Path.GetExtension(name) switch { ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", _ => "font/woff2" };
            return Results.Stream(stream, type);
        }

        private sealed record DecisionBody(string Side, List<Dictionary<string, string>> Fields, string Reason);
        private sealed record DeviceBody(string Device, string Reason, int? Days);
        private sealed record AgentBody(string Table, string Mode);
        private sealed record PurgeBody(bool DryRun, double? OlderThanDays);
        private sealed record SnapshotBody(bool Rebuild);
        private sealed record NodeBody(string Id);

        private static void MapApi(RouteGroupBuilder api, SyncConsoleOptions options)
        {
            static string Person(HttpContext http) => string.IsNullOrEmpty(http.User?.Identity?.Name) ? "the console" : http.User.Identity.Name;
            static SyncServerNode Node(ISyncFrameworkServer server, string id) => server.Nodes.OfType<SyncServerNode>().FirstOrDefault(n => n.NodeId == id) ?? throw new ArgumentException($"There is no node '{id}'.");
            static SyncCoordinator Coordinator(ISyncFrameworkServer server, string id) => Node(server, id).Coordinator ?? throw new InvalidOperationException("This node only stores and forwards deltas. Give it a SyncCoordinator to find conflicts and follow devices.");

            api.MapGet("/nodes", (ISyncFrameworkServer server) => new
            {
                canAdd = options.AddNode != null,
                nodes = server.Nodes.OfType<SyncServerNode>().Select(n => new { id = n.NodeId, coordinated = n.Coordinator != null })
            });

            api.MapPost("/nodes", async (NodeBody body, ISyncFrameworkServer server, CancellationToken cancellationToken) =>
            {
                if (options.AddNode == null)
                    throw new InvalidOperationException("This server does not add nodes from the console.");
                string id = body?.Id?.Trim();
                if (string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' || c == ' '))
                    throw new ArgumentException("A node id has up to 64 letters, digits, spaces, dots, dashes or underscores.");
                if (server.Nodes.Any(n => string.Equals(n.NodeId, id, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"There is a node '{id}' already.");
                await options.AddNode(id, cancellationToken);
                return Results.Ok();
            });

            api.MapGet("/nodes/{node}/overview", async (string node, ISyncFrameworkServer server, CancellationToken cancellationToken) =>
            {
                var found = Node(server, node);
                var deltas = (await found.DeltaStore.GetDeltasAsync("", cancellationToken)).Select(d => new { d.Index, Size = (long)(d.Operation?.Length ?? 0) }).ToList();
                var snapshot = found.Snapshots == null ? null : await found.Snapshots.GetLatestAsync(cancellationToken);
                var coordinator = found.Coordinator;
                return new
                {
                    now = DateTime.UtcNow,
                    store = found.DeltaStore.GetType().Name,
                    deltas = deltas.Count,
                    bytes = deltas.Sum(d => d.Size),
                    lastIndex = deltas.LastOrDefault()?.Index,
                    waiting = coordinator == null ? 0 : (await coordinator.GetConflictsAsync(ConflictStatus.Waiting, 10000, cancellationToken)).Count,
                    purgedIndex = coordinator == null ? null : await coordinator.GetPurgedIndexAsync(cancellationToken),
                    canBuildSnapshot = found.SnapshotBuilder != null,
                    snapshot = snapshot == null ? null : new { snapshot.Index, snapshot.CreatedUtc, snapshot.Size, snapshot.SchemaVersion, newer = deltas.Count(d => string.CompareOrdinal(d.Index, snapshot.Index) > 0) },
                    devices = coordinator == null ? null : (await coordinator.GetDevicesAsync(cancellationToken)).Select(d => new
                    {
                        d.Identity, state = d.State.ToString(), d.LastPushUtc, d.LastFetchUtc, d.Behind, d.SchemaVersion, d.ClockIsWrong, d.ClockDifferenceSeconds, d.BlockedReason, d.ExtendedUntilUtc, d.NeedsSnapshot
                    })
                };
            });

            api.MapGet("/nodes/{node}/conflicts", async (string node, string status, ISyncFrameworkServer server, CancellationToken cancellationToken) =>
            {
                var coordinator = Coordinator(server, node);
                var conflicts = status == "waiting"
                    ? await coordinator.GetConflictsAsync(ConflictStatus.Waiting, 500, cancellationToken)
                    : (await coordinator.GetConflictsAsync(null, 300, cancellationToken)).Where(c => c.Status != ConflictStatus.Waiting).ToList();
                return conflicts.Select(Describe);
            });

            api.MapGet("/nodes/{node}/conflicts/{id}", async (string node, string id, ISyncFrameworkServer server, CancellationToken cancellationToken)
                => await Coordinator(server, node).GetConflictAsync(id, cancellationToken) is SyncConflict conflict ? Results.Ok(Describe(conflict)) : Results.NotFound(new { message = "This conflict does not exist." }));

            api.MapPost("/nodes/{node}/conflicts/{id}/decision", async (string node, string id, DecisionBody body, HttpContext http, ISyncFrameworkServer server) =>
            {
                static ConflictSide Side(string text) => text == "incoming" ? ConflictSide.Incoming : text == "current" ? ConflictSide.Current : throw new ArgumentException("Pick one of the two versions.");
                var decision = new ConflictDecision(Side(body.Side), DecisionKind.Person, Person(http), string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim())
                {
                    Fields = body.Fields?.Select(f => f?.ToDictionary(p => p.Key, p => Side(p.Value))).ToList()
                };
                return Describe(await Coordinator(server, node).ResolveAsync(id, decision));
            });

            // The device is in the body, because its name can have any character.
            api.MapPost("/nodes/{node}/devices/{action}", async (string node, string action, DeviceBody body, HttpContext http, ISyncFrameworkServer server) =>
            {
                var coordinator = Coordinator(server, node);
                if (!(await coordinator.GetDevicesAsync()).Any(d => d.Identity == body.Device))
                    throw new ArgumentException($"There is no device '{body.Device}'.");
                switch (action)
                {
                    case "block": await coordinator.BlockDeviceAsync(body.Device, body.Reason, Person(http)); break;
                    case "unblock": await coordinator.UnblockDeviceAsync(body.Device, Person(http)); break;
                    case "extend": await coordinator.ExtendDeviceAsync(body.Device, DateTime.UtcNow.AddDays(Math.Clamp(body.Days ?? 30, 1, 3650)), Person(http)); break;
                    default: throw new ArgumentException($"'{action}' is not an action.");
                }
                return Results.Ok();
            });

            api.MapPost("/nodes/{node}/snapshot", async (string node, SnapshotBody body, ISyncFrameworkServer server) =>
            {
                var builder = Node(server, node).SnapshotBuilder ?? throw new InvalidOperationException("This node has nothing that makes snapshots. Set its SnapshotBuilder, for example to a SqliteSnapshotBuilder.");
                return await builder.BuildAsync(body?.Rebuild == true);
            });

            api.MapPost("/nodes/{node}/purge", async (string node, PurgeBody body, HttpContext http, ISyncFrameworkServer server) =>
                await Coordinator(server, node).PurgeAsync(body.OlderThanDays is double days ? TimeSpan.FromDays(Math.Max(0, days)) : null, body.DryRun, Person(http), Node(server, node).PurgeArchive));

            api.MapGet("/nodes/{node}/events", async (string node, ISyncFrameworkServer server, CancellationToken cancellationToken)
                => await Coordinator(server, node).GetEventsAsync(200, cancellationToken));

            api.MapGet("/nodes/{node}/policy", (string node, ISyncFrameworkServer server) =>
            {
                var policy = Coordinator(server, node).Policy;
                return new { policy.Name, policy.Version, settings = policy.Explain() };
            });

            api.MapGet("/nodes/{node}/agent", async (string node, HttpContext http, ISyncFrameworkServer server, CancellationToken cancellationToken) =>
            {
                var coordinator = Coordinator(server, node);
                var policy = coordinator.Policy;
                var month = (await coordinator.GetConflictsAsync(null, 5000, cancellationToken)).Where(c => c.CreatedUtc > DateTime.UtcNow.AddDays(-30)).ToList();
                var tables = policy.TableNames.Concat(month.SelectMany(c => c.Items).Select(i => i.Change.Table)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t).ToList();
                return new
                {
                    name = http.RequestServices.GetService<SyncAgentRunner>()?.AgentName,
                    waiting = month.Count(c => c.Status == ConflictStatus.Waiting),
                    rules = month.Count(c => c.Decision?.Kind == DecisionKind.Rule),
                    agent = month.Count(c => c.Decision?.Kind == DecisionKind.Agent),
                    people = month.Count(c => c.Decision?.Kind == DecisionKind.Person),
                    tables = tables.Select(t => new { table = t, rule = DescribeRule(policy.Table(t)), mode = policy.Table(t).Agent.ToString() }),
                    decisions = month.Where(c => c.Decision != null).OrderByDescending(c => c.Decision.DecidedUtc).Take(20).Select(Describe)
                };
            });

            api.MapPost("/nodes/{node}/agent", (string node, AgentBody body, ISyncFrameworkServer server) =>
            {
                if (string.IsNullOrWhiteSpace(body.Table) || !Enum.TryParse<AgentMode>(body.Mode, out var mode) || !Enum.IsDefined(mode))
                    throw new ArgumentException("Say the table, and Off, Propose or Decide.");
                Coordinator(server, node).Policies.SetAgentMode(node, body.Table, mode);
                return Results.Ok();
            });

            // One delta in each line, to keep or to look at.
            api.MapGet("/nodes/{node}/deltas", async (string node, ISyncFrameworkServer server, CancellationToken cancellationToken) =>
            {
                var deltas = (await Node(server, node).DeltaStore.GetDeltasAsync("", cancellationToken)).ToList();
                return Results.Stream(async stream =>
                {
                    await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                    foreach (var delta in deltas)
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new { delta.Index, delta.DeltaId, delta.Identity, delta.Date, content = Encoding.UTF8.GetString(SerializationHelper.DecompressCore(delta.Operation)) }));
                }, "application/x-ndjson", $"{string.Concat(node.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'))}-deltas.ndjson");
            });
        }

        private static string DescribeRule(EffectiveTablePolicy table)
        {
            static string Words(ConflictRule rule, IReadOnlyList<string> preferred) => rule switch
            {
                ConflictRule.KeepCurrent => "the server's value stays",
                ConflictRule.TakeIncoming => "the last value to arrive wins",
                ConflictRule.PreferDevices => $"{string.Join(", ", preferred)} wins",
                _ => "ask"
            };
            var parts = new List<string> { table.MergeDifferentFields ? "Merges different fields" : "Never merges", "same field: " + Words(table.Conflicts, table.PreferDevices) };
            parts.AddRange(table.Fields.Select(f => $"{f.Key}: {Words(f.Value, table.PreferDevices)}"));
            if (table.ClosedWhen.Count > 0)
                parts.Add("closed when " + string.Join(", ", table.ClosedWhen.Select(c => $"{c.Key} is {string.Join(" or ", c.Value)}")));
            return string.Join("; ", parts) + ".";
        }

        private static object Describe(SyncConflict conflict)
        {
            static object Decision(ConflictDecision decision) => decision == null ? null : new
            {
                kind = decision.Kind.ToString(), decision.By, decision.Reason, decision.DecidedUtc, side = decision.Side == ConflictSide.Incoming ? "incoming" : "current",
                fields = decision.Fields?.Select(f => f?.ToDictionary(p => p.Key, p => p.Value == ConflictSide.Incoming ? "incoming" : "current"))
            };
            return new
            {
                conflict.Id, conflict.Device, status = conflict.Status.ToString(), conflict.CreatedUtc, conflict.Late, conflict.Policy, conflict.PolicyVersion,
                decision = Decision(conflict.Decision), proposal = Decision(conflict.Proposal), conflict.AgentNote,
                items = conflict.Items.Select(item =>
                {
                    var names = new List<string>();
                    foreach (var column in item.Change.Columns.Concat(item.Fields.Count > 0 || item.Current == null ? Enumerable.Empty<RowColumn>() : item.Current.Columns))
                        if (!names.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                            names.Add(column.Name);
                    static object Value(List<RowColumn> columns, string name) => columns?.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is RowColumn column ? Text(column.Value) : null;
                    return new
                    {
                        type = item.Type.ToString(), item.Reason, table = item.Change.Table, key = string.Join(" / ", item.Change.Keys.Select(k => Text(k.Value))), operation = item.Change.Operation.ToString(),
                        currentExists = item.CurrentExists, hasCurrent = item.Current != null, hasResult = item.Result != null,
                        // Single fields can be picked when the row exists on both sides.
                        byField = item.CurrentExists && item.Fields.Count > 0,
                        fields = names.Select(n => new { name = n, original = Value(item.Change.Originals, n), incoming = Value(item.Change.Columns, n), current = Value(item.Current?.Columns, n), result = Value(item.Result?.Columns, n) })
                    };
                })
            };
        }

        private static string Text(object value) => value switch
        {
            null => "empty",
            byte[] bytes => $"{bytes.Length} bytes",
            DateTime date => date.ToString(date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            string text => text.Length == 0 ? "empty text" : text.Length > 1000 ? text.Substring(0, 1000) + "…" : text,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }
}
