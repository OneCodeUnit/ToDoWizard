using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ToDoWizard.Application;
using ToDoWizard.Cryptography;
using ToDoWizard.Infrastructure.Browser;
using ToDoWizard.Web;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddScoped<BrowserTaskStore>();
builder.Services.AddScoped<ITaskStore>(services => services.GetRequiredService<BrowserTaskStore>());
builder.Services.AddScoped<IOperationAead, BrowserOperationAead>();
builder.Services.AddScoped<OperationCipher>();
builder.Services.AddScoped<SnapshotCipher>();
builder.Services.AddScoped(_ => new HttpClient
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
    Timeout = TimeSpan.FromSeconds(15),
});
builder.Services.AddScoped<BrowserSyncApi>();
builder.Services.AddScoped<BrowserSyncExchange>();
builder.Services.AddScoped<BrowserSynchronization>();
builder.Services.AddSingleton(TimeProvider.System);

await builder.Build().RunAsync();
