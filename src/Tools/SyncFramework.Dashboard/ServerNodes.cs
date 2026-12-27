using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncFramework.Dashboard;

/// <summary>A node as it is in nodes.json.</summary>
public sealed class NodeSettings
{
    public string Id { get; set; } = "";

    /// <summary>The file of its deltas, in the data folder.</summary>
    public string File { get; set; } = "";

    /// <summary>How its tables point to each other, so that a missing customer of an order is found.</summary>
    public List<TableReference>? References { get; set; }
}

/// <summary>
/// The nodes of this server, in one folder: nodes.json, policies.json, and a SQLite database for each node.
/// </summary>
public sealed class ServerNodes
{
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    private readonly string folder;
    private readonly List<NodeSettings> settings;
    private readonly SemaphoreSlim gate = new(1, 1);

    public ServerNodes(string folder)
    {
        this.folder = folder;
        Directory.CreateDirectory(folder);
        Policies = SyncPolicies.FromFile(Path.Combine(folder, "policies.json"));
        settings = System.IO.File.Exists(ListPath) ? JsonSerializer.Deserialize<List<NodeSettings>>(System.IO.File.ReadAllText(ListPath), json)! : [];
        Server = new SyncFrameworkServer(settings.Select(Open).ToArray<IServerSyncEndpoint>());
    }

    private string ListPath => Path.Combine(folder, "nodes.json");

    public SyncPolicies Policies { get; }

    public SyncFrameworkServer Server { get; }

    public async Task AddAsync(string id, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (settings.Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                return;
            // A name of its own: two ids can differ only in characters that a file cannot have.
            string name = string.Concat(id.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'));
            string file = name + ".db";
            for (int i = 2; System.IO.File.Exists(Path.Combine(folder, file)); i++)
                file = $"{name}-{i}.db";
            var added = new NodeSettings { Id = id, File = file };
            var node = Open(added);
            settings.Add(added);
            await System.IO.File.WriteAllTextAsync(ListPath + ".new", JsonSerializer.Serialize(settings, json), cancellationToken);
            System.IO.File.Move(ListPath + ".new", ListPath, true);
            Server.RegisterNodeAsync(node);
        }
        finally
        {
            gate.Release();
        }
    }

    private SyncServerNode Open(NodeSettings node)
    {
        string connection = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, node.File) }.ToString();
        return EfSyncServerNode.Create(node.Id, o => o.UseSqlite(connection), new SyncCoordinatorOptions { Policies = Policies, References = node.References });
    }
}
