using BIT.Data.Sync.AspNetCore;
using BIT.Data.Sync.Server;
using SyncFramework.Dashboard;

if (args.Any(a => a is "-h" or "--help" or "-?"))
{
    Console.WriteLine("""
        A SyncFramework server with its console.

          syncframework [--node <name>] [--data <folder>] [--urls <address>]

          --node   Adds a node with this name when it is not there yet
          --data   Where nodes, policies and changes are kept. Default: ./syncframework-data
          --urls   Where it listens. Default: http://localhost:5200

        Devices connect to <address>/sync/. The console is at <address>/.
        Devices need a login when the configuration has SyncDevices; see the README.
        """);
    return;
}

// The settings next to the data, not those of whatever folder the command runs in.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
string folder = Path.GetFullPath(builder.Configuration["data"] ?? "syncframework-data");
builder.Configuration.AddJsonFile(Path.Combine(folder, "appsettings.json"), optional: true).AddEnvironmentVariables().AddCommandLine(args);
if (string.IsNullOrEmpty(builder.Configuration["urls"]))
    builder.WebHost.UseUrls("http://localhost:5200");

var nodes = new ServerNodes(folder);
if (builder.Configuration["node"] is { Length: > 0 } first)
    await nodes.AddAsync(first);

builder.Services.AddSingleton<ISyncFrameworkServer>(nodes.Server);
builder.Services.AddControllers();
builder.Services.AddSyncMaintenance();

// Devices that may sync, for example {"SyncDevices": [{"Identity": "Phone1", "TokenHash": "...", "Nodes": ["Orders"]}]}.
// SyncDeviceToken.Create makes a token and SyncDeviceToken.Hash its hash; the token itself goes to the device only.
var devices = new InMemorySyncDeviceStore();
var configuredDevices = builder.Configuration.GetSection("SyncDevices").GetChildren().ToList();
foreach (var section in configuredDevices)
    devices.Add(section.Get<SyncDevice>()!, section["TokenHash"]!);
if (configuredDevices.Count > 0)
    builder.Services.AddSyncDeviceLogin(devices);

var app = builder.Build();
if (configuredDevices.Count == 0)
    app.Logger.LogWarning("Device login is off: everyone who can reach this server can sync with it. Add SyncDevices to {File} to turn it on.", Path.Combine(folder, "appsettings.json"));
app.Logger.LogInformation("Data is kept in {Folder}", folder);

if (configuredDevices.Count > 0)
    app.UseAuthentication();
app.MapControllers();
// Only for browsers on this computer: the tool has no login for people. An app that has one can add the console with MapSyncConsole.
app.MapSyncConsole("/", o => (o.AllowThisComputer, o.AddNode) = (true, nodes.AddAsync));

app.Run();

public partial class Program;
