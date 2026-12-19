using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace ToDoWizard.Web.E2E;

internal static class BrowserControls
{
    public static ILocator Button(this IPage page, string name, bool exact = true) =>
        page.GetByRole(AriaRole.Button, new() { Name = name, Exact = exact });

    public static ILocator Button(this IPage page, Regex name) =>
        page.GetByRole(AriaRole.Button, new() { NameRegex = name });

    public static ILocator Button(this ILocator area, string name, bool exact = true) =>
        area.GetByRole(AriaRole.Button, new() { Name = name, Exact = exact });

    public static ILocator Button(this ILocator area, Regex name) =>
        area.GetByRole(AriaRole.Button, new() { NameRegex = name });

    public static ILocator Heading(this IPage page, string name) =>
        page.GetByRole(AriaRole.Heading, new() { Name = name, Exact = true });

    public static ILocator Navigation(this IPage page, string name) =>
        page.GetByRole(AriaRole.Navigation, new() { Name = name, Exact = true });

    public static ILocator Checkbox(this IPage page, string name) =>
        page.GetByRole(AriaRole.Checkbox, new() { Name = name, Exact = true });

    public static ILocator Checkbox(this ILocator area, string name) =>
        area.GetByRole(AriaRole.Checkbox, new() { Name = name, Exact = true });
}
