using Slate.Cli;
using Slate.Engine.Kernel;

if (args.Length >= 1 && (args[0] == "--demo" || args[0] == "demo"))
{
    DemoScenario.Run();
    return;
}

if (args.Length >= 1 && args[0] == "--batch-json")
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine("Usage: slate --batch-json <statements.json>");
        Environment.ExitCode = 2;
    }
    else
    {
        Environment.ExitCode = BatchRunner.Run(args[1], Console.Out, Console.Error);
    }
    return;
}

using var db = new SlateDatabase();

if (args.Length >= 2 && args[0] == "-e")
{
    string query = args[1];
    var res = db.Execute(query);
    Console.WriteLine(TableFormatter.FormatResult(res));
    return;
}

var repl = new Repl(db);
repl.Run();
