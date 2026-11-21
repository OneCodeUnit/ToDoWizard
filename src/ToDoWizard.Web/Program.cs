using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ToDoWizard.Application;
using ToDoWizard.Infrastructure.Browser;
using ToDoWizard.Web;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddScoped<ITaskStore, BrowserTaskStore>();
builder.Services.AddSingleton(TimeProvider.System);

await builder.Build().RunAsync();
