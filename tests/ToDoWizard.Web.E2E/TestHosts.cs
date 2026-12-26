using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Web.E2E;

[TestClass]
public sealed class TestHosts
{
    private static readonly Lazy<Task<LocalProcess>> Dev = new(() => LocalProcess.ListenAsync(
        ["run", "--project", "src/ToDoWizard.Web", "-c", "Release", "--no-build", "--no-launch-profile"],
        new Dictionary<string, string>
        {
            ["ASPNETCORE_URLS"] = "http://127.0.0.1:0",
            ["ASPNETCORE_ENVIRONMENT"] = "Development",
        }));

    public static async Task<IBrowserType> EngineAsync()
    {
        var playwright = await Playwright.Value;
        return Environment.GetEnvironmentVariable("TDW_BROWSER") switch
        {
            null or "" or "chromium" => playwright.Chromium,
            "firefox" => playwright.Firefox,
            "webkit" => playwright.Webkit,
            var value => throw new InvalidOperationException($"Unknown browser: {value}")
        };
    }

    public static string Repository { get; } = FindRepository();
    public static string PublishedSite { get; } = Path.Combine(Repository, "src/ToDoWizard.Web/bin/Release/net10.0/publish/wwwroot");
    public static Lazy<Task<IPlaywright>> Playwright { get; } = new(Microsoft.Playwright.Playwright.CreateAsync);

    public static async Task<string> DevUrlAsync() => (await Dev.Value).Url;

    public static string RequirePublishedSite()
    {
        Assert.IsTrue(File.Exists(Path.Combine(PublishedSite, "service-worker-assets.js")),
            "Run dotnet publish src/ToDoWizard.Web --configuration Release before the PWA tests.");
        return PublishedSite;
    }

    [AssemblyCleanup]
    public static async Task StopAsync()
    {
        if (Dev.IsValueCreated && Dev.Value.IsCompletedSuccessfully) (await Dev.Value).Dispose();
        if (Playwright.IsValueCreated && Playwright.Value.IsCompletedSuccessfully) (await Playwright.Value).Dispose();
    }

    private static string FindRepository()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ToDoWizard.slnx"))) return directory.FullName;
        }
        throw new DirectoryNotFoundException("ToDoWizard.slnx was not found from the test output directory.");
    }
}

internal sealed class TestDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("todowizard-e2e-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

internal sealed class LocalProcess : IDisposable
{
    private readonly Process process;
    public string Url { get; private set; } = "";

    private LocalProcess(Process process) => this.process = process;

    public static async Task<LocalProcess> ListenAsync(string[] arguments, Dictionary<string, string> environment)
    {
        var (process, address, output) = Start(arguments, environment);
        var server = new LocalProcess(process);
        try
        {
            var completed = await Task.WhenAny(address, process.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(30));
            if (completed != address) throw new InvalidOperationException(string.Join(Environment.NewLine, output));
            server.Url = await address;
            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public static async Task RunAsync(string[] arguments, Dictionary<string, string> environment)
    {
        var (process, _, output) = Start(arguments, environment);
        using var command = new LocalProcess(process);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, process.ExitCode, string.Join(Environment.NewLine, output));
    }

    private static (Process Process, Task<string> Address, ConcurrentQueue<string> Output) Start(string[] arguments,
        Dictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = TestHosts.Repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        foreach (var (name, value) in environment) startInfo.Environment[name] = value;

        var output = new ConcurrentQueue<string>();
        var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += ReadLine;
        process.ErrorDataReceived += ReadLine;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return (process, address.Task, output);

        void ReadLine(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is not { } line) return;
            output.Enqueue(line);
            var match = Regex.Match(line, @"Now listening on: (https?://127\.0\.0\.1:\d+)");
            if (match.Success) address.TrySetResult(match.Groups[1].Value);
        }
    }

    public void Dispose()
    {
        if (!process.HasExited)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            process.WaitForExit();
        }
        process.Dispose();
    }
}

internal sealed class SyncTestHost : IDisposable
{
    private static readonly string[] Command =
        ["run", "--project", "src/ToDoWizard.Server", "-c", "Release", "--no-build", "--no-launch-profile"];
    private readonly TestDirectory directory = new();
    private LocalProcess? server;
    private Dictionary<string, string> environment = new();

    public string Url => server!.Url;
    public string CertificatePin { get; private set; } = "";

    public static async Task<SyncTestHost> StartAsync()
    {
        var connection = Environment.GetEnvironmentVariable("TDW_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(connection))
        {
            Assert.Inconclusive("Set TDW_TEST_POSTGRES to run browser sync tests.");
        }

        var host = new SyncTestHost();
        try
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var addresses = new SubjectAlternativeNameBuilder();
            addresses.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(addresses.Build());
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            var certPath = Path.Combine(host.directory.Path, "localhost.pfx");
            await File.WriteAllBytesAsync(certPath, cert.Export(X509ContentType.Pfx));
            host.CertificatePin = Convert.ToBase64String(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));

            host.environment = new Dictionary<string, string>
            {
                ["ConnectionStrings__PostgreSql"] = connection!,
                ["Registration__Enabled"] = "true",
                ["Session__KeyDirectory"] = Path.Combine(host.directory.Path, "session-keys"),
                ["Web__Root"] = TestHosts.RequirePublishedSite(),
                ["ASPNETCORE_URLS"] = "https://127.0.0.1:0",
                ["ASPNETCORE_ENVIRONMENT"] = "Production",
                ["ASPNETCORE_Kestrel__Certificates__Default__Path"] = certPath,
                ["Logging__LogLevel__Microsoft.EntityFrameworkCore"] = "Warning",
            };
            await LocalProcess.RunAsync([.. Command, "--", "--migrate"], host.environment);
            host.server = await LocalProcess.ListenAsync(Command, host.environment);
            return host;
        }
        catch
        {
            host.Dispose();
            throw;
        }
    }

    public Task RotateJournalsAsync() => LocalProcess.RunAsync([.. Command, "--", "--rotate-journal-epochs"], environment);

    public void Dispose()
    {
        server?.Dispose();
        directory.Dispose();
    }
}
