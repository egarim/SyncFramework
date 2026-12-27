using BIT.Data.Sync.Client;
using BIT.Data.Sync.EfCore.MySql;
using BIT.Data.Sync.EfCore.Npgsql;
using BIT.Data.Sync.EfCore.SQLite;
using BIT.Data.Sync.EfCore.SqlServer;
using BIT.Data.Sync.EventArgs;
using BIT.Data.Sync.Imp;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySql.EntityFrameworkCore.Extensions;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// The parts of applying a delta that depend on the database, on each supported one. SQL Server, PostgreSQL and MySQL are
    /// skipped without the connection strings that <see cref="AllDatabaseTests"/> uses.
    /// </summary>
    [NonParallelizable]
    [TestFixture("SQLite", DeltaFormat.Sql)]
    [TestFixture("SQLite", DeltaFormat.RowChanges)]
    [TestFixture("SqlServer", DeltaFormat.Sql)]
    [TestFixture("SqlServer", DeltaFormat.RowChanges)]
    [TestFixture("Postgres", DeltaFormat.Sql)]
    [TestFixture("Postgres", DeltaFormat.RowChanges)]
    [TestFixture("MySQL", DeltaFormat.Sql)]
    [TestFixture("MySQL", DeltaFormat.RowChanges)]
    public class EveryDatabaseTests
    {
        private const string NodeId = "Orders";
        private readonly string engine;
        private readonly DeltaFormat format;
        private OrderAppWorld world;
        private MemoryDeltaStore serverStore;
        private SyncFrameworkServer server;
        private IServiceProvider services;
        private IServiceProvider writer;
        private DbContextOptions dataOptions;

        public EveryDatabaseTests(string engine, DeltaFormat format)
        {
            this.engine = engine;
            this.format = format;
        }

        [SetUp]
        public void SetUp()
        {
            string data = null, deltas = null;
            if (engine != "SQLite")
            {
                data = Environment.GetEnvironmentVariable($"{engine}SyncFrameworkTestCnx");
                deltas = Environment.GetEnvironmentVariable($"{engine}SyncFrameworkTestDeltaCnx");
                if (string.IsNullOrWhiteSpace(data) || string.IsNullOrWhiteSpace(deltas))
                    Assert.Ignore($"Set {engine}SyncFrameworkTestCnx and {engine}SyncFrameworkTestDeltaCnx to run this test on {engine}.");
            }

            world = new OrderAppWorld(format);
            writer = null;
            data ??= world.ConnectionString("target-data");
            deltas ??= world.ConnectionString("target-deltas");
            serverStore = new MemoryDeltaStore();
            server = new SyncFrameworkServer(new SyncServerNode(serverStore, null, NodeId));
            services = NewServices("Target", engine, deltas);
            dataOptions = Use(new DbContextOptionsBuilder(), engine, data).Options;

            EfDeltaStore.EnsureDeleted = true;
            using (var context = NewContext())
            {
                context.Database.EnsureDeleted();
                context.Database.EnsureCreated();
            }
            EfDeltaStore.EnsureDeleted = false;
        }

        [TearDown]
        public void TearDown()
        {
            EfDeltaStore.EnsureDeleted = false;
            world?.Dispose();
        }

        [Test]
        public async Task UpdatesAndDeletesAreAppliedAndCounted()
        {
            var order = new Order { Number = "W-1", Status = "Pending", Lines = { new OrderLine { Product = "Coffee", Quantity = 1 }, new OrderLine { Product = "Sugar", Quantity = 2 } } };
            var problems = await ApplyAsync(
                c => c.Add(order),
                c => c.Orders.Single().Status = "Delivered",
                c => c.Remove(c.OrderLines.Single(l => l.Product == "Sugar")));

            Assert.IsEmpty(problems, "every row was there");
            using (var context = NewContext())
            {
                Assert.AreEqual("Delivered", context.Orders.Single().Status);
                Assert.AreEqual("Coffee", context.OrderLines.Single().Product);
            }

            using (var context = NewContext())
            {
                context.EnableDeltaTracking = false;
                context.RemoveRange(context.OrderLines);
                context.RemoveRange(context.Orders);
                context.SaveChanges();
            }
            problems = await ApplyAsync(c => c.Orders.Single().Status = "Cancelled", c => c.Remove(c.OrderLines.Single()));

            Assert.AreEqual(new[] { DeltaProblemReason.RowNotFound, DeltaProblemReason.RowNotFound }, problems.Select(p => p.Reason).ToArray(), "the update and the delete found no row");
        }

        [Test]
        public async Task ADeltaIsAppliedOnceAndAFailedOneLeavesNothing()
        {
            var order = new Order { Number = "W-1", Status = "Pending", Lines = { new OrderLine { Product = "Coffee", Quantity = 1 } } };
            await ApplyAsync(c => c.Add(order));
            var deltas = (await serverStore.GetDeltasAsync("")).ToList();
            using (var context = NewContext())
                await context.DeltaProcessor.ProcessDeltasAsync(deltas, default);

            // The order can be inserted, but its line repeats a key that another order uses.
            var repeated = new Delta(deltas[0]) { DeltaId = Guid.NewGuid().ToString() };
            using (var context = NewContext())
            {
                context.EnableDeltaTracking = false;
                context.RemoveRange(context.OrderLines);
                context.RemoveRange(context.Orders);
                context.SaveChanges();
            }
            using (var context = NewContext())
            {
                context.EnableDeltaTracking = false;
                context.Add(new Order { Number = "Other", Status = "Pending", Lines = { new OrderLine { Id = order.Lines[0].Id, Product = "Tea", Quantity = 1 } } });
                context.SaveChanges();
            }
            using (var context = NewContext())
            {
                var error = Assert.ThrowsAsync<DeltaProcessingException>(() => context.DeltaProcessor.ProcessDeltasAsync(new[] { repeated }, default));
                Assert.AreEqual(repeated.DeltaId, error.Delta.DeltaId);
            }
            using (var context = NewContext())
                Assert.AreEqual("Other", context.Orders.Single().Number, "the order of the failed delta was not kept");
        }

        [Test]
        public async Task EveryKindOfValueArrivesAsItWasSaved()
        {
            var sample = new Sample
            {
                Flag = true, Small = 7, Number = -42, Big = long.MaxValue, Money = 12345.67m, Ratio = 0.1, Reference = Guid.NewGuid(),
                When = new DateTime(2026, 12, 27, 10, 20, 30, DateTimeKind.Utc), Kind = SampleKind.Second, Text = "Café \"ñ\" 'x' \\ 漢字", Data = new byte[] { 0, 1, 255 }
            };
            var problems = await ApplyAsync(c => c.AddRange(sample, new Sample { When = sample.When }), c => { var s = c.Samples.Single(x => x.Id == sample.Id); s.OptionalNumber = 5; s.Text = null; s.Flag = false; });
            Assert.IsEmpty(problems);

            using var context = NewContext();
            Assert.AreEqual(2, context.Samples.Count());
            var actual = context.Samples.Single(s => s.Id == sample.Id);
            Assert.AreEqual((false, (short)7, -42, long.MaxValue, 12345.67m, 0.1, sample.Reference), (actual.Flag, actual.Small, actual.Number, actual.Big, actual.Money, actual.Ratio, actual.Reference));
            Assert.AreEqual((sample.When.Ticks, SampleKind.Second, 5, (string)null), (actual.When.Ticks, actual.Kind, actual.OptionalNumber, actual.Text));
            CollectionAssert.AreEqual(sample.Data, actual.Data);
        }

        [TestCase(DateTimeKind.Unspecified)]
        [TestCase(DateTimeKind.Local)]
        public async Task ADateWithoutTimeZoneKeepsItsWallClock(DateTimeKind kind)
        {
            var before1970 = new DateTime(1969, 7, 20, 20, 17, 40, kind);
            // PostgreSQL has no local dates in its default column type.
            if (engine == "Postgres" && kind == DateTimeKind.Local)
                Assert.Ignore("Not a value that a PostgreSQL column of this model stores.");
            await ApplyAsync(c => c.Add(new Sample { When = before1970 }));

            using var context = NewContext();
            Assert.AreEqual(before1970.Ticks, context.Samples.Single().When.Ticks);
        }

        [Test]
        public async Task AChangeAndItsDeltaAreSavedTogether()
        {
            using (var context = NewContext())
            {
                context.Add(new Customer { Name = "Async", Phone = "1" });
                await context.SaveChangesAsync();
                context.Add(new Customer { Name = "Sync", Phone = "2" });
                context.SaveChanges();
                Assert.AreEqual(2, await context.DeltaStore.GetDeltaCountAsync("", "Target", default), "both deltas left the outbox");

                using (var transaction = context.Database.BeginTransaction())
                {
                    context.Add(new Customer { Name = "Rolled back", Phone = "3" });
                    await context.SaveChangesAsync();
                    transaction.Rollback();
                }
                context.ChangeTracker.Clear();
                using (var transaction = context.Database.BeginTransaction())
                {
                    context.Add(new Customer { Name = "In a transaction", Phone = "4" });
                    await context.SaveChangesAsync();
                    transaction.Commit();
                }
                Assert.IsTrue((await context.PushAsync()).Success);
            }

            Assert.AreEqual(3, (await serverStore.GetDeltasAsync("")).Count());
            var sql = string.Join("", (await serverStore.GetDeltasAsync("")).Select(d => System.Text.Encoding.UTF8.GetString(serverStore.Decompress(d.Operation))));
            StringAssert.DoesNotContain("Rolled back", sql);
            StringAssert.Contains("In a transaction", sql);
        }

        /// <summary>Makes the changes on a SQLite client, one delta each, and pulls them into the database under test.</summary>
        [Test]
        public async Task TheServerKeepsItsDocumentsInTheDeltaDatabase()
        {
            var options = Use(new DbContextOptionsBuilder<DeltaDbContext>(), engine, engine == "SQLite" ? world.ConnectionString("documents") : Environment.GetEnvironmentVariable($"{engine}SyncFrameworkTestDeltaCnx")).Options;
            DeltaDbContext NewDeltaContext() => new DeltaDbContext(options);
            using (var context = NewDeltaContext())
                context.Database.EnsureDeleted();
            // The deltas are there first, as on a server that is updated.
            var deltas = new EfDeltaStore(NewDeltaContext, new EfSequenceService(new YearSequencePrefixStrategy(), NewDeltaContext));
            for (int i = 0; i < 3; i++)
                await deltas.SaveDeltasAsync(new[] { new Delta("Phone", new byte[] { 1 }) });

            var documents = new EfSyncDocumentStore(NewDeltaContext);
            string json = new string('ñ', 20000) + "\"'漢";
            await documents.WriteAsync(new[] { new SyncDocument { Kind = "a", Key = "1", Json = "one" }, new SyncDocument { Kind = "a", Key = "2", Status = "x", Json = json }, new SyncDocument { Kind = "b", Key = "1", Status = "x", Json = "other" } }, default);
            await documents.WriteAsync(new[] { new SyncDocument { Kind = "a", Key = "1", Status = "x", Json = "changed" }, new SyncDocument { Kind = "b", Key = "1" } }, default);
            Assert.AreEqual(("changed", json, (string)null), (await documents.ReadAsync("a", "1", default), await documents.ReadAsync("a", "2", default), await documents.ReadAsync("b", "1", default)));
            var again = new EfSyncDocumentStore(NewDeltaContext);
            Assert.AreEqual(new[] { "1", "2" }, (await again.ListAsync("a", "x", 10, default)).Select(d => d.Key).ToArray(), "the last written first");
            Assert.AreEqual(1, (await again.ListAsync("a", null, 1, default)).Count);

            var all = (await deltas.GetDeltasAsync("")).ToList();
            await deltas.PurgeUpToAsync(all[1].Index, default);
            await deltas.SaveDeltasAsync(new[] { new Delta("Phone", new byte[] { 1 }) });
            var left = (await deltas.GetDeltasAsync("")).ToList();
            Assert.AreEqual(all[2].DeltaId, left[0].DeltaId);
            Assert.Greater(string.CompareOrdinal(left[1].Index, all[2].Index), 0, "the numbers go on");
        }

        [Test]
        public async Task AnUpsertWritesARowWhetherItExistsOrNot()
        {
            if (format == DeltaFormat.Sql)
                Assert.Ignore("Only row changes have it.");
            var id = Guid.NewGuid();
            async Task UpsertAsync(string text, int number)
            {
                RowColumn[] columns =
                {
                    new RowColumn("Flag", true), new RowColumn("Small", (short)1), new RowColumn("Number", number), new RowColumn("OptionalNumber", null), new RowColumn("Big", 5L), new RowColumn("Money", 1.5m), new RowColumn("Ratio", 0.5),
                    new RowColumn("Reference", null), new RowColumn("When", new DateTime(2026, 12, 27, 1, 2, 3, DateTimeKind.Utc)), new RowColumn("Kind", 1), new RowColumn("Text", text), new RowColumn("Data", null)
                };
                var payload = new DeltaPayload { Changes = { new RowChange { Table = "Samples", Operation = RowChangeOperation.Upsert, Keys = { new RowColumn("Id", id) }, Columns = columns.ToList() } } };
                using var context = NewContext();
                await context.DeltaProcessor.ProcessDeltasAsync(new[] { SerializationHelper.CreateDeltaCore("Server", payload) }, default);
            }
            await UpsertAsync("first", 1);
            await UpsertAsync("second", 2);
            using var result = NewContext();
            Assert.AreEqual(("second", 2, SampleKind.Second, 1.5m), result.Samples.AsEnumerable().Select(s => (s.Text, s.Number, s.Kind, s.Money)).Single());
        }

        private async Task<List<DeltaProblemEventArgs>> ApplyAsync(params Action<OrderAppDbContext>[] changes)
        {
            writer ??= NewServices("Writer", "SQLite", world.ConnectionString("writer-deltas"));
            OrderAppDbContext NewWriter()
            {
                var context = new OrderAppDbContext(Use(new DbContextOptionsBuilder(), "SQLite", world.ConnectionString("writer-data")).Options, writer);
                context.Database.EnsureCreated();
                return context;
            }
            foreach (var change in changes)
                using (var context = NewWriter())
                {
                    change(context);
                    await context.SaveChangesAsync();
                }
            using (var context = NewWriter())
                Assert.IsTrue((await context.PushAsync()).Success);

            var problems = new List<DeltaProblemEventArgs>();
            using (var context = NewContext())
            {
                ((DeltaProcessorBase)context.DeltaProcessor).DeltaProblem += (_, e) => problems.Add(e);
                var response = await context.PullAsync();
                Assert.IsTrue(response.Success, response.Message);
            }
            return problems;
        }

        private OrderAppDbContext NewContext()
        {
            var context = new OrderAppDbContext(dataOptions, services);
            _ = context.Model;
            return context;
        }

        private IServiceProvider NewServices(string identity, string engine, string deltas)
        {
            var collection = new ServiceCollection();
            collection.AddEfSynchronization(o => Use(o, engine, deltas), new SyncFrameworkInMemoryClient(server, NodeId), identity,
                new SqliteDeltaGenerator(), new SqlServerDeltaGenerator(), new NpgsqlDeltaGenerator(), new MySqlDeltaGenerator());
            switch (engine)
            {
                case "SQLite": collection.AddEntityFrameworkSqlite(); break;
                case "SqlServer": collection.AddEntityFrameworkSqlServer(); break;
                case "Postgres": collection.AddEntityFrameworkNpgsql(); break;
                case "MySQL": collection.AddEntityFrameworkMySQL(); break;
            }
            collection.AddSingleton(typeof(ISequencePrefixStrategy), new YearSequencePrefixStrategy());
            collection.AddSingleton(typeof(ISequenceService), typeof(EfSequenceService));
            if (format == DeltaFormat.RowChanges)
                collection.AddRowChangeDeltas("1", acceptSqlDeltas: false);
            return collection.BuildServiceProvider();
        }

        private static DbContextOptionsBuilder<DeltaDbContext> Use(DbContextOptionsBuilder<DeltaDbContext> options, string engine, string connectionString)
        {
            Use((DbContextOptionsBuilder)options, engine, connectionString);
            return options;
        }

        private static DbContextOptionsBuilder Use(DbContextOptionsBuilder options, string engine, string connectionString)
        {
            switch (engine)
            {
                case "SqlServer": return options.UseSqlServer(connectionString);
                case "Postgres": return options.UseNpgsql(connectionString);
                case "MySQL": return options.UseMySQL(connectionString);
                default: return options.UseSqlite(connectionString);
            }
        }
    }
}
