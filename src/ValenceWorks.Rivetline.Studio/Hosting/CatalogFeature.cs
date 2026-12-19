using CShells.Features;

namespace ValenceWorks.Rivetline.Studio.Hosting;

[ShellFeature("Studio.Catalog")]
public sealed class CatalogFeature(WebApplicationBuilder builder) : IStudioHost
{
    public void ConfigureServices(IServiceCollection services)
    {
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = CatalogClient.Limit);
    }

    public void Configure(WebApplication app)
    {
        CatalogHost.Map(app);
    }
}
