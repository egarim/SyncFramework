using BIT.Data.Sync.Client;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// Conflicts, policies and devices in the order app. The rule behind all of them: after everybody pushed and pulled, everybody
    /// has the same data, also while a conflict waits.
    /// </summary>
    [NonParallelizable]
    public class ConflictTests
    {
        private OrderAppWorld world;
        private SyncCoordinatorOptions options;
        private TimeSpan later;

        private Device Office => world.Office;
        private Device Phone => world.Phones[0];

        [SetUp]
        public void SetUp()
        {
            later = TimeSpan.Zero;
            options = new SyncCoordinatorOptions { UtcNow = () => DateTime.UtcNow + later };
            world = new OrderAppWorld(DeltaFormat.RowChanges, coordination: options);
        }

        [TearDown]
        public void TearDown() => world?.Dispose();

        [TestCase(ConflictSide.Current, "Cancelled")]
        [TestCase(ConflictSide.Incoming, "Delivered")]
        public async Task TheSameFieldWaitsForADecisionAndThenIsEqualEverywhere(ConflictSide side, string expected)
        {
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();

            var conflict = await SingleConflictAsync(ConflictType.SameField);
            Assert.AreEqual(("Phone1", "Office", "Status"), (conflict.Device, Field(conflict.Items[0].Reason), conflict.Items[0].Fields.Single()));
            Assert.AreEqual("Delivered", conflict.Items[0].Change.Columns.Single().Value);
            Assert.AreEqual("Pending", conflict.Items[0].Change.Originals.Single().Value);
            Assert.AreEqual("Cancelled", conflict.Items[0].Current.Columns.Single(c => c.Name == "Status").Value);
            Assert.AreEqual("Cancelled", StatusOf(Phone, order), "the phone shows what everybody has");

            var decided = await world.Coordinator.ResolveAsync(conflict.Id, new ConflictDecision(side, DecisionKind.Person, "Ana"));
            Assert.AreEqual(expected, decided.Items[0].Result.Columns.Single(c => c.Name == "Status").Value);
            await SyncAsync();
            Assert.AreEqual(expected, StatusOf(Phone, order));
            Assert.IsEmpty(await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting));
            Assert.ThrowsAsync<InvalidOperationException>(() => world.Coordinator.ResolveAsync(conflict.Id, new ConflictDecision(side, DecisionKind.Person, "Eva")), "it was decided already");

            string Field(string reason) => reason.Split(' ')[0];
        }

        [Test]
        public async Task DifferentFieldsAreNotAConflict()
        {
            var order = await OrderEverywhereAsync();
            await Office.ChangeAsync(c => c.Orders.Single(o => o.Id == order.Id).Number = "Changed");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            Assert.IsEmpty(await world.Coordinator.GetConflictsAsync());
            using var office = Office.NewContext();
            Assert.AreEqual(("Changed", "Delivered"), office.Orders.Select(o => ValueTuple.Create(o.Number, o.Status)).Single());
        }

        [Test]
        public async Task DifferentFieldsAreAConflictWhenTheTableSaysSo()
        {
            options.Policies.Update(new SyncPolicySettings { Shared = { Tables = new Dictionary<string, TablePolicy> { ["Orders"] = new TablePolicy { MergeDifferentFields = false } } } });
            var order = await OrderEverywhereAsync();
            await Office.ChangeAsync(c => c.Orders.Single(o => o.Id == order.Id).Number = "Changed");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            await SingleConflictAsync(ConflictType.SameField);
        }

        [Test]
        public async Task AFormThatWasOpenDuringAPullIsAConflict()
        {
            var order = await OrderEverywhereAsync();
            using (var form = Phone.NewContext())
            {
                var edited = form.Orders.Single();
                await Office.SetStatusAsync(order.Id, "Cancelled");
                await SyncAsync();
                // The phone has the office's value by now, but the person never saw it.
                edited.Status = "Delivered";
                await form.SaveChangesAsync();
            }
            await SyncAsync();
            await SingleConflictAsync(ConflictType.SameField);
        }

        [TestCase(ConflictSide.Current)]
        [TestCase(ConflictSide.Incoming)]
        public async Task AnEditOfADeletedOrderWaitsAndCanBringItBackWithItsLines(ConflictSide side)
        {
            var order = await OrderEverywhereAsync("Coffee", "Sugar");
            await Office.ChangeAsync(c => c.Remove(c.Orders.Single()));
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            var conflict = await SingleConflictAsync(ConflictType.EditedAfterDelete);
            Assert.IsFalse(conflict.Items[0].CurrentExists);
            using (var phone = Phone.NewContext())
                Assert.AreEqual((0, 0), (phone.Orders.Count(), phone.OrderLines.Count()));

            await DecideAsync(conflict, side);
            using var office = Office.NewContext();
            Assert.AreEqual(side == ConflictSide.Incoming ? (1, 2) : (0, 0), (office.Orders.Count(), office.OrderLines.Count()));
            if (side == ConflictSide.Incoming)
                Assert.AreEqual("Delivered", office.Orders.Single().Status);
        }

        [TestCase(ConflictSide.Current)]
        [TestCase(ConflictSide.Incoming)]
        public async Task ADeleteOfAnOrderThatSomebodyChangedWaits(ConflictSide side)
        {
            var order = await OrderEverywhereAsync("Coffee", "Sugar");
            await Office.SetStatusAsync(order.Id, "Confirmed");
            await Phone.ChangeAsync(c => c.Remove(c.Orders.Include(o => o.Lines).Single()));
            await SyncAsync();
            var conflict = (await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting)).Single();
            Assert.IsTrue(conflict.Items.All(i => i.Type == ConflictType.DeletedAfterEdit), "the lines stay with their order");
            using (var phone = Phone.NewContext())
                Assert.AreEqual((1, 2), (phone.Orders.Count(), phone.OrderLines.Count()), "the order is back on the phone");

            await DecideAsync(conflict, side);
            using var office = Office.NewContext();
            Assert.AreEqual(side == ConflictSide.Incoming ? 0 : 1, office.Orders.Count());
        }

        [TestCase(ConflictSide.Current)]
        [TestCase(ConflictSide.Incoming)]
        public async Task TwoNewCustomersWithTheSameKeyDoNotMix(ConflictSide side)
        {
            var id = Guid.NewGuid();
            await Office.ChangeAsync(c => c.Add(new Customer { Id = id, Name = "Of the office" }));
            await Phone.ChangeAsync(c => c.Add(new Customer { Id = id, Name = "Of the phone" }));
            await Phone.ChangeAsync(c => c.Add(new Order { Number = "P-1", CustomerId = id }));
            await SyncAsync();
            var conflicts = await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting);
            CollectionAssert.AreEquivalent(new[] { ConflictType.DuplicateKey, ConflictType.MissingRelated }, conflicts.Select(c => c.Items.Single().Type), "the phone's order must not go to the office's customer");

            await DecideAsync(conflicts.Single(c => c.Items[0].Type == ConflictType.DuplicateKey), side);
            using var office = Office.NewContext();
            Assert.AreEqual(side == ConflictSide.Incoming ? "Of the phone" : "Of the office", office.Customers.Single().Name);
            Assert.AreEqual(side == ConflictSide.Incoming ? 1 : 0, office.Orders.Count(), "the order follows its customer, and waits while that one is refused");
        }

        [TestCase(ConflictSide.Current)]
        [TestCase(ConflictSide.Incoming)]
        public async Task AnOrderForADeletedCustomerWaitsAndCanBringTheCustomerBack(ConflictSide side)
        {
            var customer = await CustomerEverywhereAsync();
            await Office.ChangeAsync(c => c.Remove(c.Customers.Single()));
            await Phone.ChangeAsync(c => c.Add(new Order { Number = "P-1", CustomerId = customer.Id, Lines = { new OrderLine { Product = "Coffee", Quantity = 1 } } }));
            await SyncAsync();
            var conflict = await SingleConflictAsync(null);
            Assert.AreEqual(new[] { ConflictType.MissingRelated, ConflictType.MissingRelated }, conflict.Items.Select(i => i.Type).ToArray(), "the order and its line");

            await DecideAsync(conflict, side);
            using var office = Office.NewContext();
            int expected = side == ConflictSide.Incoming ? 1 : 0;
            Assert.AreEqual((expected, expected, expected), (office.Customers.Count(), office.Orders.Count(), office.OrderLines.Count()));
        }

        [Test]
        public async Task ADeletedCustomerWithANewOrderStays()
        {
            var customer = await CustomerEverywhereAsync();
            await Office.ChangeAsync(c => c.Add(new Order { Number = "O-1", CustomerId = customer.Id }));
            await Phone.ChangeAsync(c => c.Remove(c.Customers.Single()));
            await SyncAsync();
            var conflict = await SingleConflictAsync(ConflictType.DeletedWhileUsed);
            Assert.ThrowsAsync<InvalidOperationException>(() => world.Coordinator.ResolveAsync(conflict.Id, new ConflictDecision(ConflictSide.Incoming, DecisionKind.Person, "Ana")), "the order still uses it");
            await DecideAsync(conflict, ConflictSide.Current);
            using var phone = Phone.NewContext();
            Assert.AreEqual((1, 1), (phone.Customers.Count(), phone.Orders.Count()));
        }

        [Test]
        public async Task AnOrderForARefusedCustomerDoesNotStopAnybody()
        {
            var rules = new TableWriteRules();
            rules.ForGroup("Phones").Allow("Orders").Allow("OrderLines").Allow("StockMovements");
            rules.ForGroup("Desks").AllowEverything();
            world.ServerNode.Guards.Add(rules);
            var customer = new Customer { Name = "New" };
            await Phone.ChangeAsync(c => c.Add(customer));
            await Phone.ChangeAsync(c => c.Add(new Order { Number = "P-1", CustomerId = customer.Id }));
            await SyncAsync();
            var waiting = await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting);
            Assert.AreEqual(ConflictType.MissingRelated, waiting.Single().Items.Single().Type);
            Assert.AreEqual(1, (await world.Coordinator.GetConflictsAsync(ConflictStatus.Refused)).Count);

            // The office adds the customer, and the order follows on its own.
            await Office.ChangeAsync(c => c.Add(new Customer { Id = customer.Id, Name = "Checked" }));
            await SyncAsync();
            await SyncAsync();
            Assert.IsEmpty(await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting));
            using var office = Office.NewContext();
            Assert.AreEqual("Checked", office.Orders.Include(o => o.Customer).Single().Customer.Name);
        }

        [TestCase(ConflictRule.KeepCurrent, "Cancelled")]
        [TestCase(ConflictRule.TakeIncoming, "Delivered")]
        public async Task ARuleDecidesWithoutAsking(ConflictRule rule, string expected)
        {
            options.Policies.Update(new SyncPolicySettings { Shared = { Conflicts = rule } });
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            Assert.AreEqual(expected, StatusOf(Office, order));
            var decided = (await world.Coordinator.GetConflictsAsync(ConflictStatus.Resolved)).Single();
            Assert.AreEqual((DecisionKind.Rule, rule.ToString(), 2), (decided.Decision.Kind, decided.Decision.By, decided.PolicyVersion));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ThePreferredDeviceWinsWhoeverComesFirst(bool officeFirst)
        {
            options.Policies.Update(new SyncPolicySettings
            {
                Shared = { Tables = new Dictionary<string, TablePolicy> { ["Orders"] = new TablePolicy { Fields = new Dictionary<string, ConflictRule> { ["Status"] = ConflictRule.PreferDevices }, PreferDevices = new List<string> { "Desks" } } } }
            });
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            Assert.IsNull(await (officeFirst ? Office : Phone).PushAsync());
            await SyncAsync();
            Assert.AreEqual("Cancelled", StatusOf(Phone, order));
            Assert.IsEmpty(await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting));
        }

        [Test]
        public async Task AClosedOrderDoesNotChange()
        {
            options.Policies.Update(new SyncPolicySettings
            {
                Shared = { Tables = new Dictionary<string, TablePolicy> { ["Orders"] = new TablePolicy { ClosedWhen = new Dictionary<string, List<string>> { ["Status"] = new List<string> { "Invoiced" } }, ClosedChanges = ChangeAction.Refuse } } }
            });
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Invoiced");
            await SyncAsync();
            await Phone.SetStatusAsync(order.Id, "Cancelled");
            await SyncAsync();
            Assert.AreEqual("Invoiced", StatusOf(Phone, order), "the phone is put right");
            Assert.AreEqual(ConflictType.ClosedRecord, (await world.Coordinator.GetConflictsAsync(ConflictStatus.Refused)).Single().Items.Single().Type);
        }

        [Test]
        public async Task TheApplicationCanHoldAChange()
        {
            options.Check = check =>
            {
                if (check.Change.Table == "Orders" && check.Device.Groups.Contains("Phones") && check.Change.Columns.Any(c => c.Name == "Status" && Equals(c.Value, "Refunded")))
                    (check.Action, check.Reason) = (ChangeAction.Hold, "A refund needs a second person.");
            };
            var order = await OrderEverywhereAsync();
            await Phone.SetStatusAsync(order.Id, "Refunded");
            await SyncAsync();
            var conflict = await SingleConflictAsync(ConflictType.Application);
            Assert.AreEqual("A refund needs a second person.", conflict.Items[0].Reason);
        }

        [Test]
        public async Task WorkThatComesBackLateIsTakenWhereNobodyElseChangedAnything()
        {
            options.Policies.Update(new SyncPolicySettings { Shared = { Conflicts = ConflictRule.TakeIncoming } });
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await Phone.TakeOrderAsync("Tea");
            Assert.IsNull(await Office.PushAsync());
            later = TimeSpan.FromDays(40);
            Assert.AreEqual(DeviceState.Expired, (await world.Coordinator.GetDevicesAsync()).Single(d => d.Identity == "Phone1").State);
            await SyncAsync();

            var conflict = await SingleConflictAsync(ConflictType.SameField);
            Assert.IsTrue(conflict.Late, "old work does not win by a rule");
            using var office = Office.NewContext();
            Assert.AreEqual(2, office.Orders.Count(), "the order that the phone took while it was away");
            Assert.AreEqual(DeviceState.Active, (await world.Coordinator.GetDevicesAsync()).Single(d => d.Identity == "Phone1").State);
            Assert.IsTrue((await world.Coordinator.GetEventsAsync()).Any(e => e.Type == "device" && e.Device == "Phone1"));
        }

        [TestCase(ChangeAction.Hold)]
        [TestCase(ChangeAction.Refuse)]
        public async Task APolicyForLateWorkAppliesToEverythingThatIsLate(ChangeAction action)
        {
            options.Policies.Update(new SyncPolicySettings { Special = { ["Strict"] = new SyncPolicy { LateChanges = action, LateAfterDays = 2 } }, Nodes = { ["Orders"] = "Strict" } });
            await OrderEverywhereAsync();
            await Phone.TakeOrderAsync("Tea");
            later = TimeSpan.FromDays(3);
            await SyncAsync();
            using (var phone = Phone.NewContext())
                Assert.AreEqual(1, phone.Orders.Count());
            if (action == ChangeAction.Refuse)
                return;
            var conflict = await SingleConflictAsync(null);
            Assert.AreEqual("Strict", conflict.Policy);
            await DecideAsync(conflict, ConflictSide.Incoming);
            using var office = Office.NewContext();
            Assert.AreEqual((2, 2), (office.Orders.Count(), office.OrderLines.Count()));
        }

        [Test]
        public async Task ABlockedDeviceKeepsItsChangesUntilItIsUnblocked()
        {
            await OrderEverywhereAsync();
            await world.Coordinator.BlockDeviceAsync("Phone1", "Lost", "Ana");
            await Phone.TakeOrderAsync("Tea");
            StringAssert.Contains("blocked", await Phone.PushAsync());
            StringAssert.Contains("blocked", await Phone.PullAsync());
            await world.Coordinator.UnblockDeviceAsync("Phone1", "Ana");
            await SyncAsync();
            using var office = Office.NewContext();
            Assert.AreEqual(2, office.Orders.Count());
        }

        [Test]
        public async Task AnOldAppVersionKeepsItsChangesUntilItIsUpdatedOrConverted()
        {
            options.Policies.Update(new SyncPolicySettings { Shared = { OldestSchemaVersion = "2" } });
            await Phone.TakeOrderAsync("Tea");
            using (var context = Phone.NewContext())
            {
                var response = await Microsoft.Extensions.DependencyInjection.ISyncClientNodeExtensions.PushAsync(context);
                Assert.AreEqual((false, true), (response.Success, response.UpdateRequired));
            }
            options.Convert = payload =>
            {
                payload.SchemaVersion = "2";
                foreach (var change in payload.Changes.Where(c => c.Table == "Orders"))
                    change.Columns.Single(c => c.Name == "Status").Value = "Converted";
                return payload;
            };
            await SyncAsync();
            Assert.AreEqual("Converted", Office.NewContext().Orders.Single().Status);
        }

        [Test]
        public async Task OnlySignedChangesAreTakenWhenThePolicyRequiresThem()
        {
            var keys = new InMemorySyncKeyStore();
            options.Keys = keys;
            options.Policies.Update(new SyncPolicySettings { Shared = { Signatures = SignatureMode.Required } });
            using var signer = new SyncSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256));
            keys.Add("Phone1", signer.PublicKey);

            Delta New() => signer.Sign(SerializationHelper.CreateDeltaCore("Phone1", new DeltaPayload
            {
                SchemaVersion = "1", LastSeenIndex = "-1",
                Changes = { new RowChange { Table = "StockMovements", Operation = RowChangeOperation.Insert, Keys = { new RowColumn("Id", Guid.NewGuid()) }, Columns = { new RowColumn("Product", "Tea"), new RowColumn("Quantity", 1) } } }
            }));
            async Task<string> PushAsync(IDelta delta)
                => (await world.Coordinator.PushAsync(new[] { delta }, null, null, null, default)).RefusedDeltas.SingleOrDefault()?.Reason;

            Assert.IsNull(await PushAsync(New()));
            var changed = New();
            changed.Identity = "Phone2";
            StringAssert.Contains("not known", await PushAsync(changed));
            keys.Add("Phone2", signer.PublicKey);
            StringAssert.Contains("does not match", await PushAsync(new Delta(changed) { DeltaId = Guid.NewGuid().ToString() }));
            await Phone.TakeOrderAsync("Tea");
            Assert.IsNull(await Phone.PushAsync());
            Assert.AreEqual(0, Office.NewContext().Orders.Count(), "an unsigned delta");
            keys.Revoke("Phone1", signer.PublicKey);
            StringAssert.Contains("revoked", await PushAsync(New()));
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public async Task AServerThatStopsInTheMiddleOfAPushFinishesItLater(int writesBeforeStop)
        {
            var order = await OrderEverywhereAsync();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            Assert.IsNull(await Office.PushAsync());
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await Phone.TakeOrderAsync("Tea");

            var documents = new EfSyncDocumentStore(world.NewServerContext);
            world.ServerNode.Coordinator = world.NewCoordinator(new StoppingDocuments(documents, writesBeforeStop));
            await Phone.TryAsync(Phone.PushAsync);
            world.ServerNode.Coordinator = world.NewCoordinator(documents);

            await SyncAsync();
            await SyncAsync();
            await SingleConflictAsync(ConflictType.SameField);
            Assert.AreEqual(2, Office.NewContext().Orders.Count());
        }

        [Test]
        public async Task ANodeThatHadNoCoordinatorGetsOneLater()
        {
            var coordinator = world.ServerNode.Coordinator;
            world.ServerNode.Coordinator = null;
            var order = await OrderEverywhereAsync("Coffee", "Sugar");
            world.ServerNode.Coordinator = coordinator;
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            await SingleConflictAsync(ConflictType.SameField);
        }

        [Test]
        public void PoliciesFillInWhatTheyDoNotSayAndRefuseContradictions()
        {
            var policies = new SyncPolicies(new SyncPolicySettings
            {
                Shared = { LateAfterDays = 5, Tables = new Dictionary<string, TablePolicy> { ["Orders"] = new TablePolicy { Conflicts = ConflictRule.KeepCurrent } } },
                Special = { ["Field sales"] = new SyncPolicy { ExpiredAfterDays = 60, Tables = new Dictionary<string, TablePolicy> { ["orders"] = new TablePolicy { LateChanges = ChangeAction.Hold } } } },
                Nodes = { ["Van 1"] = "Field sales" }
            });
            var van = policies.For("Van 1");
            Assert.AreEqual((5d, 60d), (van.LateAfter.TotalDays, van.ExpiredAfter.TotalDays));
            Assert.AreEqual((ConflictRule.KeepCurrent, ChangeAction.Hold), (van.Table("dbo.Orders").Conflicts, van.Table("dbo.Orders").LateChanges));
            Assert.AreEqual(30d, policies.For("Store").ExpiredAfter.TotalDays);
            var explained = van.Explain().ToDictionary(v => v.Setting, v => (v.Value, v.Source));
            Assert.AreEqual(("5", "shared"), explained["Late after (days)"]);
            Assert.AreEqual(("60", "Field sales"), explained["Expired after (days)"]);
            Assert.AreEqual(("Ask", "default"), explained["Conflicts"]);

            Assert.Throws<ArgumentException>(() => policies.Update(new SyncPolicySettings { Shared = { LateAfterDays = 40 } }));
            Assert.Throws<ArgumentException>(() => policies.Update(new SyncPolicySettings { Nodes = { ["Van 1"] = "Missing" } }));
            Assert.AreEqual(1, policies.Version, "the old settings stay");
        }

        [Test, Combinatorial]
        public async Task ARandomWeekOfEverythingEndsEqual([Range(1, 15)] int seed, [Values(ConflictRule.Ask, ConflictRule.TakeIncoming, ConflictRule.KeepCurrent)] ConflictRule rule)
        {
            options.Policies.Update(new SyncPolicySettings { Shared = { Conflicts = rule } });
            var random = new Random(seed);
            var devices = world.Devices.ToList();
            var statuses = new[] { "Confirmed", "Delivered", "Cancelled" };
            foreach (var device in devices)
                device.Connection.NextPushFault = () => random.Next(5) == 0 ? (PushFault)random.Next(1, 3) : PushFault.None;
            var log = new List<string>();
            T Pick<T>(IEnumerable<T> items) where T : class
            {
                var list = items.ToList();
                return list.Count == 0 ? null : list[random.Next(list.Count)];
            }

            for (int step = 0; step < 150; step++)
            {
                var device = devices[random.Next(devices.Count)];
                int action = random.Next(9);
                log.Add($"{step} {device.Name} {action}");
                await device.ChangeAsync(c =>
                {
                    var customer = Pick(c.Customers.OrderBy(x => x.Name));
                    var order = Pick(c.Orders.OrderBy(x => x.Number));
                    switch (action)
                    {
                        case 0: c.Add(new Customer { Name = $"C{step}" }); break;
                        case 1: c.Add(new Order { Number = $"{device.Name}-{step}", Status = "Pending", CustomerId = customer?.Id, Lines = { new OrderLine { Product = "Tea", Quantity = step } } }); break;
                        case 2: if (order != null) order.Status = statuses[random.Next(3)]; break;
                        case 3: if (order != null) order.CustomerId = customer?.Id; break;
                        case 4: if (customer != null) customer.Phone = $"{step}"; break;
                        case 5: if (order != null && random.Next(2) == 0) c.Remove(order); break;
                        case 6: if (customer != null && !c.Orders.Any(o => o.CustomerId == customer.Id)) c.Remove(customer); break;
                        case 7: if (order != null) c.Add(new OrderLine { OrderId = order.Id, Product = "Milk", Quantity = step }); break;
                    }
                });
                if (random.Next(3) == 0)
                    await device.TryAsync(device.PushAsync);
                if (random.Next(3) == 0)
                {
                    // An app sends its own changes first, as SyncAsync of the client does.
                    if ((await device.TryAsync(device.PushAsync)).Length == 0)
                        CollectionAssert.IsEmpty(await device.TryAsync(device.PullAsync), $"step {step}");
                }
                if (random.Next(12) == 0)
                    await DecideSomethingAsync(random);
            }
            foreach (var device in devices)
                device.Connection.NextPushFault = () => PushFault.None;
            await SyncAsync();
            while ((await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting)).Count > 0)
            {
                if (!await DecideSomethingAsync(random))
                    break;
                await SyncAsync();
            }

            var replay = world.NewDevice("Replay");
            Assert.IsNull(await replay.PullAsync());
            Assert.AreEqual(Office.Dump(), replay.Dump(), "a new device that reads every delta");
        }

        // Decides the first conflict that can be decided. False when none can.
        private async Task<bool> DecideSomethingAsync(Random random)
        {
            foreach (var conflict in await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting))
            {
                foreach (var side in random.Next(2) == 0 ? new[] { ConflictSide.Incoming, ConflictSide.Current } : new[] { ConflictSide.Current })
                {
                    try
                    {
                        await world.Coordinator.ResolveAsync(conflict.Id, new ConflictDecision(side, DecisionKind.Person, "Ana"));
                        return true;
                    }
                    catch (InvalidOperationException)
                    {
                        // It needs another decision first.
                    }
                }
            }
            return false;
        }

        private async Task<Order> OrderEverywhereAsync(params string[] products)
        {
            var order = await Phone.TakeOrderAsync(products.Length == 0 ? new[] { "Coffee" } : products);
            await SyncAsync();
            return order;
        }

        private async Task<Customer> CustomerEverywhereAsync()
        {
            var customer = new Customer { Name = "Known" };
            await Office.ChangeAsync(c => c.Add(customer));
            await SyncAsync();
            return customer;
        }

        /// <summary>Everybody pushes and pulls once, and has the same data after it.</summary>
        private async Task SyncAsync()
        {
            Assert.AreEqual("", string.Join(Environment.NewLine, await world.SyncEveryoneAsync()), "sync errors");
            foreach (var device in world.Phones)
                Assert.AreEqual(Office.Dump(), device.Dump(), $"data on {device.Name}, compared with the office");
        }

        private async Task DecideAsync(SyncConflict conflict, ConflictSide side)
        {
            await world.Coordinator.ResolveAsync(conflict.Id, new ConflictDecision(side, DecisionKind.Person, "Ana"));
            await SyncAsync();
        }

        private async Task<SyncConflict> SingleConflictAsync(ConflictType? type)
        {
            var conflict = (await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting)).Single();
            if (type != null)
                Assert.AreEqual(type, conflict.Items.Single().Type);
            return conflict;
        }

        private static string StatusOf(Device device, Order order)
        {
            using var context = device.NewContext();
            return context.Orders.Single(o => o.Id == order.Id).Status;
        }

        /// <summary>Stops working after some writes, like a process that ends.</summary>
        private sealed class StoppingDocuments : ISyncDocumentStore
        {
            private readonly ISyncDocumentStore inner;
            private int writes;

            public StoppingDocuments(ISyncDocumentStore inner, int writes)
            {
                this.inner = inner;
                this.writes = writes;
            }

            public Task<string> ReadAsync(string kind, string key, CancellationToken cancellationToken) => inner.ReadAsync(kind, key, cancellationToken);

            public Task<IReadOnlyList<SyncDocument>> ListAsync(string kind, string status, int limit, CancellationToken cancellationToken) => inner.ListAsync(kind, status, limit, cancellationToken);

            public Task WriteAsync(IReadOnlyCollection<SyncDocument> documents, CancellationToken cancellationToken)
                => writes-- > 0 ? inner.WriteAsync(documents, cancellationToken) : throw new System.IO.IOException("Simulated: the server stopped");
        }
    }
}
