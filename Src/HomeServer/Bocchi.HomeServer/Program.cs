using System.Globalization;

using Bocchi.Generator;
using Bocchi.Generator.State;
using Bocchi.Generator.Theme;
using Bocchi.HomeServer;
using Bocchi.HomeServer.Build;
using Bocchi.HomeServer.Components;
using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Data.State;
using Bocchi.HomeServer.Hosting;
using Bocchi.HomeServer.Maintenance;
using Bocchi.HomeServer.Security;
using Bocchi.HomeServer.Services;
using Bocchi.HomeServer.Services.Ai;
using Bocchi.HomeServer.Services.Git;
using Bocchi.HomeServer.Services.Publishing;
using Bocchi.Workspace;
using Bocchi.Workspace.DependencyInjection;
using Bocchi.Workspace.State;

using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Serilog;

// 文件日志保留 SourceContext 与结构化属性，便于排查 console 里被筛掉的框架细节。
const string FileLogOutputTemplate =
    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}";

// Bootstrap logger so any failure during configuration is captured.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting Bocchi Home Server");

    var builder = WebApplication.CreateBuilder(args);

    // DataRoot 必须先解析：数据库、密钥、日志和内容 workspace 路径都从这里派生。
    // 解析结果写回配置，后续 BocchiDataOptions 拿到的一定是绝对路径。
    var dataRoot = DataRootResolver.Resolve(builder.Configuration, builder.Environment);
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [DataRootResolver.ConfigurationKey] = dataRoot,
    });
    var dataLayout = new BocchiDataLayout(dataRoot);

    // backup / restore 在启动流程（初始化 DataRoot、迁移数据库）之前执行并直接退出。
    if (MaintenanceCli.IsMaintenanceCommand(args))
    {
        Environment.ExitCode = MaintenanceCli.Run(args, dataLayout, Console.Out);
        return;
    }

    // 服务运行期间独占 DataRoot：同一数据目录不能起两个服务，restore 也会因此拒绝执行。
    using var dataRootLock = DataRootLock.TryAcquire(dataRoot)
        ?? throw new BocchiStartupException($"数据目录 {dataRoot} 正被另一个 Bocchi 进程使用（服务或 restore）。请先停止它再启动。");

    // 能提前发现的配置错误在这里抛出，不要等到迁移或迁移前快照做了一半才失败。
    var reverseProxy = builder.Configuration.GetSection(ReverseProxyOptions.SectionName).Get<ReverseProxyOptions>()
        ?? new ReverseProxyOptions();
    reverseProxy.ApplyTo(new ForwardedHeadersOptions());
    builder.Services.Configure<ForwardedHeadersOptions>(reverseProxy.ApplyTo);
    BackupOptions.EnsureValid(builder.Configuration);

    builder.Services.AddSingleton(dataLayout);
    builder.Services.AddBocchiData(builder.Configuration, _ => dataRoot);
    builder.Services.AddBocchiGenerator(builder.Configuration);
    builder.Services.PostConfigure<ThemeDevelopmentOptions>(options => options.EnvironmentName = builder.Environment.EnvironmentName);
    builder.Services.AddSingleton<BuildOrchestrator>();
    // Factory 同时注册 scoped DbContext（Identity/Blazor 用）和 singleton 工厂（内容/构建状态库用）。
    builder.Services.AddDbContextFactory<BocchiDbContext>((sp, options) =>
    {
        var layout = sp.GetRequiredService<BocchiDataLayout>();
        Directory.CreateDirectory(layout.StateDirectory);
        options.UseSqlite($"Data Source={layout.SqliteDatabasePath}");
    });
    builder.Services.AddSingleton<IContentStateStore, ContentStateStore>();
    builder.Services.AddSingleton<IBuildStateStore, BuildStateStore>();
    builder.Services.AddIdentity<BocchiUser, IdentityRole>(options =>
        {
            // Home Server 是本机私有工具，密码策略要安全但不过分劝退普通创作者。
            options.Password.RequiredLength = 8;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.User.RequireUniqueEmail = false;
            // 个人 Home Server 不强制复杂密码，但登录失败必须进入 Identity lockout 计数，避免无限试探。
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        })
        .AddEntityFrameworkStores<BocchiDbContext>()
        .AddDefaultTokenProviders();
    builder.Services.ConfigureApplicationCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/Denied";
    });
    builder.Services.AddAuthentication()
        .AddOAuth("github", _ => { })
        .AddOpenIdConnect("oidc", _ => { });
    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("Admin", policy => policy.RequireRole(BocchiRoleNames.Admin));
    });
    builder.Services.AddCascadingAuthenticationState();
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<ExternalLoginOptionsConfigurator>();
    builder.Services.AddSingleton<IConfigureOptions<OAuthOptions>>(sp => sp.GetRequiredService<ExternalLoginOptionsConfigurator>());
    builder.Services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>>(sp => sp.GetRequiredService<ExternalLoginOptionsConfigurator>());
    builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.SectionName));
    builder.Services.AddSingleton<DatabaseMigrator>();
    builder.Services.AddSingleton<SetupPendingAdminStore>();
    builder.Services.AddScoped<HomeServerSetupService>();
    builder.Services.AddScoped<DashboardGuideService>();
    builder.Services.AddScoped<DashboardSettingsService>();
    builder.Services.AddScoped<GitHubIntegrationSettingsService>();
    builder.Services.AddScoped<SiteProfileSettingsService>();
    builder.Services.AddScoped<DashboardTimeFormatter>();
    builder.Services.AddScoped<ExternalLoginSettingsService>();
    builder.Services.AddScoped<ThemeSettingsService>();
    builder.Services.AddScoped<LocalizationSettingsService>();
    builder.Services.AddScoped<CategoryTreeService>();
    builder.Services.Configure<GitHubDeviceFlowOptions>(builder.Configuration.GetSection(GitHubDeviceFlowOptions.SectionName));
    builder.Services.AddScoped<GitProviderConnectionService>();
    builder.Services.AddScoped<ContentWorkspaceRemoteService>();
    builder.Services.AddScoped<PublishPlanService>();
    builder.Services.AddScoped<PublishExecutionService>();
    builder.Services.AddScoped<IStaticSiteBuildRunner, StaticSiteBuildRunner>();
    builder.Services.AddHttpClient<GitHubPagesPublisher>();
    builder.Services.AddHttpClient<GitHubDeviceFlowService>();
    builder.Services.AddScoped<LocalDirectoryPublisher>();
    builder.Services.AddScoped<IPublishTargetPublisher>(sp => sp.GetRequiredService<GitHubPagesPublisher>());
    builder.Services.AddScoped<IPublishTargetPublisher>(sp => sp.GetRequiredService<LocalDirectoryPublisher>());
    builder.Services.AddScoped<NavigationMenuService>();
    builder.Services.AddScoped<ThemeMigrationService>();
    builder.Services.AddScoped<DashboardAiClient>();
    builder.Services.AddSingleton<DashboardLocalizationService>();
    builder.Services.AddScoped<ContentEditingService>();
    builder.Services.AddScoped<ContentAssetService>();
    builder.Services.AddScoped<ContentLanguageVersionService>();
    builder.Services.AddScoped<EditorDraftService>();
    builder.Services.AddScoped<NoteCreationService>();
    builder.Services.AddScoped<FriendLinksService>();
    builder.Services.AddScoped<PreviewRouteMapService>();
    builder.Services.AddScoped<PreviewHost>();
    builder.Services.Configure<RequestLocalizationOptions>(options =>
    {
        // Dashboard UI language 是后台偏好；当前只让 RequestLocalization 影响 Admin 文案，不进入 Theme Contract。
        var cultures = DashboardLocalizationService.SupportedDashboardLanguages
            .Select(x => CultureInfo.GetCultureInfo(x.Code))
            .ToArray();
        options.DefaultRequestCulture = new RequestCulture(DashboardLocalizationService.DefaultLanguageCode);
        options.SupportedCultures = cultures;
        options.SupportedUICultures = cultures;
    });

    // 密钥固定放在 DataRoot 下并固定 ApplicationName：移动安装目录、升级二进制或换容器后，
    // 已加密的 token / client secret 仍能解密。keys 目录必须和数据库一起备份。
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataLayout.DataProtectionKeysDirectory))
        .SetApplicationName(ServerInfo.DataProtectionApplicationName);

    if (!builder.Environment.IsEnvironment("Testing"))
    {
        builder.Host.UseSerilog((context, services, configuration) =>
        {
            var layout = services.GetRequiredService<BocchiDataLayout>();
            Directory.CreateDirectory(layout.LogsDirectory);
            configuration
                .ReadFrom.Configuration(context.Configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext()
                .WriteTo.File(
                    Path.Combine(layout.LogsDirectory, "home-server-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: FileLogOutputTemplate,
                    formatProvider: CultureInfo.InvariantCulture);
        });
    }

    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();

    builder.Services.AddHealthChecks();

    var app = builder.Build();

    // 启动时执行：可选自动初始化 + 应用 EF Core migration。
    using (var scope = app.Services.CreateScope())
    {
        var sp = scope.ServiceProvider;
        var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<BocchiDataOptions>>().Value;
        if (options.AutoInitialize)
        {
            await sp.GetRequiredService<BocchiDataInitializer>().InitializeAsync();
        }

        await sp.GetRequiredService<HomeServerSetupService>().EnsureDatabaseAsync();
    }

    // 最先处理转发头：之后的日志、HSTS、同源守卫、OAuth 回调都看到代理前的真实 scheme/host/客户端 IP。
    app.UseForwardedHeaders();

    if (!app.Environment.IsEnvironment("Testing"))
    {
        app.UseSerilogRequestLogging(options =>
        {
            options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
            {
                diagnosticContext.Set("RemoteIp", httpContext.Connection.RemoteIpAddress?.ToString());
            };
        });
    }

    if (!app.Environment.IsDevelopment())
    {
        app.UseExceptionHandler("/Error", createScopeForErrors: true);
        app.UseHsts();
    }

    app.UseRequestLocalization();
    app.UseAntiforgery();
    app.UseBocchiSetupGate();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseBocchiAdminGate();

    app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

    app.MapStaticAssets();

    app.MapHealthChecks("/healthz", new HealthCheckOptions
    {
        ResponseWriter = static async (httpContext, report) =>
        {
            httpContext.Response.ContentType = "text/plain; charset=utf-8";
            await httpContext.Response.WriteAsync(report.Status.ToString());
        },
    });

    app.MapBocchiAccountEndpoints();
    app.MapBocchiMaintenanceEndpoints();
    app.MapBocchiFriendAvatar();
    app.MapDashboardLocalizationEndpoints();
    app.MapDashboardHomeEndpoints();
    app.MapContentAssetEndpoints();

    app.MapBuildEndpoints();

    app.MapGet("/", (PreviewHost preview, CancellationToken cancellationToken)
            => preview.RenderAsync(null, cancellationToken))
        .RequireAuthorization();

    app.MapRazorComponents<App>()
        .AddInteractiveServerRenderMode();

    app.MapGet("/{**previewPath}", RenderPreviewOrStaticAssetMissAsync);

    // CLI 子命令：`Bocchi.HomeServer -- build [--theme=...] [--include-drafts]` 跑完即退出。
    if (BuildCli.TryParse(args, out var cliOptions))
    {
        await using (app)
        {
            using var scope = app.Services.CreateScope();
            var exitCode = await BuildCli.RunAsync(scope.ServiceProvider, cliOptions, default);
            Environment.ExitCode = exitCode;
        }

        return;
    }

    app.Run();
}
catch (BocchiStartupException ex)
{
    Log.Fatal("{Message}", ex.Message);
    Environment.ExitCode = 1;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "Bocchi Home Server terminated unexpectedly");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>渲染前台 preview；后台静态资源缺失时明确 404，避免 catch-all 返回 HTML 污染 JS/manifest/JSON 请求。</summary>
static Task<IResult> RenderPreviewOrStaticAssetMissAsync(
    HttpContext context,
    string? previewPath,
    PreviewHost preview,
    CancellationToken cancellationToken)
{
    if (HomeServerStaticAssetPaths.IsHomeServerAsset(context.Request.Path))
    {
        context.Features.Get<IStatusCodePagesFeature>()?.Enabled = false;
        return Task.FromResult<IResult>(Results.NotFound());
    }

    if (context.User.Identity?.IsAuthenticated != true)
    {
        return Task.FromResult<IResult>(Results.Challenge());
    }

    return preview.RenderAsync(previewPath, cancellationToken);
}

/// <summary>
/// 入口类型。声明为 <c>partial</c> 是为了让集成测试中的
/// <see cref="Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory{TEntryPoint}"/> 能够引用顶层程序。
/// </summary>
public partial class Program;
