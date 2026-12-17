using System.Net;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using OpenUI;
using OpenUI.Inventory;
using OpenUI.Shared;

await Site.Build(args).RunAsync();

public static class Site
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null, WebApplicationOptions? options = null)
    {
        var builder = WebApplication.CreateBuilder(options ?? new() { Args = args });
        var services = builder.Services;
        var components = services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddAuthorization();
        services.AddHttpClient("parts", (provider, client) =>
        {
            client.BaseAddress = provider.GetRequiredService<Uri>();
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped(s => new ApiSession(s.GetRequiredService<IHttpClientFactory>().CreateClient("parts"),
            s.GetRequiredService<AuthenticationStateProvider>()));
        services.AddScoped<PartQueries>();
        services.AddScoped<PartCommands>();
        services.AddScoped<PartSiteQueries>();
        services.AddScoped<PartSiteCommands>();
        services.AddScoped<PartWarehouseQueries>();
        services.AddScoped<PartWarehouseCommands>();
        services.AddScoped<RevisionQueries>();
        services.AddScoped<RevisionCommands>();
        services.AddScoped<PartGroupQueries>();
        services.AddScoped<PartGroupCommands>();
        services.AddScoped<ProductFamilyQueries>();
        services.AddScoped<ProductFamilyCommands>();
        configure?.Invoke(builder);
        var config = builder.Configuration;
        var key = builder.Environment.IsDevelopment() ? config["Api:DevelopmentKey"] : null;
        if (!Uri.TryCreate(config["Api:Origin"], UriKind.Absolute, out var origin) || origin.Scheme != "https" ||
            origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            key != null && (!origin.IsLoopback || key.Length < 32))
            throw new InvalidOperationException("Configure an HTTPS API origin. Development keys require loopback and at least 32 characters.");
        services.AddSingleton(origin);
        var authority = config["Authentication:Authority"];
        var audience = config["Authentication:Audience"];
        if (key is null && (!Uri.TryCreate(authority, UriKind.Absolute, out var issuer) || issuer.Scheme != "https" || string.IsNullOrWhiteSpace(audience)))
            throw new InvalidOperationException("Configure an HTTPS authority and API audience.");
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
        {
            jwt.Authority = authority;
            jwt.Audience = audience;
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
            jwt.SaveToken = false;
            jwt.IncludeErrorDetails = false;
            jwt.Events.OnTokenValidated = context =>
            {
                var principal = context.Principal!;
                foreach (var claim in new[] { "tenant_id", "company_id", "user_id" })
                    if (!Guid.TryParse(principal.FindFirst(claim)?.Value, out var id) || id == Guid.Empty)
                    {
                        context.Fail("Missing user scope.");
                        return Task.CompletedTask;
                    }
                context.Principal = new ApiUser(principal, context.Request.Headers.Authorization.ToString()[7..].Trim(), context.SecurityToken.ValidTo);
                return Task.CompletedTask;
            };
        });
        if (key is null)
        {
            components.AddHubOptions(options => options.AddFilter(new FreshCircuitFilter()));
            services.Configure<Microsoft.AspNetCore.Components.Server.CircuitOptions>(options =>
            {
                options.DisconnectedCircuitMaxRetained = 0;
                options.PersistedCircuitInMemoryMaxRetained = 0;
            });
        }
        var app = builder.Build();
        if (!app.Environment.IsDevelopment()) app.UseHsts();
        app.UseExceptionHandler(handler => handler.Run(async ctx => {
            ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsync("Unable to open the workspace. Please retry.");
        }));
        app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps || key != null && (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip) ||
                !Uri.TryCreate("https://" + context.Request.Host, UriKind.Absolute, out var host) || !host.IsLoopback))
            {
                context.Response.StatusCode = 403;
                return;
            }
            if (context.Request.Headers.Origin is { Count: > 0 } origins && !string.Equals(origins.ToString(), "https://" + context.Request.Host, StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.CacheControl = "no-cache, no-store";
            context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
            await next();
        });
        app.UseStaticFiles();
        app.UseAuthentication();
        if (key != null)
        {
            var permissions = config.GetSection("Api:Permissions").Get<string[]>() ?? [];
            app.Use((context, next) => {
                context.User = ApiUser.Local(key, permissions);
                return next();
            });
        }
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode(options =>
        {
            if (key is null) options.ConfigureConnection = connection =>
            {
                connection.Transports = HttpTransportType.WebSockets;
                connection.CloseOnAuthenticationExpiration = true;
                connection.EnableAuthenticationRefresh = false;
            };
        }).RequireAuthorization();
        return app;
    }
}
