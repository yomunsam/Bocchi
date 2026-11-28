using Bocchi.HomeServer.Components.Pages.Auth;
using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Bocchi.HomeServer.Security;

/// <summary>
/// Setup、Login、Logout 与外部登录回调端点。UI 已迁入 Razor components；这里仅保留必须写 Cookie/redirect 的 HTTP 行为。
/// </summary>
public static class AccountEndpoints
{
    /// <summary>区分显式绑定与匿名外部登录的受保护票据标记。</summary>
    private const string ExternalLinkPurpose = "Bocchi.ExternalLogin.Link";

    /// <summary>外部身份提供方完成验证后，返回已登录账户的绑定处理。</summary>
    private const string ExternalLinkCallbackPath = "/Account/ExternalLogin/LinkCallback";

    /// <summary>注册账户与 Setup 相关端点。</summary>
    public static IEndpointRouteBuilder MapBocchiAccountEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost("/Setup/Admin", SubmitSetupAdminAsync).AllowAnonymous().DisableAntiforgery();
        endpoints.MapGet("/Setup/Complete", () => Results.Redirect("/Setup/Site")).AllowAnonymous();
        endpoints.MapPost("/Setup/Complete", CompleteSetupAsync).AllowAnonymous().DisableAntiforgery();
        endpoints.MapPost("/Setup/UiLanguage", SetPublicUiLanguage).AllowAnonymous().DisableAntiforgery();
        endpoints.MapPost("/Account/UiLanguage", SetPublicUiLanguage).AllowAnonymous().DisableAntiforgery();
        endpoints.MapPost("/Account/Login/Submit", SubmitLoginAsync).AllowAnonymous().DisableAntiforgery();
        endpoints.MapPost("/Account/Logout", LogoutAsync).RequireAuthorization();
        endpoints.MapPost("/Account/ExternalLogin", BeginExternalLoginAsync).AllowAnonymous().DisableAntiforgery();
        endpoints.MapGet("/Account/ExternalLoginCallback", CompleteExternalLoginAsync).AllowAnonymous();
        endpoints.MapPost("/Account/ExternalLogin/Link", BeginExternalLinkAsync).RequireAuthorization().DisableAntiforgery();
        endpoints.MapGet(ExternalLinkCallbackPath, CompleteExternalLinkAsync).RequireAuthorization();

