if (args is ["check-database"])
{
    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TDW_TEST_POSTGRES")))
    {
        return 0;
    }

    Console.Error.WriteLine("Задайте TDW_TEST_POSTGRES для отдельной тестовой базы PostgreSQL.");
    return 1;
}

if (args is ["install", ..])
{
    return Microsoft.Playwright.Program.Main(args);
}

Console.Error.WriteLine("Use 'install [options] chromium' to install Chromium or 'check-database' to validate the test environment.");
return 2;
