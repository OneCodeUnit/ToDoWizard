using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser")]
public sealed class WebSmokeTests
{
    [TestMethod]
    public async Task PublishedContainerLoadsTaskBoard()
    {
        if (Environment.GetEnvironmentVariable("TDW_IMAGE_URL") is not { Length: > 0 } url)
        {
            Assert.Inconclusive("Set TDW_IMAGE_URL for the running image.");
            return;
        }

        await using var browser = await (await TestHosts.EngineAsync()).LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.GotoAsync(url);
        await page.GetByText("Офлайн-запуск готов", new() { Exact = true }).WaitForAsync(new() { Timeout = 30_000 });
    }

    [TestMethod]
    public async Task IndexAndWebAssemblyBootAssetsAreServed()
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(await TestHosts.DevUrlAsync()),
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var index = await client.GetAsync("/");
        index.EnsureSuccessStatusCode();
        Assert.AreEqual("text/html", index.Content.Headers.ContentType?.MediaType);
        var html = await index.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "<title>ToDoWizard</title>");
        StringAssert.Contains(html, "id=\"app\"");
        var script = Regex.Match(html, "src=\"(_framework/blazor\\.webassembly\\.[\\w-]+\\.js)\"");
        Assert.IsTrue(script.Success, "Missing fingerprinted Blazor boot script");

        using var boot = await client.GetAsync(script.Groups[1].Value);
        boot.EnsureSuccessStatusCode();
        Assert.IsTrue(boot.Content.Headers.ContentType?.MediaType is "application/javascript" or "text/javascript");
        Assert.IsNotEmpty(await boot.Content.ReadAsByteArrayAsync());
        using var css = await client.GetAsync("/app.css");
        css.EnsureSuccessStatusCode();
        Assert.AreEqual("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.IsNotEmpty(await css.Content.ReadAsByteArrayAsync());
    }
}
