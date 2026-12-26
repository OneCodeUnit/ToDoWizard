using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser"), TestCategory("ChromiumOnly")]
public sealed class PublishedPwaTests
{
    private const string ApiPath = "/api/pwa-probe.json";
    private const string List = "Локальный список";
    private PublishedSite? site;

    [TestInitialize]
    public async Task StartSiteAsync()
    {
        site = new PublishedSite(TestHosts.RequirePublishedSite());
        await site.App.StartAsync();
    }

    [TestCleanup]
    public async Task StopSiteAsync()
    {
        if (site is not null) await site.DisposeAsync();
    }

    [TestMethod]
    public async Task ManifestAndOfflineBrowserRestart()
    {
        var chromium = (await TestHosts.Playwright.Value).Chromium;
        using var profile = new TestDirectory();
        await using (var context = await chromium.LaunchPersistentContextAsync(profile.Path))
        {
            var page = await OpenReadyAsync(context);
            var session = await context.NewCDPSessionAsync(page);
            var errors = await session.SendAsync("Page.getInstallabilityErrors");
            Assert.AreEqual(0, errors!.Value.GetProperty("installabilityErrors").GetArrayLength());
            var manifest = await session.SendAsync("Page.getAppManifest");
            using var manifestData = JsonDocument.Parse(manifest!.Value.GetProperty("data").GetString()!);
            Assert.AreEqual("standalone", manifestData.RootElement.GetProperty("display").GetString());
            await AddListAsync(page);
            Assert.AreEqual("network only", await page.EvaluateAsync<string>(
                "path => fetch(path).then(r => r.json()).then(r => r.value)", ApiPath));

            site!.Unreachable = true;
            await context.SetOfflineAsync(true);
            await Expect(page.GetByText("Без сети", new() { Exact = true })).ToBeVisibleAsync();
            Assert.IsFalse(await page.EvaluateAsync<bool>("path => caches.match(path).then(Boolean)", ApiPath));
            Assert.IsFalse(await page.EvaluateAsync<bool>("path => fetch(path).then(() => true, () => false)", ApiPath));
            await AddTaskAsync(page, "Создана офлайн");
        }

        await using (var context = await chromium.LaunchPersistentContextAsync(profile.Path, new() { Offline = true }))
        {
            var page = await OpenReadyAsync(context);
            await Expect(page.GetByText("Без сети", new() { Exact = true })).ToBeVisibleAsync();
            await OpenListAsync(page);
            await page.Button("Создана офлайн").ClickAsync();
            await page.GetByLabel("Название задачи").FillAsync("Изменена после перезапуска");
            await page.Button("Сохранить задачу").ClickAsync();
            var title = page.GetByText("Изменена после перезапуска", new() { Exact = true });
            await Expect(title).ToBeVisibleAsync();
            await page.ReloadAsync();
            await OpenListAsync(page);
            await Expect(title).ToBeVisibleAsync();
        }
    }

