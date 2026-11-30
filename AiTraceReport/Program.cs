using System.Globalization;
using AiTraceReport;

const string usage = """
    Summary of an AI trace (server option --ai-trace) for checking yielding to players.

    Usage: AiTraceReport <trace.jsonl | folder> [--window <seconds>] [--list <count>]
      folder      the newest ai_trace_*.jsonl in it
      --window    list a lane change back towards the passing lane this soon after moving over (default 20)
      --list      examples listed per section (default 10)

    The trace can be read while the server is still writing it.
    """;

string? path = null;
double window = 20;
int listCount = 10;

for (int i = 0; i < args.Length; i++)
{
    string arg = args[i];
    if (arg is "-h" or "--help" or "/?")
    {
        Console.WriteLine(usage);
        return 0;
    }

    if (arg == "--window" && i + 1 < args.Length
        && double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double windowValue) && windowValue > 0)
    {
        window = windowValue;
        i++;
    }
    else if (arg == "--list" && i + 1 < args.Length && int.TryParse(args[i + 1], out int listValue) && listValue >= 0)
    {
        listCount = listValue;
        i++;
    }
    else if (path == null && !arg.StartsWith("--", StringComparison.Ordinal))
    {
        path = arg;
    }
    else
    {
        Console.Error.WriteLine($"Unknown or invalid argument: {arg}");
        Console.Error.WriteLine(usage);
        return 2;
    }
}

if (path == null)
{
    Console.Error.WriteLine(usage);
    return 2;
}

string? file = path;
if (Directory.Exists(path))
{
    file = new DirectoryInfo(path).GetFiles("ai_trace_*.jsonl").OrderBy(f => f.LastWriteTimeUtc).LastOrDefault()?.FullName;
    if (file == null)
    {
        Console.Error.WriteLine($"No ai_trace_*.jsonl in {path}");
        return 1;
    }
}
else if (!File.Exists(path))
{
    Console.Error.WriteLine($"Not found: {path}");
    return 1;
}

var trace = new TraceAnalyzer(window);
using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
using (var reader = new StreamReader(stream))
{
    while (reader.ReadLine() is { } line)
    {
        trace.ProcessLine(line);
    }
}
trace.Finish();

Report.Write(trace, Console.Out, Path.GetFileName(file), listCount);
return 0;
