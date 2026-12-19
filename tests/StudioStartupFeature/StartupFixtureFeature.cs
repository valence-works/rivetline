using CShells.AspNetCore.Features;
using CShells.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Rivetline.Studio.StartupFixture;

[ShellFeature("StartupFixture")]
public sealed class StartupFixtureFeature : IWebShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment)
        => endpoints.MapGet("/startup-fixture", () => "Loaded from a deployment feed.");
}
