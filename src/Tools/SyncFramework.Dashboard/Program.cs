using BIT.Data.Sync.AspNetCore;
using BIT.Data.Sync.Server;
using BIT.Data.Sync.Imp;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddControllers();

// Register sync server with a default memory node
builder.Services.AddSyncServerWithMemoryNode("default");

// Devices that may sync, for example {"SyncDevices": [{"Identity": "Phone1", "TokenHash": "...", "Nodes": ["default"]}]}.
// SyncDeviceToken.Create makes a token and SyncDeviceToken.Hash its hash; the token itself goes to the device only.
var devices = new InMemorySyncDeviceStore();
var configuredDevices = builder.Configuration.GetSection("SyncDevices").GetChildren().ToList();
foreach (var section in configuredDevices)
    devices.Add(section.Get<SyncDevice>()!, section["TokenHash"]!);
if (configuredDevices.Count > 0)
    builder.Services.AddSyncDeviceLogin(devices);

var app = builder.Build();

if (configuredDevices.Count == 0)
    app.Logger.LogWarning("Device login is off: everyone who can reach this server can sync with it. Add SyncDevices to the configuration to turn it on.");

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

if (app.Environment.IsDevelopment())
    app.MapStaticAssets();
else
    app.UseStaticFiles();
app.UseAuthentication();
app.UseAntiforgery();

app.MapControllers();
app.MapRazorComponents<SyncFramework.Dashboard.Components.App>()
   .AddInteractiveServerRenderMode();

app.Run();
