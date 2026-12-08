using G15Control.Service.Hardware;
using G15Control.Service.Ipc;
using G15Control.Service.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "G15ControlService";
});

builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services.AddSingleton<IAwccWmiClient, AwccWmiClient>();
builder.Services.AddSingleton<INvmlClient, NvmlClient>();
builder.Services.AddSingleton<IPowerPlanController, PowerPlanController>();
builder.Services.AddSingleton<IPdhCpuAndBatteryMonitor, PdhCpuAndBatteryMonitor>();
builder.Services.AddSingleton<IDellServiceController, DellServiceController>();
builder.Services.AddSingleton<ControlEngine>();
builder.Services.AddSingleton<NamedPipeIpcServer>();
builder.Services.AddHostedService<G15BackgroundService>();

using IHost host = builder.Build();

var engine = host.Services.GetRequiredService<ControlEngine>();

AppDomain.CurrentDomain.UnhandledException += (_, _) =>
{
    try { engine.ApplyShutdownFailSafe(); } catch { /* last resort */ }
};

AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { engine.ApplyShutdownFailSafe(); } catch { /* last resort */ }
};

await host.RunAsync();
