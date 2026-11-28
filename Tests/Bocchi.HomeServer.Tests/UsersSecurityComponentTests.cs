using System.Reflection;
using System.Security.Claims;

using Bocchi.HomeServer.Components.Pages.Admin;
using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Services;

using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.HomeServer.Tests;

/// <summary>通过实际 Razor 提交处理器和独立 SQLite 数据库验证密码表单。</summary>
public sealed class UsersSecurityComponentTests
{
    [Theory]
    [InlineData("wrong-current", "replacement-password", "replacement-password", false)]
    [InlineData("soft-password", "replacement-password", "mismatch-password", false)]
    [InlineData("soft-password", "short", "short", false)]
    [InlineData("soft-password", "replacement-password", "replacement-password", true)]
    public async Task ChangePassword_ValidatesFormAndCurrentCredential(string current, string next, string confirm, bool succeeds)
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var admin = (await users.FindByNameAsync(IsolatedDataRootWebApplicationFactory.AdminUserName))!;
        var form = await SubmitAsync(scope.ServiceProvider, admin.Id, admin.Id, current, next, confirm);

        using var verify = factory.Services.CreateScope();
        var reader = verify.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var updated = (await reader.FindByIdAsync(admin.Id))!;
        (await reader.CheckPasswordAsync(updated, next)).Should().Be(succeeds);
        (await reader.CheckPasswordAsync(updated, IsolatedDataRootWebApplicationFactory.AdminPassword)).Should().Be(!succeeds);
        Field("_nextPassword").GetValue(form).Should().Be(succeeds ? string.Empty : next);
    }

    [Fact]
    public async Task ExternalOnlyAdmin_CanSetFirstLocalPassword()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var admin = new BocchiUser { UserName = "federated" };
        (await users.CreateAsync(admin)).Succeeded.Should().BeTrue();
        (await users.AddLoginAsync(admin, new UserLoginInfo("GitHub", "example-user", "GitHub"))).Succeeded.Should().BeTrue();
        (await users.AddToRoleAsync(admin, BocchiRoleNames.Admin)).Succeeded.Should().BeTrue();
        await SubmitAsync(scope.ServiceProvider, admin.Id, admin.Id, "", "first-password", "first-password");
        using var verify = factory.Services.CreateScope();
        var reader = verify.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        (await reader.CheckPasswordAsync((await reader.FindByIdAsync(admin.Id))!, "first-password")).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetPassword_ChecksAdminAndClearsLockoutTogether(bool allowed)
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        await factory.CreateLocalUserAsync("target", "old-password", false);
        await factory.CreateLocalUserAsync("actor", "actor-password", allowed);
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var actor = (await users.FindByNameAsync("actor"))!;
        var target = (await users.FindByNameAsync("target"))!;
        (await users.AccessFailedAsync(target)).Succeeded.Should().BeTrue();
        (await users.SetLockoutEndDateAsync(target, DateTimeOffset.UtcNow.AddHours(1))).Succeeded.Should().BeTrue();
        await SubmitAsync(scope.ServiceProvider, actor.Id, target.Id, "", "reset-password", "reset-password");
        using var verify = factory.Services.CreateScope();
        var reader = verify.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var updated = (await reader.FindByIdAsync(target.Id))!;
        (await reader.CheckPasswordAsync(updated, "reset-password")).Should().Be(allowed);
        (await reader.IsLockedOutAsync(updated)).Should().Be(!allowed);
        updated.AccessFailedCount.Should().Be(allowed ? 0 : 1);
        (updated.SecurityStamp != target.SecurityStamp).Should().Be(allowed);
    }

    [Fact]
    public async Task UsersPage_OnlyOffersReadyProviderOnCurrentUserUntilLinked()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        await factory.CreateLocalUserAsync("other", "other-password", true);
        using var scope = factory.Services.CreateScope();
        var providers = scope.ServiceProvider.GetRequiredService<ExternalLoginSettingsService>();
        var ct = TestContext.Current.CancellationToken;
        const string action = "action=\"/Account/ExternalLogin/Link\"";
        (await client.GetStringAsync("/Admin/Users", ct)).Should().NotContain(action);
        await providers.SaveOidcAsync(true, "Example ID", "https://example.test", "demo", "sample", null, null, ct);
        var html = await client.GetStringAsync("/Admin/Users", ct);
        html.Split(action).Should().HaveCount(2);
        html.Should().Contain("name=\"provider\" value=\"oidc\"");
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var admin = (await users.FindByNameAsync(IsolatedDataRootWebApplicationFactory.AdminUserName))!;
        (await users.AddLoginAsync(admin, new UserLoginInfo("oidc", "example", "Example ID"))).Succeeded.Should().BeTrue();
        (await client.GetStringAsync("/Admin/Users", ct)).Should().NotContain(action).And.Contain("Example ID");
    }

    [Fact]
    public async Task UsersPage_RendersOnlyKnownLinkFeedback()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var i18n = scope.ServiceProvider.GetRequiredService<DashboardLocalizationService>();
        var html = await client.GetStringAsync("/Admin/Users?message=settings.users.link.conflict", TestContext.Current.CancellationToken);
        System.Net.WebUtility.HtmlDecode(html).Should().Contain(i18n["settings.users.link.conflict"]);
        var unknown = await client.GetStringAsync("/Admin/Users?message=unrecognized-feedback", TestContext.Current.CancellationToken);
        unknown.Should().NotContain(">unrecognized-feedback<");
    }

    /// <summary>使用与 Razor 表单一致的字段、事件和应用 DI，不为测试暴露公开的密码修改 API。</summary>
    private static async Task<Users> SubmitAsync(IServiceProvider services, string actor, string target, string current, string next, string confirm)
    {
        var form = new Users();
        Inject("ScopeFactory", services.GetRequiredService<IServiceScopeFactory>());
        Inject("Authentication", new SignedInState(actor));
        Inject("I18n", services.GetRequiredService<DashboardLocalizationService>());
        Field("_passwordTarget").SetValue(form, target);
        Field("_currentPassword").SetValue(form, current);
        Field("_nextPassword").SetValue(form, next);
        Field("_confirmPassword").SetValue(form, confirm);
        await (Task)typeof(Users).GetMethod("SavePasswordAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, null)!;
        return form;

        void Inject(string name, object service) =>
            typeof(Users).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(form, service);
    }

    private static FieldInfo Field(string name) => typeof(Users).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    /// <summary>模拟当前浏览器连接的已登录用户，授权检查仍读取真实 Identity 角色。</summary>
    private sealed class SignedInState(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)], "test"))));
    }
}
