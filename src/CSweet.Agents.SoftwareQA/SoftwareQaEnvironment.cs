namespace CSweet.Agents.SoftwareQA;

internal static class SoftwareQaEnvironment
{
    internal const string SeparateCompute = "QA verification requires separate compute.";
    internal const string SeparateBrowserCompute = "Browser verification requires separate compute.";
    internal const string ExternalRunnerRequired =
        "This assignment explicitly requires separate test compute. The delivery owner must route the exact candidate to an approved separate test runner before QA can accept it.";

    internal static bool RequiresSeparateCompute(IReadOnlyList<string>? requirements) =>
        requirements?.Any(requirement => requirement is SeparateCompute or SeparateBrowserCompute) == true;

    internal static void RequireLocalVerification(IReadOnlyList<string>? approvedRequirements)
    {
        if (RequiresSeparateCompute(approvedRequirements))
            throw new InvalidOperationException(ExternalRunnerRequired);
    }

    internal static void UsePreparedBrowser(IDictionary<string, string?> environment)
    {
        const string browsers = "/usr/lib/csweet/toolchains/node-typescript/browsers";
        if (!OperatingSystem.IsLinux() || !Directory.Exists(browsers)) return;
        environment["PLAYWRIGHT_BROWSERS_PATH"] = browsers;
        foreach (var browser in Directory.EnumerateDirectories(browsers, "chromium-*").OrderDescending(StringComparer.Ordinal))
        {
            var executable = Path.Combine(browser, "chrome-linux64", "chrome");
            if (!File.Exists(executable)) continue;
            environment["CHROME_BIN"] = executable;
            environment["CHROMIUM_PATH"] = executable;
            break;
        }
    }
}
