using BIT.Data.Sync.EfCore.Data;
using BIT.Data.Sync.EventArgs;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>Deltas in format 2 (issue #50): what they carry and what a database refuses to do with them.</summary>
    [NonParallelizable]
    public class RowChangeDeltaTests
    {
        private OrderAppWorld world;

        [SetUp]
        public void SetUp() => world = new OrderAppWorld(DeltaFormat.RowChanges);

        [TearDown]
        public void TearDown() => world?.Dispose();

        [Test]
        public async Task ADeltaTellsWhatChangedAndWhatTheDeviceKnew()
        {
            var order = await world.Phones[0].TakeOrderAsync("Coffee");
            await world.SyncEveryoneAsync();
            string seen = (await world.ServerStore.GetDeltasAsync("")).Single().Index;

            await world.Office.SetStatusAsync(order.Id, "Confirmed");
            Assert.IsNull(await world.Office.PushAsync());

            var delta = (await world.ServerStore.GetDeltasAsync(seen)).Single();
            Assert.IsTrue(DeltaPayload.TryRead(delta, out var payload));
            Assert.AreEqual(("1", seen), (payload.SchemaVersion, payload.LastSeenIndex));
            var change = payload.Changes.Single();
            Assert.AreEqual(("Orders", RowChangeOperation.Update), (change.Table, change.Operation));
            Assert.AreEqual(order.Id, change.Keys.Single().Value);
            Assert.AreEqual(new RowColumn("Status", "Confirmed"), change.Columns.Single());
            Assert.AreEqual(new RowColumn("Status", "Pending"), change.Originals.Single());
            StringAssert.DoesNotContain("UPDATE ", Encoding.UTF8.GetString(SerializationHelper.DecompressCore(delta.Operation)), "no SQL");
        }

        [Test]
        public void ADeltaWithSqlIsRefused()
        {
            var sql = new List<ModificationCommandData>
            {
                new ModificationCommandData(new List<Parameters>(), new List<EfSqlCommandData> { new EfSqlCommandData("INSERT INTO Customers (Id, Name) VALUES ('x', 'x')", "Sqlite") }, 1, "Sqlite")
            };
            var error = Refused(new Delta("Phone1", SerializationHelper.CompressCore(SerializationHelper.SerializeCore(sql))));
            StringAssert.Contains("SQL text", error.Message);
        }

        [Test]
        public void OnlyTablesAndColumnsOfTheModelCanBeChanged()
        {
            var id = new RowColumn("Id", Guid.NewGuid());
            StringAssert.Contains("not part of the model", Refused(Insert("BitSyncOutbox", id)).Message);
            StringAssert.Contains("not part of the model", Refused(Insert("Customers\" (Id) VALUES ('x'); --", id)).Message);
            StringAssert.Contains("has no column", Refused(Insert("Customers", id, new RowColumn("Phone\" = '1', \"Name", "x"))).Message);
        }

        [Test]
        public async Task AnUpdateOrDeleteMustNameItsRow()
        {
            await world.Office.ChangeAsync(c => c.AddRange(new Customer { Name = "Ana", Phone = "1" }, new Customer { Name = "Luis", Phone = "1" }));
            var everyoneWithPhone1 = new List<RowColumn> { new RowColumn("Phone", "1") };

            foreach (var operation in new[] { RowChangeOperation.Update, RowChangeOperation.Delete })
                StringAssert.Contains("primary key", Refused(new RowChange { Table = "Customers", Operation = operation, Keys = everyoneWithPhone1, Columns = { new RowColumn("Name", "x") } }).Message);

            using var office = world.Office.NewContext();
            CollectionAssert.AreEquivalent(new[] { "Ana", "Luis" }, office.Customers.Select(c => c.Name));
        }

        [TestCase("{\"format\":\"bit.delta/3\",\"body\":{\"changes\":[]}}")]
        [TestCase("{\"format\":\"bit.delta/2\"}")]
        [TestCase("{\"format\":\"bit.delta/2\",\"body\":{}}")]
        [TestCase("{\"format\":\"bit.delta/2\",\"body\":{\"changes\":[]},\"sql\":\"x\"}")]
        [TestCase("{\"format\":\"bit.delta/2\",\"body\":{\"changes\":[],\"schemaVersion\":1}}")]
        [TestCase("{")]
        public void AMalformedPayloadIsRefused(string json)
        {
            var error = Refused(new Delta("Phone1", SerializationHelper.CompressCore(Encoding.UTF8.GetBytes(json))));
            Assert.IsInstanceOf<RowChangeSerializationException>(error.InnerException);
        }

        [Test]
        public void EverythingInAPayloadSurvivesSerialization()
        {
            var payload = new DeltaPayload
            {
                SchemaVersion = "7", LastSeenIndex = "20260000000003", PreviousHash = "h", KeyId = "k", Signature = "s",
                Changes = { new RowChange { Table = "Orders", Operation = RowChangeOperation.Update, Keys = { new RowColumn("Id", 1) }, Columns = { new RowColumn("Status", null) }, Originals = { new RowColumn("Status", "x") } } }
            };

            Assert.IsTrue(DeltaPayload.TryRead(payload.Serialize(), out var read));

            Assert.AreEqual(("7", "20260000000003", "h", "k", "s"), (read.SchemaVersion, read.LastSeenIndex, read.PreviousHash, read.KeyId, read.Signature));
            Assert.AreEqual(payload.Changes.Single(), read.Changes.Single());
        }

        private static RowChange Insert(string table, params RowColumn[] columns)
            => new RowChange { Table = table, Operation = RowChangeOperation.Insert, Columns = columns.ToList() };

        private DeltaProcessingException Refused(RowChange change)
            => Refused(new Delta("Phone1", SerializationHelper.CompressCore(new DeltaPayload { Changes = { change } }.Serialize())));

        private DeltaProcessingException Refused(IDelta delta)
        {
            using var office = world.Office.NewContext();
            return Assert.ThrowsAsync<DeltaProcessingException>(() => office.DeltaProcessor.ProcessDeltasAsync(new[] { delta }, default));
        }
    }
}
