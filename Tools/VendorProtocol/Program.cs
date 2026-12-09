using DSPiConsole.Tools.VendorProtocol;

// Regenerates DSPiConsole.Usb/Protocol/VendorCommands.g.cs from dspi_commands.json.
//   dotnet run --project Tools/VendorProtocol            write the file
//   dotnet run --project Tools/VendorProtocol -- --check  exit 1 if it is out of date

bool check = args.Contains("--check");

var dir = new DirectoryInfo(AppContext.BaseDirectory);
while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DSPiConsole.sln")))
    dir = dir.Parent;
if (dir is null)
{
    Console.Error.WriteLine("Could not find the repository root (DSPiConsole.sln).");
    return 2;
}

string protocolDir = Path.Combine(dir.FullName, "DSPiConsole.Usb", "Protocol");
string registry = Path.Combine(protocolDir, "dspi_commands.json");
string output = Path.Combine(protocolDir, "VendorCommands.g.cs");

string generated = VendorCommandGenerator.Generate(File.ReadAllText(registry));

if (check)
{
    string current = File.Exists(output) ? File.ReadAllText(output).Replace("\r\n", "\n") : "";
    if (current == generated)
    {
        Console.WriteLine("VendorCommands.g.cs is up to date.");
        return 0;
    }
    Console.Error.WriteLine("VendorCommands.g.cs is out of date: run the generator.");
    return 1;
}

File.WriteAllText(output, generated);
Console.WriteLine($"Wrote {output}");
return 0;
