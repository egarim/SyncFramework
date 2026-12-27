using BIT.Data.Sync.EfCore.Sqlite;
using BIT.Data.Sync.Server;
using BIT.EfCore.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace BIT.Data.Sync.EfCore.Tests.OrderScenario
{
    /// <summary>
    /// Devices that start from a snapshot, and deltas that go once a snapshot has them.
    /// </summary>
    [NonParallelizable]
    [TestFixture(DeltaFormat.Sql)]
    [TestFixture(DeltaFormat.RowChanges)]
    public class SnapshotTests
    {
        private readonly DeltaFormat format;
        private OrderAppWorld world;
        private TimeSpan later;
        private SyncCoordinatorOptions options;

        public SnapshotTests(DeltaFormat format)
        {
            this.format = format;
        }

        private Device Office => world.Office;
        private Device Phone => world.Phones[0];

        [SetUp]
        public void SetUp()
        {
            later = TimeSpan.Zero;
            options = new SyncCoordinatorOptions { UtcNow = () => DateTime.UtcNow + later };
            world = new OrderAppWorld(format, coordination: format == DeltaFormat.RowChanges ? options : null);
            world.ServerNode.Snapshots = new FileSyncSnapshotStore(world.PathOf("snapshots"));
        }

        [TearDown]
        public void TearDown() => world?.Dispose();

        private SqliteSnapshotBuilder NewBuilder(SyncSigner signer = null, string version = null)
            => new SqliteSnapshotBuilder(world.ServerNode, world.PathOf("work"), (o, services) => new OrderAppDbContext(o, services), version ?? (format == DeltaFormat.RowChanges ? "1" : null), signer);

        [Test]
        public async Task ANewPhoneStartsFromASnapshotAndHasWhatAReplayGives()
        {
            await HistoryAsync();
            var builder = NewBuilder();
            var first = await builder.BuildAsync();
            Assert.AreEqual(first.Id, (await builder.BuildAsync()).Id, "nothing new");
            await Phone.TakeOrderAsync("Milk");
            await SyncAsync();
            var second = await NewBuilder().BuildAsync();
            Assert.Greater(string.CompareOrdinal(second.Index, first.Index), 0);
            await Phone.TakeOrderAsync("After the snapshot");
            await SyncAsync();

            var replayed = world.NewDevice("Replayed");
            Assert.IsNull(await replayed.PullAsync());
            var started = world.NewDevice("Started");
            var result = await InitializeAsync(started);
            Assert.AreEqual((true, second.Id), (result.Success, result.Snapshot?.Id), result.Message);
            Assert.AreEqual(replayed.Dump(), started.Dump());
            Assert.AreEqual(Office.Dump(), started.Dump());

            // It works from here on like any other device.
            await started.TakeOrderAsync("Tea");
            Assert.IsNull(await started.PushAsync());
            await SyncAsync();
            Assert.IsNull(await started.PullAsync());
            Assert.AreEqual(Office.Dump(), started.Dump());
            Assert.IsNull((await InitializeAsync(started)).Snapshot, "a device that can catch up only pulls");
            Assert.IsEmpty(Directory.GetFiles(world.PathOf("."), "Started*snapshot*"), "nothing is left behind");
        }

        [Test]
        public async Task ANewPhoneWithoutASnapshotPullsEverything()
        {
            await HistoryAsync();
            var phone = world.NewDevice("Fourth");
            await phone.TakeOrderAsync("Tea");
            var result = await InitializeAsync(phone);
            Assert.AreEqual((true, (SyncSnapshotInfo)null), (result.Success, result.Snapshot), result.Message);
            Assert.IsNull(await Office.PullAsync());
            Assert.AreEqual(Office.Dump(), phone.Dump());
        }

        [Test]
        public async Task ARebuildGivesTheSameData()
        {
            await HistoryAsync();
            var builder = NewBuilder();
            await builder.BuildAsync();
            var rebuilt = await builder.BuildAsync(rebuild: true);
            var phone = world.NewDevice("Fourth");
            Assert.AreEqual(rebuilt.Id, (await InitializeAsync(phone)).Snapshot.Id);
            Assert.AreEqual(Office.Dump(), phone.Dump());
        }

        [Test]
        public async Task ADownloadGoesOnWhereItStoppedAndADamagedOneIsRepeated()
        {
            await HistoryAsync();
            var info = await NewBuilder().BuildAsync();
            using var file = await world.ServerNode.Snapshots.OpenAsync(info.Id, default);
            var part = new byte[5000];
            Assert.AreEqual(part.Length, file.Read(part, 0, part.Length));

            var continued = world.NewDevice("Continued");
            File.WriteAllBytes(world.PathOf("Continued-data.db.snapshot-" + info.Id), part);
            Assert.IsTrue((await InitializeAsync(continued)).Success);
            Assert.AreEqual(Office.Dump(), continued.Dump());

            var damaged = world.NewDevice("Damaged");
            part[4000] ^= 1;
            File.WriteAllBytes(world.PathOf("Damaged-data.db.snapshot-" + info.Id), part);
            Assert.IsTrue((await InitializeAsync(damaged)).Success);
            Assert.AreEqual(Office.Dump(), damaged.Dump());
        }

        [Test]
        public async Task OnlyASnapshotOfTheServerIsUsed()
        {
            await HistoryAsync();
            using var server = new SyncSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256));
            using var other = new SyncSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256));
            await NewBuilder(other).BuildAsync();
            var phone = world.NewDevice("Fourth");
            Assert.ThrowsAsync<InvalidOperationException>(() => InitializeAsync(phone, server.PublicKey));
            await NewBuilder(server).BuildAsync(rebuild: true);
            Assert.IsNotNull((await InitializeAsync(phone, server.PublicKey)).Snapshot);
        }

        [Test]
        public async Task ASnapshotOfAnotherAppVersionIsNotUsed()
        {
            await HistoryAsync();
            await NewBuilder(version: "9").BuildAsync();
            var phone = world.NewDevice("Fourth");
            var result = await InitializeAsync(phone);
            Assert.AreEqual((true, (SyncSnapshotInfo)null), (result.Success, result.Snapshot), "it pulled everything");
            Assert.AreEqual(Office.Dump(), phone.Dump());
        }

        [Test]
        public async Task APhoneThatWasAwayForMonthsSendsItsOrdersAndStartsAgain()
        {
            NeedsCoordinator();
            await HistoryAsync();
            await Phone.TakeOrderAsync("Taken far away");
            // The snapshot is older than what the phone is about to send.
            await Office.TakeOrderAsync("Meanwhile");
            Assert.IsNull(await Office.PushAsync());
            await NewBuilder().BuildAsync();
            later = TimeSpan.FromDays(90);
            foreach (var device in new[] { Office, world.Phones[1], world.Phones[2] })
            {
                await world.Coordinator.ExtendDeviceAsync(device.Name, DateTime.UtcNow.AddDays(365), "Ana");
                Assert.IsNull(await device.PullAsync());
            }
            var purged = await world.Coordinator.PurgeAsync(TimeSpan.FromDays(30), false, "Ana");
            Assert.Greater(purged.Deltas, 0, purged.Reason);
            StringAssert.Contains("snapshot", await Phone.PullAsync());

            var result = await InitializeAsync(Phone);
            Assert.IsNotNull(result.Snapshot, result.Message);
            Assert.IsNull(await Office.PullAsync());
            Assert.AreEqual(Office.Dump(), Phone.Dump());
            using (var office = Office.NewContext())
                Assert.IsTrue(office.OrderLines.Any(l => l.Product == "Taken far away"));
            await SyncAsync();
            Assert.IsFalse((await world.Coordinator.GetDevicesAsync()).Single(d => d.Identity == Phone.Name).NeedsSnapshot);
        }

        [Test]
        public async Task OnlyDeltasThatNobodyNeedsAreRemoved()
        {
            NeedsCoordinator();
            await HistoryAsync();
            Assert.AreEqual(0, (await world.Coordinator.PurgeAsync(TimeSpan.Zero, false, "Ana")).Deltas, "there is no snapshot");
            await NewBuilder().BuildAsync();
            await SyncAsync();
            later = TimeSpan.FromMinutes(1);
            await Phone.TakeOrderAsync("Milk");
            Assert.IsNull(await Phone.PushAsync());
            await NewBuilder().BuildAsync();

            int before = (await world.ServerStore.GetDeltasAsync("")).Count();
            var plan = await world.Coordinator.PurgeAsync(TimeSpan.Zero, true, "Ana");
            Assert.AreEqual(before - 1, plan.Deltas, "the office does not have the last order yet");
            Assert.AreEqual(before, (await world.ServerStore.GetDeltasAsync("")).Count(), "a dry run removes nothing");
            var archived = new List<IDelta>();
            Assert.ThrowsAsync<IOException>(() => world.Coordinator.PurgeAsync(TimeSpan.Zero, false, "Ana", (_, _) => throw new IOException()));
            Assert.AreEqual(before, (await world.ServerStore.GetDeltasAsync("")).Count(), "the archive failed");
            await world.Coordinator.PurgeAsync(TimeSpan.Zero, false, "Ana", (deltas, _) => { archived.AddRange(deltas); return Task.CompletedTask; });
            Assert.AreEqual((before - 1, 1), (archived.Count, (await world.ServerStore.GetDeltasAsync("")).Count()));

            // Everybody goes on, conflicts are still found, and a new phone starts from the snapshot.
            await SyncAsync();
            var phone = world.NewDevice("Fourth");
            StringAssert.Contains("snapshot", await phone.PullAsync());
            Assert.IsNotNull((await InitializeAsync(phone)).Snapshot);
            Assert.AreEqual(Office.Dump(), phone.Dump());
            Assert.IsNotNull(await NewBuilder().BuildAsync(rebuild: true), "a rebuild starts from the last snapshot now");
            var order = Office.NewContext().Orders.First();
            await Office.SetStatusAsync(order.Id, "Cancelled");
            await Phone.SetStatusAsync(order.Id, "Delivered");
            await SyncAsync();
            Assert.AreEqual(1, (await world.Coordinator.GetConflictsAsync(ConflictStatus.Waiting)).Count);
        }

        private void NeedsCoordinator()
        {
            if (format == DeltaFormat.Sql)
                Assert.Ignore("Devices and purges are known to a coordinator, which needs row changes.");
        }

        private static async Task<SyncInitializeResult> InitializeAsync(Device device, string key = null)
        {
            using var context = device.NewContext();
            return await context.InitializeAsync(key);
        }

        private async Task HistoryAsync()
        {
            foreach (var phone in world.Phones)
            {
                var order = await phone.TakeOrderAsync("Coffee", "Sugar");
                await phone.SetStatusAsync(order.Id, "Confirmed");
                var gone = await phone.TakeOrderAsync("Tea");
                await phone.ChangeAsync(c => c.Remove(c.Orders.Single(o => o.Id == gone.Id)));
            }
            await SyncAsync();
        }

        private async Task SyncAsync()
        {
            Assert.AreEqual("", string.Join(Environment.NewLine, await world.SyncEveryoneAsync()), "sync errors");
            foreach (var device in world.Phones)
                Assert.AreEqual(Office.Dump(), device.Dump(), $"data on {device.Name}");
        }
    }
}
