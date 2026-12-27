using BIT.Data.Sync.EfCore.Data;
using BIT.Data.Sync.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>Phones that take orders, and may not change anything else (issue #51).</summary>
    [NonParallelizable]
    public class TablePermissionTests
    {
        private OrderAppWorld world;

        [SetUp]
        public void SetUp()
        {
            world = new OrderAppWorld(DeltaFormat.RowChanges);
            var rules = new TableWriteRules();
            rules.ForGroup("Phones")
                .Allow("Orders", TableOperations.Insert | TableOperations.Update)
                .Allow("OrderLines", TableOperations.Insert)
                .Allow("StockMovements", TableOperations.Insert);
            rules.ForDevice("Office").AllowEverything();
            world.ServerNode.Guards.Add(rules);
        }

        [TearDown]
        public void TearDown() => world?.Dispose();

        [Test]
        public async Task APhoneTakesOrdersButCannotChangeACustomer()
        {
            var customer = new Customer { Name = "Ana", Phone = "1" };
            await world.Office.ChangeAsync(c => c.Add(customer));
            Assert.IsEmpty(await world.SyncEveryoneAsync());

            var phone = world.Phones[0];
            var before = await phone.TakeOrderAsync("Coffee");
            await phone.ChangeAsync(c => c.Customers.Single().Phone = "666");
            var after = await phone.TakeOrderAsync("Sugar");
            await phone.SetStatusAsync(before.Id, "Delivered");
            using (var context = phone.NewContext())
            {
                var response = await context.PushAsync();
                Assert.IsTrue(response.Success, response.Message);
                Assert.AreEqual(3, response.ProcessedDeltasIds.Count, "the changes around the refused one are accepted");
                var refused = response.RefusedDeltas.Single();
                Assert.AreEqual("This device may not update rows of 'Customers'.", refused.Reason);
                Assert.IsNotNull(await context.DeltaStore.GetDeltaAsync(refused.DeltaId, default), "the device can find what was refused");
                Assert.AreEqual("Nothing to send", (await context.PushAsync()).Message, "and does not send it for ever");
            }

            Assert.IsEmpty(await world.Office.TryAsync(world.Office.PullAsync));
            using var office = world.Office.NewContext();
            Assert.AreEqual("1", office.Customers.Single().Phone);
            Assert.AreEqual("Delivered", office.Orders.Single(o => o.Id == before.Id).Status);
            Assert.IsTrue(office.Orders.Any(o => o.Id == after.Id));
        }

        [Test]
        public async Task OneForbiddenRowRefusesTheWholeDelta()
        {
            var phone = world.Phones[0];
            await phone.ChangeAsync(c =>
            {
                c.Add(new Order { Number = "1", Status = "Pending" });
                c.Add(new Customer { Name = "Luis", Phone = "2" });
            });

            Assert.IsNull(await phone.PushAsync());

            Assert.IsEmpty(await world.ServerStore.GetDeltasAsync(""));
        }

        [Test]
        public async Task AnAllowedTableIsNotAllowedForEveryOperation()
        {
            var phone = world.Phones[0];
            await phone.TakeOrderAsync("Coffee");
            await phone.ChangeAsync(c => c.Remove(c.StockMovements.Single()));
            using var context = phone.NewContext();
            var response = await context.PushAsync();
            Assert.AreEqual("This device may not delete rows of 'StockMovements'.", response.RefusedDeltas.Single().Reason);
        }

        [Test]
        public void WhatCannotBeCheckedIsRefused()
        {
            var phone = new SyncDevice { Identity = "Phone1", Groups = { "Phones" } };
            var office = new SyncDevice { Identity = "Office" };
            var stranger = new SyncDevice { Identity = "Tablet" };
            var guard = world.ServerNode.Guards.Single();
            Delta Of(byte[] data) => new Delta("x", SerializationHelper.CompressCore(data));
            var order = Of(new DeltaPayload { Changes = { new RowChange { Table = "dbo.Orders", Operation = RowChangeOperation.Insert, Keys = { new RowColumn("Id", 1) } } } }.Serialize());
            var sql = Of(SerializationHelper.SerializeCore(new List<ModificationCommandData>()));

            Assert.IsNull(guard.Check(order, phone), "a schema does not matter for a rule without one");
            Assert.IsNotNull(guard.Check(order, stranger), "a device without rules may write nothing");
            StringAssert.Contains("format 2", guard.Check(sql, office));
            Assert.IsNotNull(guard.Check(Of(Encoding.UTF8.GetBytes("{\"format\":\"bit.delta/2\"}")), office));
            Assert.IsNotNull(guard.Check(new Delta("x", new byte[] { 1, 2, 3 }), office));
            StringAssert.Contains("format 2", new RowChangesOnlyGuard().Check(sql, office));
            Assert.IsNull(new RowChangesOnlyGuard().Check(order, stranger));
        }

        [Test]
        public void ARuleWithASchemaCoversOnlyThatSchema()
        {
            var rules = new TableWriteRules();
            rules.ForEveryone().Allow("sales.Orders");
            string Check(string table) => rules.Check(new Delta("x", SerializationHelper.CompressCore(new DeltaPayload
            {
                Changes = { new RowChange { Table = table, Operation = RowChangeOperation.Update, Keys = { new RowColumn("Id", 1) } } }
            }.Serialize())), new SyncDevice { Identity = "x" });

            Assert.IsNull(Check("sales.Orders"));
            Assert.IsNull(Check("SALES.orders"));
            Assert.IsNotNull(Check("hr.Orders"));
            Assert.IsNotNull(Check("Orders"));
        }
    }
}
