using BIT.Data.Sync.EfCore.Data;
using BIT.Data.Sync.Imp;
using BIT.EfCore.Sync;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// A mobile app that takes orders with no signal (issue #44): no order may be lost, duplicated or left incomplete, and
    /// every device must end with the same data. SQLite and an in-process server only, so it runs without database servers.
    /// Tests marked with <see cref="KnownIssueAttribute"/> show a problem that is still open.
    /// </summary>
    [NonParallelizable]
    public class OrderScenarioTests
    {
        private OrderAppWorld world;

        [SetUp]
        public void SetUp() => world = new OrderAppWorld();

        [TearDown]
        public void TearDown() => world?.Dispose();

        [Test]
        public async Task OrdersTakenOfflineReachEveryDeviceComplete()
        {
            foreach (var phone in world.Phones)
            {
                await phone.TakeOrderAsync("Coffee", "Sugar");
                await phone.TakeOrderAsync("Coffee");
            }

            AssertNoErrors(await world.SyncEveryoneAsync());

            AssertEveryoneHasTheSameData();
            using var office = world.Office.NewContext();
            Assert.AreEqual(6, office.Orders.Count());
            Assert.AreEqual(9, office.OrderLines.Count());
        }

        [Test]
        public async Task TwoPhonesSellingTheSameProductOfflineBothCount()
        {
            await world.Office.ChangeAsync(c => c.Add(new StockMovement { Product = "Coffee", Quantity = 1 }));
            AssertNoErrors(await world.SyncEveryoneAsync());

            await world.Phones[0].TakeOrderAsync("Coffee");
            await world.Phones[1].TakeOrderAsync("Coffee");
            AssertNoErrors(await world.SyncEveryoneAsync());

            AssertEveryoneHasTheSameData();
            using var office = world.Office.NewContext();
            Assert.AreEqual(-1, office.StockMovements.Where(s => s.Product == "Coffee").Sum(s => s.Quantity), "the oversold unit is visible, not overwritten");
        }

        [Test]
        public async Task AStatusChangeAndADeleteReachEveryDevice()
        {
            var kept = await world.Phones[0].TakeOrderAsync("Coffee");
            var removed = new Customer { Name = "Ana", Phone = "1" };
            await world.Phones[1].ChangeAsync(c => c.Add(removed));
            AssertNoErrors(await world.SyncEveryoneAsync());

            await world.Office.SetStatusAsync(kept.Id, "Confirmed");
            await world.Office.ChangeAsync(c => c.Remove(c.Customers.Single(x => x.Id == removed.Id)));
            AssertNoErrors(await world.SyncEveryoneAsync());

            AssertEveryoneHasTheSameData();
            using var phone = world.Phones[2].NewContext();
            Assert.AreEqual("Confirmed", phone.Orders.Single().Status);
            Assert.AreEqual(0, phone.Customers.Count());
        }

        [Test]
        public async Task APushThatNeverReachedTheServerIsSentAgain()
        {
            var phone = world.Phones[0];
            await phone.TakeOrderAsync("Coffee");
            FailNextPush(phone, PushFault.RequestLost);

            Assert.IsNotNull(await phone.PushAsync(), "the lost push is reported");
            AssertNoErrors(await world.SyncEveryoneAsync());

            AssertEveryoneHasTheSameData();
            using var office = world.Office.NewContext();
            Assert.AreEqual(1, office.Orders.Count());
        }

        [Test]
        public async Task APushRepeatedAfterALostReplyIsStoredOnce()
        {
            var phone = world.Phones[0];
            await phone.TakeOrderAsync("Coffee");
            FailNextPush(phone, PushFault.ReplyLost);

            Assert.IsNotNull(await phone.PushAsync(), "the lost reply is reported");
            Assert.IsNull(await phone.PushAsync(), "the second push succeeds");

            Assert.AreEqual(1, (await world.ServerStore.GetDeltasAsync("")).Count(), "deltas on the server");
            AssertNoErrors(await world.Office.TryAsync(world.Office.PullAsync));
        }

        [Test, KnownIssue(71)]
        public async Task AnOrderIsNeverSavedWithoutItsDelta()
        {
            var phone = world.Phones[0];
            // Stands for the app closing between the two saves.
            phone.ExecuteOnDeltas("CREATE TRIGGER Stop BEFORE INSERT ON Deltas BEGIN SELECT RAISE(ABORT, 'Simulated: the app was closed'); END");

            await phone.TryAsync(async () => { await phone.TakeOrderAsync("Coffee"); return null; });
            phone.ExecuteOnDeltas("DROP TRIGGER Stop");
            AssertNoErrors(await world.SyncEveryoneAsync());

            using var onPhone = phone.NewContext();
            using var onOffice = world.Office.NewContext();
            Assert.AreEqual(onPhone.Orders.Count(), onOffice.Orders.Count(), "an order that is on the phone also reaches the office");
        }

        [Test, KnownIssue(46)]
        public async Task AnOrderIsAppliedCompletelyOrNotAtAll()
        {
            var order = await world.Phones[0].TakeOrderAsync("Coffee", "Sugar", "Milk");
            Assert.IsNull(await world.Phones[0].PushAsync());
            FailOnSecondOrderLine(world.Office);

            Assert.IsNotEmpty(await world.Office.TryAsync(world.Office.PullAsync), "the interrupted pull is reported");

            using var office = world.Office.NewContext();
            int lines = office.OrderLines.Count(l => l.OrderId == order.Id);
            Assert.AreEqual(office.Orders.Any() ? 3 : 0, lines, "lines of the order after the interruption");
        }

        [Test, KnownIssue(46)]
        public async Task APullContinuesAfterAnInterruption()
        {
            await world.Phones[0].ChangeAsync(c => c.Add(new Customer { Name = "Ana", Phone = "1" }));
            await world.Phones[0].TakeOrderAsync("Coffee", "Sugar");
            Assert.IsNull(await world.Phones[0].PushAsync());
            FailOnSecondOrderLine(world.Office);
            Assert.IsNotEmpty(await world.Office.TryAsync(world.Office.PullAsync), "the interrupted pull is reported");

            world.Office.ExecuteOnData("DROP TRIGGER Stop");

            AssertNoErrors(await world.Office.TryAsync(world.Office.PullAsync));
            Assert.AreEqual(world.Phones[0].Dump(), world.Office.Dump());
        }

        [Test]
        public async Task DeltasAreFetchedInIndexOrderHoweverTheyAreStored()
        {
            foreach (var index in new[] { "3", "1", "2" })
            {
                using var context = world.NewServerContext();
                context.Deltas.Add(new EfDelta("Phone1", index, new byte[] { 1 }));
                await context.SaveChangesAsync();
            }

            var fromOthers = await world.ServerStore.GetDeltasFromOtherClients("0", "Office");
            var all = await world.ServerStore.GetDeltasAsync("0");

            CollectionAssert.AreEqual(new[] { "1", "2", "3" }, fromOthers.Select(d => d.Index));
            CollectionAssert.AreEqual(new[] { "1", "2", "3" }, all.Select(d => d.Index));
        }

        [Test]
        public async Task TheSamePushArrivingTwiceAtOnceIsStoredOnce()
        {
            using var context = world.NewServerContext();
            var delta = new Delta("Phone1", new byte[] { 1 });

            // Copies, as two requests would bring.
            await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => world.ServerStore.SaveDeltasAsync(new IDelta[] { new Delta(delta) }))));

            Assert.AreEqual(1, await context.Deltas.CountAsync());
        }

        [Test]
        public async Task ADeltaSavedLateIsNotSkipped()
        {
            world.Dispose();
            PausingSequence sequence = null;
            world = new OrderAppWorld(factory => sequence = new PausingSequence(factory));
            await world.Phones[0].TakeOrderAsync("Coffee");
            await world.Phones[1].TakeOrderAsync("Sugar");

            // The first push gets its index and stops before it saves; the second one overtakes it.
            var slow = world.Phones[0].PushAsync();
            await sequence.FirstIndexTaken.WaitAsync(TimeSpan.FromSeconds(30));
            var fast = world.Phones[1].PushAsync();
            // A fix may make the second push wait for the first, so do not wait for it for ever.
            await Task.WhenAny(fast, Task.Delay(TimeSpan.FromSeconds(3)));
            var errors = await world.Office.TryAsync(world.Office.PullAsync);
            sequence.Continue();
            Assert.IsNull(await slow);
            Assert.IsNull(await fast);

            AssertNoErrors(errors.Concat(await world.Office.TryAsync(world.Office.PullAsync)));
            using var office = world.Office.NewContext();
            Assert.AreEqual(2, office.Orders.Count(), "orders at the office after both pushes finished");
        }

        [Test, KnownIssue(48)]
        public async Task AnErrorWhileApplyingNamesTheDelta()
        {
            var id = Guid.NewGuid();
            await world.Phones[0].ChangeAsync(c => c.Add(new Customer { Id = id, Name = "Ana", Phone = "1" }));
            await world.Office.ChangeAsync(c => c.Add(new Customer { Id = id, Name = "Ana", Phone = "2" }));
            Assert.IsNull(await world.Phones[0].PushAsync());
            var delta = (await world.ServerStore.GetDeltasAsync("")).Single();

            var errors = await world.Office.TryAsync(world.Office.PullAsync);

            StringAssert.Contains(delta.DeltaId, string.Join(Environment.NewLine, errors));
        }

        [Test, KnownIssue(62)]
        public async Task TwoDevicesThatEditTheSameFieldOfflineEndEqual()
        {
            var order = await world.Phones[0].TakeOrderAsync("Coffee");
            AssertNoErrors(await world.SyncEveryoneAsync());

            await world.Phones[0].SetStatusAsync(order.Id, "Delivered");
            await world.Office.SetStatusAsync(order.Id, "Cancelled");
            // Once more than needed, so a resolution sent by the server has time to arrive.
            AssertNoErrors(await world.SyncEveryoneAsync());
            AssertNoErrors(await world.SyncEveryoneAsync());

            AssertEveryoneHasTheSameData();
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public Task ARandomWeekWithLostRequestsEndsEqual(int seed) => RandomWeekAsync(seed, PushFault.RequestLost, competingEdits: false);

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public Task ARandomWeekWithLostRepliesEndsEqual(int seed) => RandomWeekAsync(seed, PushFault.ReplyLost, competingEdits: false);

        [TestCase(1), KnownIssue(62)]
        public Task ARandomWeekWithCompetingEditsEndsEqual(int seed) => RandomWeekAsync(seed, PushFault.RequestLost, competingEdits: true);

        /// <summary>
        /// Devices take orders, edit them and connect at random, with one push in three failing. At the end everybody connects.
        /// Without competing edits a device only changes the orders it took.
        /// </summary>
        private async Task RandomWeekAsync(int seed, PushFault fault, bool competingEdits)
        {
            TestContext.WriteLine($"Seed {seed}");
            var random = new Random(seed);
            var devices = world.Devices.ToList();
            var products = new[] { "Coffee", "Sugar", "Milk" };
            var statuses = new[] { "Confirmed", "Delivered", "Cancelled" };
            int taken = 0;
            foreach (var device in devices)
                device.Connection.NextPushFault = () => random.Next(3) == 0 ? fault : PushFault.None;

            for (int step = 0; step < 120; step++)
            {
                var device = devices[random.Next(devices.Count)];
                switch (random.Next(4))
                {
                    case 0:
                        await device.TakeOrderAsync(products.Take(random.Next(1, 4)).ToArray());
                        taken++;
                        break;
                    case 1:
                        List<Order> orders;
                        using (var context = device.NewContext())
                            orders = context.Orders.AsNoTracking().OrderBy(o => o.Number).ToList()
                                .Where(o => competingEdits || o.Number.StartsWith(device.Name + "-")).ToList();
                        if (orders.Count > 0)
                            await device.SetStatusAsync(orders[random.Next(orders.Count)].Id, statuses[random.Next(statuses.Length)]);
                        break;
                    case 2:
                        await device.TryAsync(device.PushAsync);
                        break;
                    case 3:
                        await device.TryAsync(device.PullAsync);
                        break;
                }
            }

            foreach (var device in devices)
                device.Connection.NextPushFault = () => PushFault.None;
            AssertNoErrors(await world.SyncEveryoneAsync());
            AssertNoErrors(await world.SyncEveryoneAsync());

            using (var office = world.Office.NewContext())
                Assert.AreEqual(taken, office.Orders.Count(), "orders taken and orders at the office");
            AssertEveryoneHasTheSameData();
        }

        private static void FailNextPush(Device device, PushFault fault) => device.Connection.NextPushFault = () =>
        {
            device.Connection.NextPushFault = () => PushFault.None;
            return fault;
        };

        private static void FailOnSecondOrderLine(Device device) => device.ExecuteOnData(
            "CREATE TRIGGER Stop BEFORE INSERT ON OrderLines WHEN (SELECT COUNT(*) FROM OrderLines) > 0 BEGIN SELECT RAISE(ABORT, 'Simulated: the pull was interrupted'); END");

        private static void AssertNoErrors(IEnumerable<string> errors)
            => Assert.AreEqual("", string.Join(Environment.NewLine, errors), "sync errors");

        private void AssertEveryoneHasTheSameData()
        {
            var expected = world.Office.Dump();
            foreach (var phone in world.Phones)
                Assert.AreEqual(expected, phone.Dump(), $"data on {phone.Name}, compared with the office");
        }

        /// <summary>A server sequence that stops after it hands out its first index, until told to continue.</summary>
        private sealed class PausingSequence : EfSequenceService
        {
            private readonly TaskCompletionSource firstTaken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            private int calls;

            public PausingSequence(Func<DeltaDbContext> factory) : base(new YearSequencePrefixStrategy(), factory)
            {
            }

            public Task FirstIndexTaken => firstTaken.Task;

            public void Continue() => released.TrySetResult();

            public override async Task<string> GenerateNextSequenceAsync(string prefix)
            {
                string index = await base.GenerateNextSequenceAsync(prefix);
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstTaken.TrySetResult();
                    await released.Task;
                }
                return index;
            }
        }
    }
}
