using ValenceWorks.Rivetline;

var prepare = args is ["--prepare", ..];
if (prepare) args = args[1..];
if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("Usage: LocalConsumer [--prepare] RECIPE OUTPUT [LOCK]");
    return 2;
}

var lockPath = args.ElementAtOrDefault(2);
var builder = new DistributionBuilder();
var request = new DistributionBuildRequest(
    RecipePath: args[0],
    OutputDirectory: args[1],
    LockPath: lockPath,
    RequireLock: lockPath is not null);
if (prepare)
{
    var prepared = await builder.PrepareAsync(request);
    Console.WriteLine(prepared.LockPath);
    Console.WriteLine(prepared.ReceiptPath);
    return 0;
}
var result = await builder.BuildAsync(request);
Console.WriteLine(result.LockPath);
Console.WriteLine(result.ReceiptPath);
return 0;
