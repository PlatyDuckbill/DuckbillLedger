using System.Diagnostics;
using System.Text.Json;

/// <summary>Runs the scenarios of this program in a few processes at the same time.</summary>
internal static class ScenarioGroups
{
    public const int Count = 4;

    // The slowest scenario has the first group to itself. The next ones are spread over the other groups.
    private static readonly string[] Slow = ["HistoricalBalanceScenarios", "StorageScenarios", "ActivityScenarios"];
    public static int Of(string name, int index, int groups) => name == "DresserScenarios" ? 0 : 1 + (Array.IndexOf(Slow, name) is var place && place >= 0 ? place : index) % (groups - 1);

    public static async Task<(int Passed, int Scenarios)> RunAsync(string root, int scenarios)
    {
        var program = Environment.ProcessPath ?? throw new InvalidOperationException("The check program is unknown.");
        var first = string.Equals(Path.GetFileNameWithoutExtension(program), "dotnet", StringComparison.OrdinalIgnoreCase) ? [typeof(ScenarioGroups).Assembly.Location] : Array.Empty<string>();
        async Task<string> Run(int group)
        {
            using var process = Process.Start(new ProcessStartInfo(program, [.. first, "--group", group.ToString(), Count.ToString(), root]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(); Console.Write(await output);
            return process.ExitCode == 0 ? "" : $"Group {group} failed ({process.ExitCode}): {await error}";
        }
        var failures = (await Task.WhenAll(Enumerable.Range(0, Count).Select(Run))).Where(text => text.Length > 0).ToArray();
        if (failures.Length > 0) throw new InvalidOperationException(string.Join("\n", failures));
        var passed = 0; var ran = 0;
        for (var group = 0; group < Count; group++)
        {
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, $"group-{group}.json")));
            passed += result.RootElement.GetProperty("Passed").GetInt32(); ran += result.RootElement.GetProperty("Scenarios").GetInt32();
        }
        if (ran != scenarios) throw new InvalidOperationException($"Only {ran} of {scenarios} scenarios ran.");
        return (passed, ran);
    }
}