    [TestMethod]
    public async Task FailedAndSuccessfulUpdatesKeepLocalData()
    {
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync();
        var first = await OpenReadyAsync(context);
        await AddListAsync(first);
        await AddTaskAsync(first, "Сохранена до обновления");
        var second = await OpenReadyAsync(context);
        await OpenListAsync(second);
        // Wait for the update check triggered by opening the second tab.
        await second.EvaluateAsync("async () => (await navigator.serviceWorker.getRegistration()).update().then(() => {})");

        using var newerRelease = new TestDirectory();
        await PrepareUpdateAsync(newerRelease.Path);
        site!.MissingAsset = "/icons/icon-192.png";
        site.UseRelease(newerRelease.Path);
        await first.Button("Проверить обновления").ClickAsync();
        await Expect(first.GetByText("Не удалось загрузить обновление.")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await Expect(first.Heading(List)).ToBeVisibleAsync();
        Assert.IsFalse(await first.EvaluateAsync<bool>("async () => Boolean((await navigator.serviceWorker.getRegistration()).waiting)"));

        site.MissingAsset = null;
        await first.Button("Проверить обновления").ClickAsync();
        await Expect(first.GetByText("Обновление готово.")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await first.CloseAsync();
        Assert.AreEqual(0, await second.Locator("meta[name='test-release']").CountAsync());
        Assert.IsTrue(await second.EvaluateAsync<bool>("async () => Boolean((await navigator.serviceWorker.getRegistration()).waiting)"));
        await second.CloseAsync();

        var page = await OpenReadyAsync(context);
        Assert.AreEqual("updated", await page.Locator("meta[name='test-release']").GetAttributeAsync("content"));
        await OpenListAsync(page);
        await Expect(page.GetByText("Сохранена до обновления", new() { Exact = true })).ToBeVisibleAsync();
    }

    private async Task<IPage> OpenReadyAsync(IBrowserContext context)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync(site!.App.Urls.Single());
        await Expect(page.GetByText("Офлайн-запуск готов", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = 20_000 });
        return page;
    }

    private static async Task AddListAsync(IPage page)
    {
        await page.Button("Новый список").ClickAsync();
        await page.GetByLabel("Название списка").FillAsync(List);
        await page.Button("Сохранить список").ClickAsync();
        await Expect(page.Heading(List)).ToBeVisibleAsync();
    }

    private static Task OpenListAsync(IPage page) => page.Navigation("Мои списки").Button(List, exact: false).ClickAsync();

    private static async Task AddTaskAsync(IPage page, string title)
    {
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync(title);
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(page.GetByText(title, new() { Exact = true })).ToBeVisibleAsync();
    }

    private static async Task PrepareUpdateAsync(string target)
    {
        var original = TestHosts.PublishedSite;
        foreach (var source in Directory.EnumerateFiles(original, "*", SearchOption.AllDirectories))
        {
            var file = Path.Combine(target, Path.GetRelativePath(original, source));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(source, file);
        }

        var index = Path.Combine(target, "index.html");
        var html = await File.ReadAllTextAsync(index);
        await File.WriteAllTextAsync(index, html.Replace("</head>", """<meta name="test-release" content="updated"></head>""",
            StringComparison.Ordinal));
        var manifest = Path.Combine(target, "service-worker-assets.js");
        const string prefix = "self.assetsManifest = ";
        var sourceManifest = (await File.ReadAllTextAsync(manifest)).Trim();
        var assets = JsonNode.Parse(sourceManifest[prefix.Length..^1])!;
        assets["version"] = assets["version"]!.GetValue<string>() + "-updated";
        var indexAsset = assets["assets"]!.AsArray().Single(asset => asset!["url"]!.GetValue<string>() == "index.html")!;
        var digest = Convert.ToBase64String(SHA256.HashData(await File.ReadAllBytesAsync(index)));
        indexAsset["hash"] = $"sha256-{digest}";
        await File.WriteAllTextAsync(manifest, prefix + assets.ToJsonString() + ";\n");
    }

    private sealed class PublishedSite : IAsyncDisposable
    {
        private readonly PhysicalFileProvider original;
        private volatile PhysicalFileProvider files;
        private readonly FileExtensionContentTypeProvider types = new();
        public WebApplication App { get; }
        public volatile bool Unreachable;
        public volatile string? MissingAsset;

        public PublishedSite(string root)
        {
            files = original = new PhysicalFileProvider(root);
            types.Mappings[".webmanifest"] = "application/manifest+json";
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            App = builder.Build();
            App.Run(ServeAsync);
        }

        public void UseRelease(string root) => files = new PhysicalFileProvider(root);

        private async Task ServeAsync(HttpContext context)
        {
            context.Response.Headers.CacheControl = "no-store";
            var path = context.Request.Path.Value;
            if (Unreachable || path == MissingAsset)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (path == ApiPath)
            {
                await context.Response.WriteAsJsonAsync(new { value = "network only" });
                return;
            }
            var file = files.GetFileInfo(path == "/" ? "index.html" : path ?? "");
            if (!file.Exists || file.IsDirectory)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = types.TryGetContentType(file.Name, out var type) ? type : "application/octet-stream";
            context.Response.ContentLength = file.Length;
            await context.Response.SendFileAsync(file, 0, file.Length, context.RequestAborted);
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            if (!ReferenceEquals(files, original)) files.Dispose();
            original.Dispose();
        }
    }
}
