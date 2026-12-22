using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Npgsql;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed record CloudInviteInput(string Code);

internal static class CloudAuthentication
{
    private const string AccountClaim = "urn:rivetline:account";
    private const string Cookie = CookieAuthenticationDefaults.AuthenticationScheme;
    private const string Oidc = OpenIdConnectDefaults.AuthenticationScheme;

    internal static void AddCloudAccounts(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var issuer = HttpsOrigin(Required(config, "Cloud:Issuer"));
        var publicOrigin = HttpsOrigin(Required(config, "Cloud:PublicOrigin"));
        var clientId = Required(config, "Cloud:ClientId");
        var clientSecret = Required(config, "Cloud:ClientSecret");

        builder.Services.AddSingleton(_ =>
        {
            var database = new NpgsqlConnectionStringBuilder(Required(config, "Cloud:Database"))
            {
                GssEncryptionMode = GssEncryptionMode.Disable
            };
            if (!builder.Environment.IsDevelopment())
                database.SslMode = SslMode.VerifyFull;
            return NpgsqlDataSource.Create(database.ConnectionString);
        });
        builder.Services.AddSingleton<CloudAccounts>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CloudAccounts>());
        builder.Services.AddAuthorization();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("cloud-login", rule =>
            {
                rule.PermitLimit = 120;
                rule.Window = TimeSpan.FromMinutes(1);
            });
        });

        builder.Services.AddAuthentication(Cookie)
            .AddCookie(Cookie, options =>
            {
                options.Cookie.Name = "__Host-rivetline";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(Oidc, options =>
            {
                options.Authority = issuer;
                options.ClientId = clientId;
                options.ClientSecret = clientSecret;
                options.SignInScheme = Cookie;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.SaveTokens = false;
                options.Scope.Add("profile");
                options.Scope.Add("email");
                options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
                options.Events.OnRedirectToIdentityProvider = context =>
                {
                    context.ProtocolMessage.RedirectUri = publicOrigin + options.CallbackPath;
                    if (context.Properties.Items.ContainsKey("signup"))
                        context.ProtocolMessage.SetParameter("screen_hint", "signup");
                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = async context =>
                {
                    var claims = context.Principal;
                    var subject = claims?.FindFirstValue("sub");
                    var tokenIssuer = claims?.FindFirstValue("iss");
                    if (claims?.Identity is not ClaimsIdentity identity ||
                        subject is not { Length: > 0 and <= 1024 } ||
                        tokenIssuer is null ||
                        !string.Equals(tokenIssuer.TrimEnd('/'), issuer, StringComparison.Ordinal))
                    {
                        context.Fail("The identity provider returned an invalid account.");
                        return;
                    }

                    // A broker-issued account is identified by its issuer and subject, even when emails coincide.
                    var accounts = context.HttpContext.RequestServices.GetRequiredService<CloudAccounts>();
                    var account = await accounts.AccountAsync(new CloudIdentity(tokenIssuer, subject), context.HttpContext.RequestAborted);
                    identity.AddClaim(new Claim(AccountClaim, account.ToString("D")));
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse();
                    context.Response.Redirect("/?signin=failed");
                    return Task.CompletedTask;
                };
            });
    }

    internal static void MapCloudAccounts(this WebApplication app)
    {
        app.MapGet("/cloud", (HttpContext context) =>
        {
            var signedIn = AccountId(context.User) is not null;
            return Results.Ok(new
            {
                preview = true,
                workspaceSummary = true,
                signedIn,
                suggestedWorkspaceName = signedIn ? SuggestWorkspaceName(context.User) : null
            });
        }).AllowAnonymous();

        app.MapGet("/cloud/login", (bool? signup) =>
        {
            var properties = new AuthenticationProperties { RedirectUri = "/" };
            if (signup == true)
                properties.Items.Add("signup", "1");
            return Results.Challenge(properties, [Oidc]);
        }).AllowAnonymous().RequireRateLimiting("cloud-login");

        var api = app.MapGroup("/cloud").RequireAuthorization();
        api.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(Cookie);
            return Results.NoContent();
        });
        api.MapGet("/workspaces", async (HttpContext context, CloudAccounts accounts, CancellationToken token) =>
            Results.Ok(await accounts.ListAsync(AccountId(context.User)!.Value, token)));
        api.MapPost("/workspaces/{id:guid}/invite", async (Guid id, HttpContext context, CloudAccounts accounts, CancellationToken token) =>
            await accounts.InviteAsync(AccountId(context.User)!.Value, id, token) is { } code
                ? Results.Ok(new { code }) : Results.NotFound());
        api.MapPost("/workspaces/join", async (CloudInviteInput input, HttpContext context, CloudAccounts accounts, CancellationToken token) =>
            await accounts.JoinAsync(AccountId(context.User)!.Value, input.Code, token) is { } id
                ? Results.Ok(new { id }) : Results.BadRequest(new { error = "This workspace invitation has expired or was already used." }));
        api.MapPost("/workspaces", async (HttpContext context, CloudWorkspaceInput input, CloudAccounts accounts, CancellationToken token) =>
        {
            try
            {
                return Results.Ok(await accounts.CreateAsync(AccountId(context.User)!.Value, input, token));
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });
    }

    internal static string SuggestWorkspaceName(ClaimsPrincipal user)
    {
        // Some providers use the email address as the display name. Workspace names are shared with members.
        foreach (var claim in new[] { "given_name", "name" })
        {
            var value = user.FindFirstValue(claim)?.Trim();
            if (string.IsNullOrEmpty(value) || value.Contains('@') || value.Contains('|') || value.Any(char.IsControl))
                continue;

            var first = claim == "given_name" ? value : value.Split((char[]?)null, 2)[0];
            var suggestion = $"{first}’s workspace";
            if (suggestion.Length <= 60 && first.Any(char.IsLetter))
                return suggestion;
        }
        return "My workspace";
    }

    internal static Guid? AccountId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(AccountClaim), out var account) ? account : null;

    internal static string Required(IConfiguration config, string key) =>
        !string.IsNullOrWhiteSpace(config[key]) ? config[key]! :
            throw new InvalidOperationException($"Configure {key} for Studio Cloud.");

    private static string HttpsOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("The cloud issuer and public URL must be HTTPS origins.");
        return uri.GetLeftPart(UriPartial.Authority);
    }
}
