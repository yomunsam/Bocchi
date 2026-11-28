using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Hosting;
using Bocchi.Workspace;

using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Bocchi.HomeServer.Maintenance;

/// <summary>
/// 不启动 Web 服务的维护命令。在应用迁移和初始化 DataRoot 之前执行，restore 才不会被启动流程抢先改写数据。
/// backup 可以和运行中的服务并行（数据库走 online backup）；restore 必须先停服务，靠 DataRoot 锁检查：<br/>
/// <c>Bocchi.HomeServer backup [--output=&lt;file.zip&gt;]</c><br/>
/// <c>Bocchi.HomeServer restore &lt;file.zip&gt; [--force]</c><br/>
/// <c>Bocchi.HomeServer reset-admin-password &lt;username&gt; --password-stdin</c>
/// </summary>
public static class MaintenanceCli
{
    /// <summary>判断参数是否为维护命令。</summary>
    public static bool IsMaintenanceCommand(string[] args)
        => args.Length > 0 && args[0] is "backup" or "restore" or "reset-admin-password";

    /// <summary>执行维护命令，返回进程退出码。</summary>
    public static int Run(string[] args, BocchiDataLayout layout, TextWriter output)
        => Run(args, layout, output, Console.In);

    /// <summary>执行维护命令。重置管理员密码可从提供的输入流读取一行。</summary>
    public static int Run(string[] args, BocchiDataLayout layout, TextWriter output, TextReader input)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);
        if (!IsMaintenanceCommand(args))
        {
            return 2;
        }

        if (args[0] == "reset-admin-password")
        {
            return ResetAdminPassword(args, layout, output, input);
        }

        var service = new DataBackupService(layout, TimeProvider.System);
        try
        {
            if (args[0] == "backup")
            {
                var file = args.Skip(1).FirstOrDefault(a => a.StartsWith("--output=", StringComparison.Ordinal))?["--output=".Length..];
                output.WriteLine($"备份已写入：{service.CreateBackup(file)}");
                return 0;
            }

            var source = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
            if (source is null)
            {
                output.WriteLine("用法：Bocchi.HomeServer restore <备份.zip> [--force]");
                return 2;
            }

            // 服务运行时持有 DataRoot 锁；拿不到锁说明服务没停，restore 会删掉它正在用的文件。
            using var dataRootLock = DataRootLock.TryAcquire(layout.DataRoot);
            if (dataRootLock is null)
            {
                output.WriteLine($"失败：Bocchi 服务正在使用数据目录 {layout.DataRoot}。请先停止服务再恢复。");
                return 1;
            }

            var safety = service.Restore(source, force: args.Contains("--force", StringComparer.Ordinal));
            if (safety is not null)
            {
                output.WriteLine($"恢复前的数据已另存为：{safety}");
            }

            output.WriteLine($"已从 {source} 恢复到 {layout.DataRoot}。启动服务后会按需应用数据库迁移。");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or BocchiStartupException)
        {
            output.WriteLine($"失败：{ex.Message}");
            return 1;
        }
    }

    /// <summary>在持有数据目录锁时更新已有管理员的 Identity 记录。</summary>
    private static int ResetAdminPassword(string[] args, BocchiDataLayout layout, TextWriter output, TextReader input)
    {
        const string passwordOption = "--password=";
        if (args.Length != 3 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal) ||
            (args[2] != "--password-stdin" && !args[2].StartsWith(passwordOption, StringComparison.Ordinal)))
        {
            output.WriteLine("用法：Bocchi.HomeServer reset-admin-password <用户名> --password-stdin 或 --password=<新密码>");
            return 2;
        }

        try
        {
            using var dataRootLock = DataRootLock.TryAcquire(layout.DataRoot);
            if (dataRootLock is null)
            {
                output.WriteLine("失败：Bocchi 服务正在使用数据目录。请先停止服务再重置密码。");
                return 1;
            }

            if (!File.Exists(layout.SqliteDatabasePath))
            {
                output.WriteLine("失败：数据目录中没有 Bocchi 数据库。");
                return 1;
            }

            var password = args[2] == "--password-stdin" ? input.ReadLine() : args[2][passwordOption.Length..];
            if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            {
                output.WriteLine("失败：新密码至少需要 8 个字符。");
                return 1;
            }

            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = layout.SqliteDatabasePath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
            };
            using var db = new BocchiDbContext(new DbContextOptionsBuilder<BocchiDbContext>()
                .UseSqlite(connection.ToString())
                .Options);
            var normalizer = new UpperInvariantLookupNormalizer();
            var userName = normalizer.NormalizeName(args[1]);
            var adminRole = normalizer.NormalizeName(BocchiRoleNames.Admin);
            var admin = (
                from user in db.Users
                join membership in db.UserRoles on user.Id equals membership.UserId
                join role in db.Roles on membership.RoleId equals role.Id
                where user.NormalizedUserName == userName && role.NormalizedName == adminRole
                select user).SingleOrDefault();
            if (admin is null)
            {
                output.WriteLine("失败：未找到指定的管理员账号。");
                return 1;
            }

            // 一次保存更新密码、会话标记及锁定状态，避免中途失败留下部分更新。
            admin.PasswordHash = new PasswordHasher<BocchiUser>().HashPassword(admin, password);
            admin.SecurityStamp = Guid.NewGuid().ToString();
            admin.ConcurrencyStamp = Guid.NewGuid().ToString();
            admin.IsDisabled = false;
            admin.LockoutEnd = null;
            admin.AccessFailedCount = 0;
            db.SaveChanges();

            output.WriteLine("管理员密码已重置，账号已解锁。");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or BocchiStartupException or SqliteException or DbUpdateException)
        {
            // 避免把任何带有命令参数或密码的底层异常输出到终端。
            output.WriteLine("失败：无法完成管理员密码重置。请检查数据目录权限与数据库状态。");
            return 1;
        }
    }
}
