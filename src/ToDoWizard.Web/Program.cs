using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ToDoWizard.Application;
using ToDoWizard.Cryptography;
using ToDoWizard.Infrastructure.Browser;
using ToDoWizard.Web;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddScoped<ITaskStore, BrowserTaskStore>();
builder.Services.AddScoped<IOperationAead, BrowserOperationAead>();
builder.Services.AddScoped<OperationCipher>();
builder.Services.AddSingleton(TimeProvider.System);

await builder.Build().RunAsync();
