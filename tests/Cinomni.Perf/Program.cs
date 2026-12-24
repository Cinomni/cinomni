using Cinomni.Perf;

// Usage:
//   Cinomni.Perf seed  [--database <name>] [--anchor yyyy-MM-dd] [--films <n>] [--series <n>]
//   Cinomni.Perf run   --host <Cinomni.Host.dll> --out <folder> [--label <text>] [--client current|previous] [--quick]
//   Cinomni.Perf pages --host <Cinomni.Host.dll> --out <folder> [--label <text>] [--client current|previous]
//   Cinomni.Perf compare <result-a.json> <result-b.json>
if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: Cinomni.Perf <seed|run|pages|compare> [options]");
    return 2;
}

var options = new Options(args.Skip(1));
try
{
    switch (args[0])
    {
        case "seed":
            return await new Seeder(options).RunAsync();
        case "run":
            return await new Runner(options).RunAsync();
        case "pages":
            return await new PagesRunner(options).RunAsync();
        case "compare":
            return Compare.Run(args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal) && a != options.Get("markdown")).ToArray(), options.Get("markdown"));
        default:
            Console.Error.WriteLine($"Unknown command '{args[0]}'.");
            return 2;
    }
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception);
    return 1;
}
