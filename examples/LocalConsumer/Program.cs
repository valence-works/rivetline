using ValenceWorks.Rivetline;

if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("Usage: LocalConsumer RECIPE OUTPUT [LOCK]");
    return 2;
}

var lockPath = args.ElementAtOrDefault(2);
IDistributionBuilder builder = new DistributionBuilder();
var request = new DistributionBuildRequest(
    RecipePath: args[0],
    OutputDirectory: args[1],
    LockPath: lockPath,
    RequireLock: lockPath is not null);
var result = await builder.BuildAsync(request);
Console.WriteLine(result.LockPath);
Console.WriteLine(result.ReceiptPath);
return 0;
