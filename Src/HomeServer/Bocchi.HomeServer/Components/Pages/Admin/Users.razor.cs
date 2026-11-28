using Bocchi.HomeServer.Data;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;

namespace Bocchi.HomeServer.Components.Pages.Admin;

/// <summary>后台用户管理及密码表单。</summary>
public partial class Users
{
    /// <summary>外部账号绑定端点回传的文案键，仅显示约定的回执。</summary>
    [SupplyParameterFromQuery(Name = "message")]
    private string? LinkMessage { get; set; }

    private IReadOnlyList<(string ProviderKey, string DisplayName)> _providers = [];
    private string? _currentUserId;
    private bool _hasLocalPassword;
    private string? _passwordTarget;
    private string _currentPassword = string.Empty;
    private string _nextPassword = string.Empty;
    private string _confirmPassword = string.Empty;
    private string? _passwordFeedbackTarget;
    private string? _passwordFeedback;
    private bool _savingPassword;

    private string PasswordAction(string id) => id != _currentUserId
        ? "settings.users.password.reset"
        : _hasLocalPassword ? "settings.users.password.change" : "settings.users.password.set";

    private void OpenPasswordEditor(string target)
    {
        if (_savingPassword)
        {
            return;
        }

        _passwordTarget = target;
        _passwordFeedbackTarget = null;
        _currentPassword = _nextPassword = _confirmPassword = string.Empty;
    }

    /// <summary>在独立作用域内重新读取身份与角色，避免长连接使用过期授权或覆盖并发更改。</summary>
    private async Task SavePasswordAsync()
    {
        if (_passwordTarget is null || _savingPassword)
        {
            return;
        }

        _savingPassword = true;
        _passwordFeedbackTarget = _passwordTarget;
        try
        {
            using var scope = ScopeFactory.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
            var principal = (await Authentication.GetAuthenticationStateAsync()).User;
            var actor = await users.GetUserAsync(principal);
            if (actor is null || actor.IsDisabled || !await users.IsInRoleAsync(actor, BocchiRoleNames.Admin))
            {
                _passwordFeedback = I18n["settings.users.password.unavailable"];
                return;
            }

            if (_nextPassword != _confirmPassword)
            {
                _passwordFeedback = I18n["settings.users.password.mismatch"];
                return;
            }

            if (_nextPassword.Length < users.Options.Password.RequiredLength)
            {
                _passwordFeedback = string.Format(System.Globalization.CultureInfo.CurrentCulture, I18n["settings.users.password.length"], users.Options.Password.RequiredLength);
                return;
            }

            var target = await users.FindByIdAsync(_passwordTarget);
            if (target is null)
            {
                _passwordFeedback = I18n["settings.users.password.unavailable"];
                return;
            }

            IdentityResult result;
            if (actor.Id == target.Id)
            {
                result = await users.HasPasswordAsync(actor)
                    ? await users.ChangePasswordAsync(actor, _currentPassword, _nextPassword)
                    : await users.AddPasswordAsync(actor, _nextPassword);
                if (result.Succeeded)
                {
                    _hasLocalPassword = true;
                }
            }
            else
            {
                // 三次 Identity 写入共用同一事务，清除锁定失败时撤回密码重置。
                var db = scope.ServiceProvider.GetRequiredService<BocchiDbContext>();
                await using var transaction = await db.Database.BeginTransactionAsync();
                var token = await users.GeneratePasswordResetTokenAsync(target);
                result = await users.ResetPasswordAsync(target, token, _nextPassword);
                if (result.Succeeded)
                {
                    result = await users.SetLockoutEndDateAsync(target, null);
                }
                if (result.Succeeded)
                {
                    result = await users.ResetAccessFailedCountAsync(target);
                }
                if (result.Succeeded)
                {
                    await transaction.CommitAsync();
                }
            }

            if (!result.Succeeded)
            {
                _passwordFeedback = result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.PasswordMismatch))
                    ? I18n["settings.users.password.incorrect"]
                    : I18n["settings.users.password.failed"];
                return;
            }

            _currentPassword = _nextPassword = _confirmPassword = string.Empty;
            _passwordTarget = null;
            _passwordFeedback = I18n["settings.users.password.saved"];
        }
        finally
        {
            _savingPassword = false;
        }
    }
}
