using ValenceWorks.Rivetline.Studio.Cloud;
using ValenceWorks.Rivetline.Studio.Hosting;

if (args is ["run-cloud-build", .. var taskArguments])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
    Environment.ExitCode = await CloudBuildTask.RunAsync(taskArguments, deadline.Token);
    return;
}

if (args is ["rewrite-cloud-catalog", .. var rewriteArguments])
{
    Environment.ExitCode = await CatalogRewrite.RunAsync(rewriteArguments);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var app = StudioHosting.Build(builder);
app.Run();
