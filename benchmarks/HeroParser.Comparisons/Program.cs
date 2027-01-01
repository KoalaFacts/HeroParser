using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using HeroParser;
using HeroParser.Comparisons;

CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

// A child process measures one pair of format and record; see "How it measures" in README.md.
if (args is ["--child", var childFormat, var childRecord])
{
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    using var comparison = Catalog.Create(childFormat, childRecord);
    Measurement.Run(childFormat, childRecord, comparison);
    return 0;
}

// Only checks that every library reads and writes the right values; no timing.
if (args is ["--check"])
{
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    int wrong = 0;
    foreach (var (format, record) in Catalog.All)
    {
        using var comparison = Catalog.Create(format, record);
        try
        {
            foreach (int rows in new[] { 1, 100, 1_000 })
                comparison.Prepare(rows);
        }
        catch (Exception e)
        {
            wrong++;
            Console.WriteLine($"{format}/{record}: {e.GetType().Name}: {e.Message}");
        }
    }
    Console.WriteLine($"{Catalog.All.Count() - wrong} of {Catalog.All.Count()} comparisons are correct.");
    return wrong == 0 ? 0 : 1;
}

string filter = args.Length > 0 ? args[0] : "";
string output = args.Length > 1 ? args[1] : "comparison-results";
Directory.CreateDirectory(output);

var results = new List<Result>();
var failures = new List<string>();
foreach (var (format, record) in Catalog.All.Where(x => $"{x.Format}/{x.Record}".Contains(filter, StringComparison.OrdinalIgnoreCase)))
{
    Console.WriteLine($"{format}/{record}");
    // `dotnet HeroParser.Comparisons.dll` makes dotnet itself the process path.
    bool hosted = Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
    var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
    if (hosted)
        start.ArgumentList.Add(typeof(Measurement).Assembly.Location);
    foreach (string argument in new[] { "--child", format, record })
        start.ArgumentList.Add(argument);

    using var child = Process.Start(start)!;
    while (child.StandardOutput.ReadLine() is { } line)
        if (Result.TryParse(line, out var result))
            results.Add(result);
    child.WaitForExit();
    if (child.ExitCode != 0)
        failures.Add($"{format}/{record}");
}

string machine = $"{Cpu.Name()}, {Environment.ProcessorCount} logical cores, {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, .NET {Environment.Version}, {Hardware.GetHardwareInfo()}, {(Vector512.IsHardwareAccelerated ? 512 : Vector256.IsHardwareAccelerated ? 256 : 128)}-bit vectors";
string report = Report.Create(machine, results, failures);
File.WriteAllLines(Path.Combine(output, "results.tsv"), results.Select(r => r.ToString()).Prepend(Result.HEADER));
File.WriteAllText(Path.Combine(output, "report.md"), report);
Console.WriteLine();
Console.WriteLine(report);
return failures.Count == 0 && results.Count > 0 ? 0 : 1;