        return endpoints;
    }

    private static async Task<IResult> SubmitSetupAdminAsync(
        HttpContext context,
        HomeServerSetupService setup,
        SetupPendingAdminStore pendingAdmins,
        DashboardLocalizationService localization)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        if (await setup.IsSetupCompleteAsync(context.RequestAborted).ConfigureAwait(false))
        {
            return Results.Redirect(context.User.Identity?.IsAuthenticated == true ? "/Admin" : "/Account/Login");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var values = SetupAdminFormValues.FromForm(form);
        var errors = ValidateAdmin(values, localization);

        if (errors.Count > 0)
        {
            return RenderSetupAdminComponent(errors, values);
        }

        pendingAdmins.Write(context, values.ToPendingAdmin());
        return Results.Redirect("/Setup/Site");
    }

    private static async Task<IResult> CompleteSetupAsync(
        HttpContext context,
        HomeServerSetupService setup,
        SignInManager<BocchiUser> signInManager,
        UserManager<BocchiUser> users,
        SetupPendingAdminStore pendingAdmins,
        DashboardLocalizationService localization)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        if (await setup.IsSetupCompleteAsync(context.RequestAborted).ConfigureAwait(false))
        {
            return Results.Redirect(context.User.Identity?.IsAuthenticated == true ? "/Admin" : "/Account/Login");
        }

        if (!pendingAdmins.TryRead(context, out var pendingAdmin))
        {
            pendingAdmins.Clear(context);
            return Results.Redirect("/Setup?message=" + Uri.EscapeDataString(localization["setup.error.payloadExpired"]));
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var values = SetupSiteFormValues.FromForm(form);
        var errors = ValidateSite(values, localization);

        if (errors.Count > 0)
        {
            return RenderSetupSiteComponent(errors, values);
        }

        var result = await setup.CreateFirstAdminAsync(
            pendingAdmin.UserName,
            pendingAdmin.Password,
            pendingAdmin.DisplayName,
            pendingAdmin.Email,
            values.ToSiteProfileUpdate(),
            context.RequestAborted).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            pendingAdmins.Clear(context);
            return RenderSetupAdminComponent(result.Errors.Select(x => x.Description), SetupAdminFormValues.FromPendingAdmin(pendingAdmin));
        }

        pendingAdmins.Clear(context);
        var user = await users.FindByNameAsync(pendingAdmin.UserName).ConfigureAwait(false);
        if (user is not null)
        {
            await signInManager.SignInAsync(user, isPersistent: true).ConfigureAwait(false);
        }

        return Results.Redirect("/Admin");
    }

    private static async Task<IResult> SubmitLoginAsync(
        HttpContext context,
        UserManager<BocchiUser> users,
        SignInManager<BocchiUser> signInManager,
        DashboardLocalizationService localization,
        [FromQuery(Name = "returnUrl")] string? returnUrl)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var userName = form["username"].ToString().Trim();
        var password = form["password"].ToString();
        var remember = string.Equals(form["remember"].ToString(), "on", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return RedirectToLogin(returnUrl, localization["login.error.invalid"]);
        }

        var user = await users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return RedirectToLogin(returnUrl, localization["login.error.invalid"]);
        }

        if (user.IsDisabled)
        {
            return RedirectToLogin(returnUrl, localization["login.error.disabled"]);
        }

        if (!user.LockoutEnabled)
        {
            await users.SetLockoutEnabledAsync(user, true).ConfigureAwait(false);
        }

        var result = await signInManager.PasswordSignInAsync(user, password, remember, lockoutOnFailure: true).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return RedirectToLogin(returnUrl, localization["login.error.invalid"]);
        }

        user.LastLoginAt = DateTimeOffset.UtcNow;
        await users.UpdateAsync(user).ConfigureAwait(false);
        return Results.Redirect(IsLocalUrl(returnUrl) ? returnUrl! : "/Admin");
    }

    private static async Task<IResult> LogoutAsync(SignInManager<BocchiUser> signInManager)
    {
        await signInManager.SignOutAsync().ConfigureAwait(false);
        return Results.Redirect("/Account/Login");
    }

    private static async Task<IResult> BeginExternalLoginAsync(
        HttpContext context,
        [FromForm] string provider,
        [FromForm] string? returnUrl,
        ExternalLoginSettingsService settings,
        SignInManager<BocchiUser> signInManager,
        DashboardLocalizationService localization)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        var ready = await settings.ListReadyForLoginAsync().ConfigureAwait(false);
        if (!ready.Any(x => string.Equals(x.ProviderKey, provider, StringComparison.OrdinalIgnoreCase)))
        {
            return RedirectToLogin(returnUrl, localization["login.error.providerNotReady"]);
        }

        var redirectUrl = "/Account/ExternalLoginCallback?returnUrl=" + Uri.EscapeDataString(IsLocalUrl(returnUrl) ? returnUrl! : "/Admin");
        var properties = signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
        return Results.Challenge(properties, [provider]);
    }

    private static async Task<IResult> CompleteExternalLoginAsync(
        HttpContext context,
        [FromQuery(Name = "returnUrl")] string? returnUrl,
        SignInManager<BocchiUser> signInManager,
        DashboardLocalizationService localization)
    {
        var info = await signInManager.GetExternalLoginInfoAsync().ConfigureAwait(false);
        if (info is null || IsExternalLink(info))
        {
            if (info is not null)
            {
                await context.SignOutAsync(IdentityConstants.ExternalScheme).ConfigureAwait(false);
            }

            return RedirectToLogin(returnUrl, localization["login.error.externalMissing"]);
        }

        var signIn = await signInManager.ExternalLoginSignInAsync(
            info.LoginProvider,
            info.ProviderKey,
            isPersistent: true,
            bypassTwoFactor: true).ConfigureAwait(false);
        if (signIn.Succeeded)
        {
            return Results.Redirect(IsLocalUrl(returnUrl) ? returnUrl! : "/Admin");
        }

        return RedirectToLogin(returnUrl, localization["login.error.externalLoginNotLinked"]);
    }

    private static async Task<IResult> BeginExternalLinkAsync(
        HttpContext context,
        [FromForm] string provider,
        ExternalLoginSettingsService settings,
        UserManager<BocchiUser> users,
        SignInManager<BocchiUser> signInManager)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        var userId = users.GetUserId(context.User);
        if (string.IsNullOrEmpty(userId) ||
            await users.FindByIdAsync(userId).ConfigureAwait(false) is not { IsDisabled: false })
        {
            return Results.Forbid();
        }

        var ready = await settings.ListReadyForLoginAsync(context.RequestAborted).ConfigureAwait(false);
        var scheme = ready.FirstOrDefault(candidate => string.Equals(candidate.ProviderKey, provider, StringComparison.OrdinalIgnoreCase))?.ProviderKey;
        if (scheme is null)
        {
            return RedirectToUsers("providerNotReady");
        }

        await context.SignOutAsync(IdentityConstants.ExternalScheme).ConfigureAwait(false);
        var properties = signInManager.ConfigureExternalAuthenticationProperties(scheme, ExternalLinkCallbackPath, userId);
        properties.Items[ExternalLinkPurpose] = "true";
        return Results.Challenge(properties, [scheme]);
    }

    private static async Task<IResult> CompleteExternalLinkAsync(
        HttpContext context,
        UserManager<BocchiUser> users,
        SignInManager<BocchiUser> signInManager)
    {
        try
        {
            var currentUserId = users.GetUserId(context.User);
            if (string.IsNullOrEmpty(currentUserId) ||
                await users.FindByIdAsync(currentUserId).ConfigureAwait(false) is not { IsDisabled: false } currentUser)
            {
                return RedirectToUsers("externalMissing");
            }

            // Identity 用发起绑定时的用户 ID 验证临时凭据，避免登录用户变更后接管回调。
            var info = await signInManager.GetExternalLoginInfoAsync(currentUserId).ConfigureAwait(false);
            if (info is null || !IsExternalLink(info))
            {
                return RedirectToUsers("externalMissing");
            }

            var linkedUser = await users.FindByLoginAsync(info.LoginProvider, info.ProviderKey).ConfigureAwait(false);
            if (linkedUser is not null)
            {
                return RedirectToUsers(linkedUser.Id == currentUserId ? "alreadyLinked" : "conflict");
            }

            try
            {
                var result = await users.AddLoginAsync(currentUser, info).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    return RedirectToUsers("success");
                }

                var conflictCode = users.ErrorDescriber.LoginAlreadyAssociated().Code;
                return RedirectToUsers(result.Errors.Any(error => error.Code == conflictCode) ? "conflict" : "failed");
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: 1555 or 2067 })
            {
                // 两个回调并发时，Identity 表的唯一键仍会保护凭据的既有归属。
                return RedirectToUsers("conflict");
            }
        }
        finally
        {
            await context.SignOutAsync(IdentityConstants.ExternalScheme).ConfigureAwait(false);
        }
    }

    private static bool IsExternalLink(ExternalLoginInfo info)
        => info.AuthenticationProperties?.Items.ContainsKey(ExternalLinkPurpose) == true;

    private static IResult RedirectToUsers(string outcome)
        => Results.LocalRedirect($"/Admin/Users?message=settings.users.link.{outcome}");

    private static IResult SetPublicUiLanguage(
        HttpContext context,
        [FromForm] string uiLanguage,
        [FromForm] string? returnUrl,
        DashboardLocalizationService localization)
    {
        if (RejectCrossSiteFormPost(context) is { } rejected)
        {
            return rejected;
        }

        var language = localization.ResolveLanguage(uiLanguage);
        context.Response.Cookies.Append(
            CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(language.Code)),
            new CookieOptions
            {
                Expires = DateTimeOffset.UtcNow.AddYears(1),
                HttpOnly = true,
                IsEssential = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
            });

        return Results.LocalRedirect(IsLocalUrl(returnUrl) ? returnUrl! : "/Setup");
    }

    /// <summary>校验第一页 Admin 输入；Identity 的最终校验仍在创建账号时执行。</summary>
    private static List<string> ValidateAdmin(SetupAdminFormValues values, DashboardLocalizationService localization)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(values.UserName))
        {
            errors.Add(localization["setup.error.usernameRequired"]);
        }

        if (!string.IsNullOrWhiteSpace(values.Email) && !IsValidEmail(values.Email))
        {
            errors.Add(localization["setup.error.emailInvalid"]);
        }

        if (values.Password.Length < 8)
        {
            errors.Add(localization["setup.error.passwordLength"]);
        }

        if (!string.Equals(values.Password, values.ConfirmPassword, StringComparison.Ordinal))
        {
            errors.Add(localization["setup.error.passwordConfirm"]);
        }

        return errors;
    }

    /// <summary>校验第二页站点基础约定，避免把不完整的服务器基础事实写入数据库。</summary>
    private static List<string> ValidateSite(SetupSiteFormValues values, DashboardLocalizationService localization)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(values.SiteName))
        {
            errors.Add(localization["setup.error.siteNameRequired"]);
        }

        if (!IsPublicBaseUrl(values.PublicBaseUrl))
        {
            errors.Add(localization["setup.error.publicUrlInvalid"]);
        }

        return errors;
    }

    /// <summary>以 Razor component 重新渲染 Setup 第一步并带回非密码字段。</summary>
    private static RazorComponentResult<Setup> RenderSetupAdminComponent(
        IEnumerable<string> errors,
        SetupAdminFormValues values)
        => new(new
        {
            Errors = errors.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray(),
            values.UserName,
            values.Email,
            values.DisplayName,
        });

    /// <summary>以 Razor component 重新渲染 Setup 第二步并带回用户提交值。</summary>
    private static RazorComponentResult<SetupSite> RenderSetupSiteComponent(
        IEnumerable<string> errors,
        SetupSiteFormValues values)
        => new(new
        {
            Errors = errors.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray(),
            HasSubmittedValues = true,
            values.SiteName,
            values.DefaultTitle,
            values.Description,
            values.PublicBaseUrl,
            values.CopyrightNotice,
            values.DefaultThemeId,
        });

    /// <summary>带本地化消息回到 Login 页面。</summary>
    private static IResult RedirectToLogin(string? returnUrl, string message)
    {
        var target = "/Account/Login?message=" + Uri.EscapeDataString(message);
        if (IsLocalUrl(returnUrl))
        {
            target += "&returnUrl=" + Uri.EscapeDataString(returnUrl!);
        }

        return Results.Redirect(target);
    }

    private static bool IsPublicBaseUrl(string value)
        => string.IsNullOrWhiteSpace(value) ||
            Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";

    private static bool IsValidEmail(string value)
        => value.Count(c => c == '@') == 1
            && value.IndexOf('@') > 0
            && value.IndexOf('@') < value.Length - 1;

    private static bool IsLocalUrl(string? returnUrl)
        => !string.IsNullOrWhiteSpace(returnUrl)
            && returnUrl.StartsWith('/')
            && !returnUrl.StartsWith("//", StringComparison.Ordinal);

    /// <summary>对仍禁用 antiforgery token 的账户表单做同源守卫；缺少浏览器元数据时保留本地测试和 CLI 客户端兼容性。</summary>
    private static IResult? RejectCrossSiteFormPost(HttpContext context)
        => IsCrossSiteFormPost(context) ? Results.BadRequest() : null;

    /// <summary>判断表单 POST 的浏览器来源是否跨站或与当前站点不同源。</summary>
    internal static bool IsCrossSiteFormPost(HttpContext context)
    {
        var headers = context.Request.Headers;
        if (headers["Sec-Fetch-Site"].Any(value => string.Equals(value, "cross-site", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (headers.TryGetValue("Origin", out var origins) &&
            (origins.Count != 1 || !IsSameOrigin(context, origins.ToString(), originHeader: true)))
        {
            return true;
        }

        var referer = headers.Referer.ToString();
        return !string.IsNullOrWhiteSpace(referer) && !IsSameOrigin(context, referer);
    }

    /// <summary>比较请求来源是否与当前 Host 同源；用于补足没有 antiforgery token 的 SSR 表单边界。</summary>
    private static bool IsSameOrigin(HttpContext context, string value, bool originHeader = false)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !uri.IsWellFormedOriginalString()
            || uri.UserInfo.Length != 0)
        {
            return false;
        }

        if (originHeader && value.AsSpan(value.IndexOf("://", StringComparison.Ordinal) + 3).IndexOfAny("/\\?#") >= 0)
        {
            return false;
        }

        var request = context.Request;
        var requestPort = request.Host.Port ?? DefaultPort(request.Scheme);
        var sourcePort = uri.IsDefaultPort ? DefaultPort(uri.Scheme) : uri.Port;
        return string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && sourcePort == requestPort;
    }

    private static int DefaultPort(string scheme)
        => string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80;
}
