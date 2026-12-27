# SyncFramework

A C# library for synchronizing data between databases using [delta encoding](https://en.wikipedia.org/wiki/Delta_encoding).

## Current Version: 10.1.0

**Target Framework:** .NET 10.0

| Component       | Version  |
|-----------------|----------|
| EF Core         | 10.1.0   |
| PostgreSQL      | 10.1.0   |
| MySQL (Oracle)  | 10.1.0   |
| SQLite          | 10.1.0   |
| SQL Server      | 10.1.0   |

---

## How It Works

SyncFramework uses delta-based synchronization to efficiently sync data between databases.

```mermaid
graph TB
    subgraph "Client"
        A[Client Application] --> B[DbContext]
        B --> C[Custom BatchExecutor]
        C -->|Intercept SQL| D[Delta Generator]
        D -->|Store Deltas| E[Delta Store]
        E -->|Push Deltas| F[HTTP Client]
    end
    subgraph "Server"
        F -->|HTTP| G[SyncServer]
        G -->|Store Deltas| H[Server Delta Store]
        H -->|Provide Deltas| G
    end
    subgraph "Other Clients"
        G -->|HTTP| I[Other Clients]
        I -->|Push Deltas| G
    end
    style A fill:#d4f1f9,stroke:#333
    style G fill:#ffcccc,stroke:#333
```

SyncFramework replaces EF Core's internal `BatchExecutor` with a custom one that intercepts generated SQL commands (deltas), stores them, and makes them available for replay on remote databases — even across different database engines.

---

## NuGet Packages

