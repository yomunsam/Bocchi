using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Hosting;
using Bocchi.HomeServer.Maintenance;
using Bocchi.Workspace;

using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.HomeServer.Tests;

/// <summary>在已应用正式迁移的 SQLite 库上检查离线管理员恢复。</summary>
public sealed class MaintenanceCliTests : IAsyncLifetime
{
    private const string OriginalPassword = "Original-test-password1!";
    private const string ReplacementPassword = "reset-test-password";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bocchi-maintenance-cli-tests-");
    private BocchiDataLayout _layout = null!;
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        _layout = new BocchiDataLayout(_root.FullName);
        Directory.CreateDirectory(_layout.StateDirectory);
        var connection = new SqliteConnectionStringBuilder { DataSource = _layout.SqliteDatabasePath, Pooling = false };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BocchiDbContext>(options => options.UseSqlite(connection.ToString()));
        services.AddIdentityCore<BocchiUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<BocchiDbContext>();
        _services = services.BuildServiceProvider();

        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BocchiDbContext>();
        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        (await roles.CreateAsync(new IdentityRole(BocchiRoleNames.Admin))).Succeeded.Should().BeTrue();

        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        var admin = new BocchiUser
        {
            UserName = "admin",
            IsDisabled = true,
            AccessFailedCount = 5,
            LockoutEnabled = true,
            LockoutEnd = DateTimeOffset.UtcNow.AddHours(1),
        };
        (await users.CreateAsync(admin, OriginalPassword)).Succeeded.Should().BeTrue();
        (await users.AddToRoleAsync(admin, BocchiRoleNames.Admin)).Succeeded.Should().BeTrue();
        var visitor = new BocchiUser { UserName = "visitor" };
        (await users.CreateAsync(visitor, OriginalPassword)).Succeeded.Should().BeTrue();
    }

    public async ValueTask DisposeAsync()
    {
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        _root.Delete(recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResetAdminPassword_ChangesPasswordAndRestoresAccountAccess(bool useStdin)
    {
        var before = await LoadUserAsync("admin");
        using var output = new StringWriter();
        using var input = new StringReader(ReplacementPassword + "\nother-input");
        var args = new[] { "reset-admin-password", "ADMIN", useStdin ? "--password-stdin" : "--password=" + ReplacementPassword };

        MaintenanceCli.IsMaintenanceCommand(args).Should().BeTrue();
        MaintenanceCli.Run(args, _layout, output, input).Should().Be(0);

        var after = await LoadUserAsync("admin");
        var hasher = new PasswordHasher<BocchiUser>();
        hasher.VerifyHashedPassword(after, after.PasswordHash!, ReplacementPassword).Should().Be(PasswordVerificationResult.Success);
        hasher.VerifyHashedPassword(after, after.PasswordHash!, OriginalPassword).Should().Be(PasswordVerificationResult.Failed);
        after.PasswordHash.Should().NotBe(before.PasswordHash);
        after.SecurityStamp.Should().NotBeNullOrEmpty().And.NotBe(before.SecurityStamp);
        after.ConcurrencyStamp.Should().NotBeNullOrEmpty().And.NotBe(before.ConcurrencyStamp);
        after.IsDisabled.Should().BeFalse();
        after.LockoutEnabled.Should().BeTrue();
        after.LockoutEnd.Should().BeNull();
        after.AccessFailedCount.Should().Be(0);
        output.ToString().Should().NotContain(ReplacementPassword);
    }

    [Theory]
    [InlineData("visitor", ReplacementPassword, false)]
    [InlineData("missing", ReplacementPassword, false)]
    [InlineData("admin", "short", false)]
    [InlineData("admin", ReplacementPassword, true)]
    public async Task ResetAdminPassword_RefusesInvalidTargetPasswordOrBusyDataRoot(string userName, string password, bool busy)
    {
        var adminBefore = await LoadUserAsync("admin");
        var visitorBefore = await LoadUserAsync("visitor");
        using var serverLock = busy ? DataRootLock.TryAcquire(_layout.DataRoot) : null;
        if (busy)
        {
            serverLock.Should().NotBeNull();
        }

        using var output = new StringWriter();
        MaintenanceCli.Run(["reset-admin-password", userName, "--password=" + password], _layout, output).Should().Be(1);

        (await LoadUserAsync("admin")).Should().BeEquivalentTo(adminBefore);
        (await LoadUserAsync("visitor")).Should().BeEquivalentTo(visitorBefore);
        output.ToString().Should().NotContain(password);
        if (busy)
        {
            output.ToString().Should().Contain("请先停止服务");
        }
    }

    [Fact]
    public void ResetAdminPassword_MissingDatabaseDoesNotInitializeOne()
    {
        var layout = new BocchiDataLayout(Path.Combine(_root.FullName, "empty"));
        using var output = new StringWriter();

        MaintenanceCli.Run(["reset-admin-password", "admin", "--password=" + ReplacementPassword], layout, output).Should().Be(1);

        File.Exists(layout.SqliteDatabasePath).Should().BeFalse();
        output.ToString().Should().NotContain(ReplacementPassword);
    }

    private async Task<BocchiUser> LoadUserAsync(string userName)
    {
        await using var scope = _services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<BocchiUser>>();
        return (await users.FindByNameAsync(userName))!;
    }
}
