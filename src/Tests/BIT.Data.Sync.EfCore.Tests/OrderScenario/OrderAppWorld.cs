using BIT.Data.Sync.Client;
using BIT.Data.Sync.EfCore.SQLite;
using BIT.Data.Sync.Imp;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// One server, an office client and three phones, each with its own SQLite files, all in this process.
    /// </summary>
    public sealed class OrderAppWorld : IDisposable
    {
        private const string NodeId = "Orders";
        private readonly bool ensureDeletedBefore;
        private readonly string folder;

        public OrderAppWorld(DeltaFormat format, Func<Func<DeltaDbContext>, ISequenceService> serverSequence = null, SyncCoordinatorOptions coordination = null)
        {
            // Other tests turn this static switch on; here it would erase a device's deltas whenever its store is created.
            ensureDeletedBefore = EfDeltaStore.EnsureDeleted;
            EfDeltaStore.EnsureDeleted = false;

            folder = Path.Combine(Path.GetTempPath(), "SyncFrameworkOrders_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            var serverOptions = new DbContextOptionsBuilder<DeltaDbContext>().UseSqlite(ConnectionString("server-deltas")).Options;
            NewServerContext = () => new DeltaDbContext(serverOptions);
            serverSequence ??= factory => new EfSequenceService(new YearSequencePrefixStrategy(), factory);
            ServerStore = new EfDeltaStore(NewServerContext, serverSequence(NewServerContext));
            ServerNode = new SyncServerNode(ServerStore, null, NodeId);
            if (coordination != null)
            {
                using (var model = new Device("Model", format, ConnectionString("model-data"), ConnectionString("model-deltas"), new UnreliableConnection(null)).NewContext())
                    coordination.References = SyncReferences.FromModel(model.Model);
                NewCoordinator = documents => new SyncCoordinator(NodeId, ServerStore, documents, coordination);
                ServerNode.Coordinator = NewCoordinator(new EfSyncDocumentStore(NewServerContext));
            }
            var server = new SyncFrameworkServer(ServerNode);

            NewDevice = name => new Device(name, format, ConnectionString(name + "-data"), ConnectionString(name + "-deltas"),
                new UnreliableConnection(new SyncFrameworkInMemoryClient(server, NodeId)
                {
                    Device = new SyncDevice { Identity = name, Groups = { name.StartsWith("Phone") ? "Phones" : "Desks" } }
                }));
            Office = NewDevice("Office");
            Phones = new[] { NewDevice("Phone1"), NewDevice("Phone2"), NewDevice("Phone3") };
        }

        public Func<DeltaDbContext> NewServerContext { get; }

        /// <summary>Makes another coordinator for the same node, as a server does when it starts again.</summary>
        public Func<ISyncDocumentStore, SyncCoordinator> NewCoordinator { get; }

        public SyncCoordinator Coordinator => ServerNode.Coordinator;

        public string PathOf(string name) => Path.Combine(folder, name);

        /// <summary>Makes a device that was never connected.</summary>
        public Func<string, Device> NewDevice { get; }
        public EfDeltaStore ServerStore { get; }
        public SyncServerNode ServerNode { get; }
        public Device Office { get; }
        public IReadOnlyList<Device> Phones { get; }
        public IEnumerable<Device> Devices => new[] { Office }.Concat(Phones);

        /// <summary>
        /// Every device pushes, then every device pulls. Returns the errors, each with the name of its device.
        /// </summary>
        public async Task<List<string>> SyncEveryoneAsync()
        {
            var errors = new List<string>();
            foreach (var device in Devices)
                errors.AddRange(await device.TryAsync(device.PushAsync));
            foreach (var device in Devices)
                errors.AddRange(await device.TryAsync(device.PullAsync));
            return errors;
        }

        public void Dispose()
        {
            EfDeltaStore.EnsureDeleted = ensureDeletedBefore;
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }

        /// <summary>A SQLite file that is deleted with this world.</summary>
        public string ConnectionString(string name) => $"Data Source={Path.Combine(folder, name + ".db")}";
    }

    /// <summary>
    /// A client with its own data and delta databases. Every operation uses a new context, as after an app restart.
    /// </summary>
    public sealed class Device
    {
        private readonly string dataConnectionString;
        private readonly string deltasConnectionString;
        private readonly IServiceProvider services;
        private int lastOrder;

        public Device(string name, DeltaFormat format, string dataConnectionString, string deltasConnectionString, UnreliableConnection connection)
        {
            Name = name;
            Connection = connection;
            this.dataConnectionString = dataConnectionString;
            this.deltasConnectionString = deltasConnectionString;

            var collection = new ServiceCollection();
            collection.AddEfSynchronization(o => o.UseSqlite(deltasConnectionString), connection, name, new SqliteDeltaGenerator());
            collection.AddEntityFrameworkSqlite();
            collection.AddSingleton(typeof(ISequencePrefixStrategy), new YearSequencePrefixStrategy());
            collection.AddSingleton(typeof(ISequenceService), typeof(EfSequenceService));
            if (format == DeltaFormat.RowChanges)
                collection.AddRowChangeDeltas("1", acceptSqlDeltas: false);
            services = collection.BuildServiceProvider();

            using var context = NewContext();
            context.Database.EnsureCreated();
        }

        public string Name { get; }
        public UnreliableConnection Connection { get; }

        public OrderAppDbContext NewContext()
        {
            var context = new OrderAppDbContext(new DbContextOptionsBuilder().UseSqlite(dataConnectionString).Options, services);
            // The delta store and the sync client are set when the context is configured, which happens on first use.
            _ = context.Model;
            return context;
        }

        public async Task ChangeAsync(Action<OrderAppDbContext> change)
        {
            using var context = NewContext();
            change(context);
            await context.SaveChangesAsync();
        }

        /// <summary>Takes an order with one line, and one stock movement, per product.</summary>
        public async Task<Order> TakeOrderAsync(params string[] products)
        {
            var order = new Order { Number = $"{Name}-{++lastOrder:D4}", Status = "Pending" };
            order.Lines.AddRange(products.Select(p => new OrderLine { Product = p, Quantity = 1 }));
            await ChangeAsync(context =>
            {
                context.Add(order);
                context.AddRange(products.Select(p => new StockMovement { Product = p, Quantity = -1 }));
            });
            return order;
        }

        public Task SetStatusAsync(Guid orderId, string status) => ChangeAsync(c => c.Orders.Single(o => o.Id == orderId).Status = status);

        public async Task<string> PushAsync()
        {
            using var context = NewContext();
            var response = await context.PushAsync();
            return response.Success ? null : response.Message;
        }

        public async Task<string> PullAsync()
        {
            using var context = NewContext();
            var response = await context.PullAsync();
            return response.Success ? null : response.Message;
        }

        /// <summary>Runs a push or pull as an app would: an error is reported and the app goes on.</summary>
        public async Task<string[]> TryAsync(Func<Task<string>> operation)
        {
            string error;
            try
            {
                error = await operation();
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
            }
            return error == null ? Array.Empty<string>() : new[] { $"{Name}: {error}" };
        }

        public void ExecuteOnData(string sql) => Execute(dataConnectionString, sql);

        public void ExecuteOnDeltas(string sql) => Execute(deltasConnectionString, sql);

        /// <summary>Every row of the database as text, to compare devices and to read in a failure.</summary>
        public string Dump()
        {
            using var context = NewContext();
            var text = new StringBuilder();
            foreach (var c in context.Customers.AsNoTracking().AsEnumerable().OrderBy(c => c.Id))
                text.AppendLine($"Customer {c.Id} {c.Name} {c.Phone}");
            foreach (var o in context.Orders.AsNoTracking().AsEnumerable().OrderBy(o => o.Number).ThenBy(o => o.Id))
                text.AppendLine($"Order {o.Number} {o.Id} {o.Status} {o.CustomerId}");
            foreach (var l in context.OrderLines.AsNoTracking().AsEnumerable().OrderBy(l => l.Id))
                text.AppendLine($"Line {l.Id} of {l.OrderId} {l.Product} {l.Quantity}");
            foreach (var s in context.StockMovements.AsNoTracking().AsEnumerable().OrderBy(s => s.Id))
                text.AppendLine($"Stock {s.Id} {s.Product} {s.Quantity}");
            return text.ToString();
        }

        private static void Execute(string connectionString, string sql)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }
}
