using System.Text;
using Tools.VendorProtocol;

static string FindRepoRoot()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Protocol", "dspi_commands.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
    }
    throw new DirectoryNotFoundException("Could not locate repo root containing Protocol/dspi_commands.json.");
}

var checkOnly = args.Contains("--check");
var repoRoot = FindRepoRoot();
var inputPath = Path.Combine(repoRoot, "Protocol", "dspi_commands.json");
var outputPath = Path.Combine(repoRoot, "DSPiConsole.Core", "Protocol", "VendorCommands.g.cs");

var json = File.ReadAllText(inputPath, Encoding.UTF8);
var generated = VendorCommandGenerator.Generate(json, out var commandCount, out var pageCount);
var existing = File.Exists(outputPath)
    ? File.ReadAllText(outputPath, Encoding.UTF8).Replace("\r\n", "\n")
    : null;

if (checkOnly)
{
    if (existing == generated)
        return 0;

    Console.Error.WriteLine($"{outputPath} is stale: run dotnet run --project Tools/VendorProtocol");
    return 1;
}

if (existing == generated)
{
    Console.WriteLine($"{outputPath} is up to date");
    return 0;
}

File.WriteAllText(outputPath, generated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
Console.WriteLine($"wrote {outputPath}: {commandCount} commands on {pageCount} pages");
return 0;
