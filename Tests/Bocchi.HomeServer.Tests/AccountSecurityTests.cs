using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;

using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Bocchi.HomeServer.Tests;

/// <summary>用真实 Identity 会话和 SQLite 检查外部登录的绑定归属。</summary>
public sealed class AccountSecurityTests
{
    private const string Link = "/Account/ExternalLogin/Link";
    private const string Callback = "/Account/ExternalLogin/LinkCallback";
    private const string LoginCallback = "/Account/ExternalLoginCallback";
    private const string Provider = "oidc";
    private const string ProviderKey = "test-provider-subject";
    private const string ExistingUser = "external-owner";
    private const string Password = IsolatedDataRootWebApplicationFactory.AdminPassword;

    [Fact]
    public async Task ExternalLink_RequiresSignInAtBothEndpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        using var baseFactory = new IsolatedDataRootWebApplicationFactory();
        using var factory = ConfigureProvider(baseFactory);
        await InitializeAsync(factory);
        using var client = CreateClient(factory);
        using var start = await client.PostAsync(Link, ProviderForm(), ct);
        using var callback = await client.GetAsync(Callback, ct);

        foreach (var response in new[] { start, callback })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Redirect);
            response.Headers.Location!.AbsolutePath.Should().Be("/Account/Login");
        }
    }

    [Fact]
    public async Task ExternalLink_RejectsCrossSiteFormAndUnavailableProvider()
    {
        var ct = TestContext.Current.CancellationToken;
        using var baseFactory = new IsolatedDataRootWebApplicationFactory();
        using var factory = ConfigureProvider(baseFactory);
        await InitializeAsync(factory, providerReady: false);
        using var client = await SignInAsync(factory, IsolatedDataRootWebApplicationFactory.AdminUserName);
        using var crossSite = new HttpRequestMessage(HttpMethod.Post, Link) { Content = ProviderForm() };
        crossSite.Headers.Add("Origin", "https://other.example");
        using var rejected = await client.SendAsync(crossSite, ct);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var unconfigured = await client.PostAsync(Link, ProviderForm(), ct);
        ExpectOutcome(unconfigured, "providerNotReady");
    }

    [Theory]
    [InlineData(null, "success")]
    [InlineData(ExistingUser, "alreadyLinked")]
    [InlineData(IsolatedDataRootWebApplicationFactory.AdminUserName, "conflict")]
    public async Task ExternalLink_CallbackPreservesOrCreatesTheExpectedOwner(string? previousOwner, string outcome)
    {
        using var baseFactory = new IsolatedDataRootWebApplicationFactory();
        using var factory = ConfigureProvider(baseFactory);
        await InitializeAsync(factory, previousOwner);
        // 已有非管理员用户也可以从授权端点完成自己的绑定。
        using var client = await SignInAsync(factory, ExistingUser);
        var ticket = await BeginLinkAsync(factory, client);
        using var result = await FinishLinkAsync(client, ticket);

        ExpectOutcome(result, outcome);
        AssertExternalCookieCleared(factory, result);

        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var owner = await users.FindByLoginAsync(Provider, ProviderKey);
        owner!.UserName.Should().Be(previousOwner ?? ExistingUser);
        if (previousOwner == IsolatedDataRootWebApplicationFactory.AdminUserName)
        {
            var current = await users.FindByNameAsync(ExistingUser);
            (await users.GetLoginsAsync(current!)).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ExternalLink_TicketBelongsToTheUserWhoStartedIt()
    {
        using var baseFactory = new IsolatedDataRootWebApplicationFactory();
        using var factory = ConfigureProvider(baseFactory);
        await InitializeAsync(factory);
        using var initiator = await SignInAsync(factory, IsolatedDataRootWebApplicationFactory.AdminUserName);
        using var otherUser = await SignInAsync(factory, ExistingUser);
        var ticket = await BeginLinkAsync(factory, initiator);
        using var result = await FinishLinkAsync(otherUser, ticket);

        ExpectOutcome(result, "externalMissing");
        AssertExternalCookieCleared(factory, result);

        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        (await users.FindByLoginAsync(Provider, ProviderKey)).Should().BeNull();
    }

    [Fact]
    public async Task ExternalLink_TicketCannotBeUsedAsExternalSignIn()
    {
        using var baseFactory = new IsolatedDataRootWebApplicationFactory();
        using var factory = ConfigureProvider(baseFactory);
        await InitializeAsync(factory, ExistingUser);
        using var initiator = await SignInAsync(factory, IsolatedDataRootWebApplicationFactory.AdminUserName);
        var ticket = await BeginLinkAsync(factory, initiator);
        using var client = CreateClient(factory);
        using var result = await FinishLinkAsync(client, ticket, LoginCallback);

        result.StatusCode.Should().Be(HttpStatusCode.Redirect);
        result.Headers.Location!.ToString().Should().StartWith("/Account/Login?message=");
        AssertExternalCookieCleared(factory, result);
        SetCookies(result).Should().NotContain(cookie => cookie.Name.Value == GetCookieName(factory, IdentityConstants.ApplicationScheme));
    }

    private static WebApplicationFactory<Program> ConfigureProvider(IsolatedDataRootWebApplicationFactory factory)
        => factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.PostConfigure<AuthenticationOptions>(options => options.SchemeMap[Provider].HandlerType = typeof(TestProviderHandler))));

    private static async Task InitializeAsync(
        WebApplicationFactory<Program> factory,
        string? previousOwner = null,
        bool providerReady = true)
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var setup = services.GetRequiredService<HomeServerSetupService>();
        var initial = await setup.CreateFirstAdminAsync(IsolatedDataRootWebApplicationFactory.AdminUserName, Password, null, ct);
        initial.Succeeded.Should().BeTrue();
        var users = services.GetRequiredService<UserManager<BocchiUser>>();
        var existing = new BocchiUser { UserName = ExistingUser };
        (await users.CreateAsync(existing, Password)).Succeeded.Should().BeTrue();

        if (providerReady)
        {
            var settings = services.GetRequiredService<ExternalLoginSettingsService>();
            await settings.SaveOidcAsync(true, "Test OIDC", "https://identity.example", "test-client", "test-secret",
                null, null, ct);
        }

        if (previousOwner is not null)
        {
            var owner = await users.FindByNameAsync(previousOwner);
            (await users.AddLoginAsync(owner!, new UserLoginInfo(Provider, ProviderKey, "Test OIDC"))).Succeeded.Should().BeTrue();
        }
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string userName)
    {
        var client = CreateClient(factory);
        using var credentials = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = userName,
            ["password"] = Password,
        });
        using var result = await client.PostAsync("/Account/Login/Submit", credentials, TestContext.Current.CancellationToken);
        result.Headers.Location!.ToString().Should().Be("/Admin");
        var cookie = SetCookies(result).Single(candidate => candidate.Name.Value == GetCookieName(factory, IdentityConstants.ApplicationScheme));
        client.DefaultRequestHeaders.Add(HeaderNames.Cookie, $"{cookie.Name}={cookie.Value}");
        return client;
    }

    private static FormUrlEncodedContent ProviderForm()
        => new(new Dictionary<string, string> { ["provider"] = Provider });

    private static async Task<SetCookieHeaderValue> BeginLinkAsync(WebApplicationFactory<Program> factory, HttpClient client)
    {
        using var response = await client.PostAsync(Link, ProviderForm(), TestContext.Current.CancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be(Callback);
        var name = GetCookieName(factory, IdentityConstants.ExternalScheme);
        return SetCookies(response).Single(cookie => cookie.Name.Value == name && cookie.Value.Length > 0);
    }

    private static async Task<HttpResponseMessage> FinishLinkAsync(
        HttpClient client, SetCookieHeaderValue cookie, string path = Callback)
    {
        // 把测试身份提供方正常颁发的 Identity Cookie 带回回调。
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(HeaderNames.Cookie, $"{cookie.Name}={cookie.Value}");
        if (client.DefaultRequestHeaders.TryGetValues(HeaderNames.Cookie, out var session))
        {
            request.Headers.Add(HeaderNames.Cookie, session);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string GetCookieName(WebApplicationFactory<Program> factory, string scheme)
        => factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme).Cookie.Name!;

    private static IList<SetCookieHeaderValue> SetCookies(HttpResponseMessage response)
        => SetCookieHeaderValue.ParseList(response.Headers.GetValues(HeaderNames.SetCookie).ToList());

    private static void AssertExternalCookieCleared(WebApplicationFactory<Program> factory, HttpResponseMessage response)
    {
        var name = GetCookieName(factory, IdentityConstants.ExternalScheme);
        SetCookies(response).Should().Contain(cookie => cookie.Name.Value == name && cookie.Value.Length == 0);
    }

    private static void ExpectOutcome(HttpResponseMessage response, string outcome)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be($"/Admin/Users?message=settings.users.link.{outcome}");
    }

    /// <summary>替代外部网络提供方，保留真实 challenge 属性、Identity Cookie 和回调链路。</summary>
    private sealed class TestProviderHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            => Task.FromResult(AuthenticateResult.NoResult());

        protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, ProviderKey)], Scheme.Name));
            await Context.SignInAsync(IdentityConstants.ExternalScheme, principal, properties);
            Response.Redirect(properties.RedirectUri!);
        }
    }
}