| Package | Description | Link |
|---|---|---|
| `BIT.Data.Sync` | Core interfaces and base classes | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.svg)](https://www.nuget.org/packages/BIT.Data.Sync/) |
| `BIT.Data.Sync.AspNetCore` | Sync server over HTTP, device login, maintenance | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.AspNetCore.svg)](https://www.nuget.org/packages/BIT.Data.Sync.AspNetCore/) |
| `BIT.Data.Sync.Console` | Console for a sync server | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.Console.svg)](https://www.nuget.org/packages/BIT.Data.Sync.Console/) |
| `SyncFramework.Server` | Server with its console, as a `dotnet tool` | [![NuGet](https://img.shields.io/nuget/v/SyncFramework.Server.svg)](https://www.nuget.org/packages/SyncFramework.Server/) |
| `BIT.Data.Sync.EfCore` | EF Core implementation | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.EfCore.svg)](https://www.nuget.org/packages/BIT.Data.Sync.EfCore/) |
| `BIT.Data.Sync.EfCore.Npgsql` | PostgreSQL support | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.EfCore.Npgsql.svg)](https://www.nuget.org/packages/BIT.Data.Sync.EfCore.Npgsql/) |
| `BIT.Data.Sync.EfCore.MySql` | MySQL support (official Oracle driver) | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.EfCore.MySql.svg)](https://www.nuget.org/packages/BIT.Data.Sync.EfCore.MySql/) |
| `BIT.Data.Sync.EfCore.Sqlite` | SQLite support | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.EfCore.Sqlite.svg)](https://www.nuget.org/packages/BIT.Data.Sync.EfCore.Sqlite/) |
| `BIT.Data.Sync.EfCore.SqlServer` | SQL Server support | [![NuGet](https://img.shields.io/nuget/v/BIT.Data.Sync.EfCore.SqlServer.svg)](https://www.nuget.org/packages/BIT.Data.Sync.EfCore.SqlServer/) |

---

## Getting Started

### 1. Install the package for your database

```bash
dotnet add package BIT.Data.Sync.EfCore.SqlServer   # SQL Server
dotnet add package BIT.Data.Sync.EfCore.Sqlite       # SQLite
dotnet add package BIT.Data.Sync.EfCore.Npgsql       # PostgreSQL
dotnet add package BIT.Data.Sync.EfCore.MySql        # MySQL (Oracle)
```

### 2. Register services

```csharp
var services = new ServiceCollection();
// The base address ends at the controller's route (here SyncController → /sync/); the client appends Push, Fetch and HandShake.
var httpClient = new HttpClient { BaseAddress = new Uri("https://your-sync-server/sync/") };

services.AddSyncFrameworkForSQLite(
    connectionString: "Data Source=deltas.db;",
    httpClient: httpClient,
    serverNodeId: "MemoryDeltaStore1",
    identity: "my-client-id",
    new SqliteDeltaGenerator(),
    new SqlServerDeltaGenerator()
);

var serviceProvider = services.BuildServiceProvider();
```

### 3. Use `SyncFrameworkDbContext`

```csharp
var options = new DbContextOptionsBuilder().UseSqlite("Data Source=myapp.db;").Options;
var ctx = new MyDbContext(options, serviceProvider);
await ctx.Database.EnsureCreatedAsync();
```

### 4. Push, Pull, Fetch

```csharp
await ctx.PushAsync();   // send local deltas to server
await ctx.PullAsync();   // fetch + apply server deltas locally
await ctx.FetchAsync();  // fetch deltas without applying
```

### 5. Implement a SyncServer

```csharp
// Program.cs / Startup.cs
services.AddSyncServerWithMemoryNode("MemoryDeltaStore1");
```

```csharp
// SyncController.cs
[ApiController]
[Route("sync")]
public class SyncController : SyncControllerBase
{
    public SyncController(ILogger<SyncControllerBase> logger, ISyncFrameworkServer server)
        : base(logger, server) { }
}
```


### Device login

Without it, a sync server accepts everyone who can reach it. Turn it on before you publish one, and use HTTPS.

With one token per device:

```csharp
// Once per device. The token goes to the device, the hash stays on the server.
string token = SyncDeviceToken.Create();
string hash = SyncDeviceToken.Hash(token);

// Server
builder.Services.AddSyncDeviceLogin(new InMemorySyncDeviceStore()   // or your own ISyncDeviceStore
    .Add(new SyncDevice { Identity = "Phone1", Nodes = { "Orders" } }, hash));

// Device
var client = new SyncFrameworkHttpClient("https://example.com/sync/", "Orders");
client.SetDeviceToken(token);
```

With the login of your own application, such as JWT, call `AddSyncAccessControl()`, put the claims of `SyncClaims` into the token, and call `UseAuthentication()` before `MapControllers()`.

Either way a device can only push and fetch as itself, on its own nodes. A refused device gets a response with `AccessDenied`, and its changes stay in its delta store.

### Send row changes instead of SQL

By default a delta carries SQL text for each configured database. Row changes (delta format 2) carry only the data, so any supported database can apply them, a server can check them, and no delta generators are needed:

```csharp
services.AddSyncFrameworkForSQLite(deltaConnectionString, httpClient, "Orders", "Phone1");
services.AddRowChangeDeltas(schemaVersion: "1");
```

1. Update every client to a version that reads format 2. Clients read both formats.
2. Call `AddRowChangeDeltas` on every client.
3. When no old deltas are left to pull, refuse SQL: `acceptSqlDeltas: false` on the clients, and `node.Guards.Add(new RowChangesOnlyGuard())` on the server.

Create keys on the device, such as a `Guid`. Auto-increment keys collide between offline devices, and SQL Server refuses a row that brings its own.

### Conflicts, policies and devices

A `SyncCoordinator` checks every push before it is stored. After a device pushed and pulled, it has the same data as the others, also while one of its changes waits for a decision. It needs row changes (`AddRowChangeDeltas`, above).

```csharp
var policies = SyncPolicies.FromFile("policies.json");

var node = EfSyncServerNode.Create("Orders", o => o.UseNpgsql(connectionString), new SyncCoordinatorOptions
{
    Policies = policies,
    References = SyncReferences.FromModel(appDbContext.Model),   // so an order without its customer is found
});
builder.Services.AddSyncServerWithNodes(node);
```

| It finds | What happens |
|---|---|
| Two devices changed different fields of a row | Both are kept |
| Two devices changed the same field | The rule of the field or table decides: `Ask`, `KeepCurrent`, `TakeIncoming` or `PreferDevices` |
| A change of a deleted row, a delete of a changed row | The same rules |
| A delete of a row in use, a duplicate key, a missing related row | Waits for a decision, or for the missing row |
| A change to a closed record, for example `Status` = `Invoiced` | `ClosedWhen` and `ClosedChanges` |
| Work of a device that was away for too long | Taken where nobody else changed anything. It never wins by a rule |

One policy is shared by all nodes, and some nodes can have a special one that lists only what is different:

```json
{
  "Shared": { "LateAfterDays": 7, "ExpiredAfterDays": 30, "Tables": { "Orders": { "Conflicts": "Ask", "Fields": { "Status": "PreferDevices" }, "PreferDevices": ["Desks"] } } },
  "Special": { "Field sales": { "ExpiredAfterDays": 60 } },
  "Nodes": { "Van 1": "Field sales" }
}
```

The console shows each setting with its source. From code: `coordinator.GetConflictsAsync`, `ResolveAsync`, `GetDevicesAsync`, `BlockDeviceAsync`, `ExtendDeviceAsync`, `Policy.Explain()`.

Sync quantities as movements, not as totals: two phones that each sell one unit write two rows of -1, which never conflict.

One server process handles a node at a time.

### Start devices from a snapshot

A new device can start from a finished SQLite database instead of every change ever made:

```csharp
// Server
node.Snapshots = new FileSyncSnapshotStore("snapshots/orders");
node.SnapshotBuilder = new SqliteSnapshotBuilder(node, "snapshots/orders-work", (options, services) => new AppDbContext(options, services), schemaVersion: "1");
builder.Services.AddSyncMaintenance();   // keeps the snapshot current

// Device
var result = await context.InitializeAsync();
```

`InitializeAsync` sends the changes of the device first, continues broken downloads, and keeps a backup until the new database works. A device that can catch up only pulls. With `PurgeAfterDays` in the policy, the server also removes deltas that every active device and the snapshot have.

### Let an agent help with conflicts

An agent can look at what no rule settles. It only picks one of the two versions, for the row or for single fields, so it cannot write anything else. A person approves its proposals unless the policy of the table says `"Agent": "Decide"`.

```csharp
builder.Services.AddSyncAgent(new PromptSyncAgent("my-model", async (system, message, cancellationToken) =>
{
    var answer = await myModelClient.AskAsync(system, message, cancellationToken);   // any provider
    return (answer.Text, $"{answer.Tokens} tokens");
}), new SyncAgentOptions { Instructions = "A delivered order is never cancelled." });
builder.Services.AddSyncMaintenance();
```

The values of the rows in conflict are sent to the model that you connect. Tables are off until a policy or the console turns them on.

### Which tables a device may write

With device login on, and clients that write row changes (`AddRowChangeDeltas`), a node can check what each device changes:

```csharp
var rules = new TableWriteRules();
rules.ForGroup("Phones")
    .Allow("Orders", TableOperations.Insert | TableOperations.Update)
    .Allow("OrderLines", TableOperations.Insert)
    .Allow("StockMovements", TableOperations.Insert);
rules.ForDevice("Office").AllowEverything();

node.Guards.Add(rules);
```

What no rule allows is refused, the whole delta or nothing. The push still succeeds, so one refused change does not hold back the others; the response lists it in `RefusedDeltas` with the reason.

### In-process server (tests, simulations)

The server needs no HTTP. `SyncFrameworkInMemoryClient` talks to an `ISyncFrameworkServer` in the same process and behaves like the HTTP client:

```csharp
var server = new SyncFrameworkServer(new SyncServerNode(new MemoryDeltaStore(), null, "node1"));

var a = new SimpleDatabase("A", new SyncFrameworkInMemoryClient(server, "node1"));
var b = new SimpleDatabase("B", new SyncFrameworkInMemoryClient(server, "node1"));

await a.Add(new SimpleDatabaseRecord { Key = Guid.NewGuid(), Text = "Hello" });
await a.PushAsync();
await b.PullAsync();   // b now has "Hello"
```

---

## Console

Conflicts, devices, snapshots, the agent, policies and history of a sync server, in the browser.

![Conflicts, with sample data](docs/screenshots/console-conflicts.png)
![Nodes, with sample data](docs/screenshots/console-nodes.png)

**In your own server**, with the login that it has:

```bash
dotnet add package BIT.Data.Sync.Console
```

```csharp
app.MapSyncConsole("/sync-console").RequireAuthorization("Administrators");
```

Without `RequireAuthorization` it answers only during development, on the computer that it runs on.

**As a tool**, a complete server with the console, for trying things out or for a small installation:

```bash
dotnet tool install -g SyncFramework.Server
syncframework --node Orders
# Devices: http://localhost:5200/sync/   Console: http://localhost:5200/
```

It keeps its nodes, policies and changes in `./syncframework-data`. Its console answers only browsers on the same computer, so do not put it behind a proxy. Devices need a login when `appsettings.json` in that folder has `SyncDevices`.

---

## Documentation

### Blog Series
1. [Data Synchronization in a Few Words](https://www.jocheojeda.com/2021/10/10/data-synchronization-in-a-few-words/)
2. [Parts of a Synchronization Framework](https://www.jocheojeda.com/2021/10/10/parts-of-a-synchronization-framework/)
3. [Let's Write a Synchronization Framework in C#](https://www.jocheojeda.com/2021/10/11/lets-write-a-synchronization-framework-in-c/)
4. [Synchronization Framework Base Classes](https://www.jocheojeda.com/2021/10/12/synchronization-framework-base-classes/)
5. [Planning the First Implementation](https://www.jocheojeda.com/2021/10/12/planning-the-first-implementation/)
6. [Testing the First Implementation (Video)](https://youtu.be/l2-yPlExSrg)
7. [Adding Network Support](https://www.jocheojeda.com/2021/10/17/syncframework-adding-network-support/)

### Additional Resources
- [Database Testing Documentation](src/Tests/BIT.Data.Sync.EfCore.Tests/AllDatabaseTests.md)
- [API Reference](https://syncframework.jocheojeda.com/api/)
- [Playground](https://syncframework.jocheojeda.com/)

---

## Changelog

All notable changes are documented in **[CHANGELOG.md](./CHANGELOG.md)**, following the [Keep a Changelog](https://keepachangelog.com/en/1.0.0/) format.

### Contributing to the changelog

When opening a PR or making a commit that changes behavior:

1. Add an entry under the `[Unreleased]` section at the top of `CHANGELOG.md`
2. Use the appropriate category:
   - **Added** — new features
   - **Changed** — changes to existing behavior
   - **Deprecated** — soon-to-be removed features
   - **Removed** — removed features
   - **Fixed** — bug fixes
   - **Security** — vulnerability fixes
   - **Breaking Changes** — changes that break backward compatibility
3. On release, rename `[Unreleased]` to the version number and date, e.g. `[10.1.0] — 2026-05-01`

**Example entry:**
```markdown
## [Unreleased]

### Added
- `IDeltaStore.PurgeAsync` — bulk delete deltas older than a given date

### Fixed
- The console now handles empty delta stores without crashing
```

---

## Project Templates

```bash
dotnet new install BIT.Data.Sync.Templates
dotnet new SyncServer -o MySyncServer
```
