using BIT.Data.Sync.AspNetCore;
using BIT.Data.Sync.Client;
using BIT.Data.Sync.Imp;
using BIT.Data.Sync.Server;
using BIT.Data.Sync.Tests.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace BIT.Data.Sync.Tests.DeviceLoginTests
{
    /// <summary>A sync server over HTTP with device login turned on (issue #49).</summary>
    public class DeviceLoginTests
    {
        private readonly string phoneToken = SyncDeviceToken.Create();
        private readonly string officeToken = SyncDeviceToken.Create();
        private InMemorySyncDeviceStore devices;
        private MemoryDeltaStore orders;
        private MemoryDeltaStore payroll;
        private IHost host;

        [SetUp]
        public void SetUp()
        {
            devices = new InMemorySyncDeviceStore()
                .Add(new SyncDevice { Identity = "Phone1", Nodes = { "Orders" } }, SyncDeviceToken.Hash(phoneToken))
                .Add(new SyncDevice { Identity = "Office", Nodes = { "*" }, IsAdministrator = true }, SyncDeviceToken.Hash(officeToken));
            host = StartServer(services => services.AddSyncDeviceLogin(devices));
        }

        [TearDown]
        public void TearDown() => host?.Dispose();

        [Test]
        public async Task ADeviceSyncsAsItself()
        {
            Assert.IsTrue((await Client(phoneToken).PushAsync(new[] { DeltaOf("Phone1") })).Success);

            var fetched = await Client(officeToken).FetchAsync("-1", "Office");
            Assert.IsTrue(fetched.Success, fetched.Message);
            Assert.AreEqual("Phone1", fetched.Deltas.Single().Identity);
            Assert.AreEqual(1, (await Client(phoneToken).FetchAsync("", null)).Deltas.Count, "it can restore itself");
        }

        [TestCase(null)]
        [TestCase("not a token")]
        public async Task WithoutAValidTokenNothingWorks(string token)
        {
            await orders.SaveDeltasAsync(new[] { DeltaOf("Office") });

            var push = await Client(token).PushAsync(new[] { DeltaOf("Phone1") });
            var fetch = await Client(token).FetchAsync("-1", "Phone1");
            var restore = await Client(token).FetchAsync("", null);

            foreach (SyncServerResponseBase response in new SyncServerResponseBase[] { push, fetch, restore })
            {
                Assert.IsFalse(response.Success);
                Assert.IsTrue(response.AccessDenied);
                StringAssert.Contains("401", response.Message);
                StringAssert.Contains("needs a device login", response.Message);
            }
            Assert.IsEmpty(fetch.Deltas);
            Assert.IsEmpty(restore.Deltas);
            Assert.AreEqual(1, orders.Deltas.Count, "nothing was stored");
        }

        [Test]
        public async Task ADeviceCannotSyncAsAnother()
        {
            // The second delta hides behind one of its own.
            var push = await Client(phoneToken).PushAsync(new[] { DeltaOf("Phone1"), DeltaOf("Office") });
            var fetch = await Client(phoneToken).FetchAsync("-1", "Office");

            Assert.IsTrue(push.AccessDenied);
            StringAssert.Contains("403", push.Message);
            StringAssert.Contains("only sync as 'Phone1'", push.Message);
            Assert.IsTrue(fetch.AccessDenied);
            Assert.IsEmpty(orders.Deltas, "no delta of the push was stored");
        }

        [Test]
        public async Task ADeviceCannotUseAnotherNode()
        {
            await payroll.SaveDeltasAsync(new[] { DeltaOf("Office") });

            Assert.IsTrue((await Client(phoneToken, "Payroll").PushAsync(new[] { DeltaOf("Phone1") })).AccessDenied);
            foreach (var identity in new[] { "Phone1", null })
            {
                var fetch = await Client(phoneToken, "Payroll").FetchAsync("-1", identity);
                Assert.IsTrue(fetch.AccessDenied);
                Assert.IsEmpty(fetch.Deltas);
            }
            Assert.AreEqual(1, payroll.Deltas.Count);
            Assert.AreEqual(1, (await Client(officeToken, "Payroll").FetchAsync("", null)).Deltas.Count, "the office may use every node");
        }

        [Test]
        public async Task ARemovedDeviceIsLockedOut()
        {
            Assert.IsTrue((await Client(phoneToken).PushAsync(new[] { DeltaOf("Phone1") })).Success);

            devices.Remove("Phone1");

            Assert.IsTrue((await Client(phoneToken).PushAsync(new[] { DeltaOf("Phone1") })).AccessDenied);
            Assert.IsTrue((await Client(phoneToken).FetchAsync("-1", "Phone1")).AccessDenied);
        }

        [Test]
        public async Task OnlyAnAdministratorRegistersNodes()
        {
            async Task<HttpStatusCode> RegisterAsync(string token)
            {
                using var http = Http(token);
                var response = await http.PostAsync("RegisterNode", new StringContent("{\"Options\":[{\"Key\":\"NodeId\",\"Value\":\"New\"}]}"));
                return response.StatusCode;
            }

            Assert.AreEqual(HttpStatusCode.Unauthorized, await RegisterAsync(null));
            Assert.AreEqual(HttpStatusCode.Forbidden, await RegisterAsync(phoneToken));
            Assert.AreEqual(HttpStatusCode.OK, await RegisterAsync(officeToken));
        }

        [Test]
<<<<<<< HEAD
        public async Task RulesUseTheGroupsOfTheLoginAndARefusalReachesTheDevice()
        {
            var rules = new TableWriteRules();
            rules.ForGroup("Phones").Allow("Orders", TableOperations.Insert);
            ((SyncServerNode)host.Services.GetRequiredService<ISyncFrameworkServer>().Nodes[0]).Guards.Add(rules);
            devices.Remove("Phone1");
            devices.Add(new SyncDevice { Identity = "Phone1", Nodes = { "Orders" }, Groups = { "Phones" } }, SyncDeviceToken.Hash(phoneToken));
            Delta Insert(string table) => new Delta("Phone1", SerializationHelper.CompressCore(new DeltaPayload
            {
                Changes = { new RowChange { Table = table, Operation = RowChangeOperation.Insert, Keys = { new RowColumn("Id", 1) } } }
            }.Serialize()));
            var order = Insert("Orders");
            var price = Insert("Prices");

            var response = await Client(phoneToken).PushAsync(new[] { price, order });

            Assert.IsTrue(response.Success, response.Message);
            Assert.AreEqual((price.DeltaId, "This device may not insert rows of 'Prices'."), (response.RefusedDeltas.Single().DeltaId, response.RefusedDeltas.Single().Reason));
            Assert.AreEqual(order.DeltaId, orders.Deltas.Single().DeltaId);
=======
        public async Task TheLoginOfTheApplicationStaysTheDefault()
        {
            host.Dispose();
            host = StartServer(services =>
            {
                services.AddAuthentication("App").AddCookie("App");
                services.AddSyncDeviceLogin(devices);
            });

            var scheme = await host.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetDefaultAuthenticateSchemeAsync();
            Assert.AreEqual("App", scheme.Name);
            Assert.IsTrue((await Client(phoneToken).PushAsync(new[] { DeltaOf("Phone1") })).Success, "the device token works next to it");
            Assert.IsTrue((await Client(null).PushAsync(new[] { DeltaOf("Phone1") })).AccessDenied);
>>>>>>> feat/device-login
        }

        [Test]
        public async Task WithoutLoginAServerWorksAsBefore()
        {
            host.Dispose();
            host = StartServer(_ => { });

            Assert.IsTrue((await Client(null).PushAsync(new[] { DeltaOf("Anyone") })).Success);
            Assert.AreEqual(1, (await Client(null).FetchAsync("-1", "Office")).Deltas.Count);
        }

        [Test]
        public void ATokenIsRandomAndItsHashIsStable()
        {
            Assert.AreNotEqual(SyncDeviceToken.Create(), SyncDeviceToken.Create());
            Assert.AreEqual(SyncDeviceToken.Hash(phoneToken), SyncDeviceToken.Hash(phoneToken));
            StringAssert.DoesNotContain(phoneToken, SyncDeviceToken.Hash(phoneToken));
        }

        private IHost StartServer(Action<IServiceCollection> login)
        {
            orders = new MemoryDeltaStore();
            payroll = new MemoryDeltaStore();
            return new HostBuilder().ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddControllers().AddApplicationPart(typeof(SyncController).Assembly);
                    services.AddSyncServerWithNodes(request => new SyncServerNode(new MemoryDeltaStore(), null, "New"),
                        new SyncServerNode(orders, null, "Orders"), new SyncServerNode(payroll, null, "Payroll"));
                    login(services);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    if (app.ApplicationServices.GetService<ISyncAccessPolicy>() != null)
                        app.UseAuthentication();
                    app.UseEndpoints(endpoints => endpoints.MapControllers());
                })).Start();
        }

        private HttpClient Http(string token)
        {
            var http = host.GetTestClient();
            http.BaseAddress = new Uri("http://localhost/sync/");
            if (token != null)
                http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"{SyncDeviceToken.Scheme} {token}");
            return http;
        }

        private SyncFrameworkHttpClient Client(string token, string node = "Orders") => new SyncFrameworkHttpClient(Http(token), node);

        private static Delta DeltaOf(string identity) => new Delta(identity, new byte[] { 1 });
    }
}
