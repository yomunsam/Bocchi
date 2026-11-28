using System.IO.Compression;
using System.Net;
using System.Security.Claims;

using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Maintenance;
using Bocchi.Workspace;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.HomeServer.Tests;

/// <summary>检查维护下载的权限、文件内容和导出边界。</summary>
public sealed class MaintenanceEndpointsTests : IDisposable
{
    private const string Backup = "/Admin/Maintenance/Backup";
    private const string Export = "/Admin/Maintenance/ExportWorkspace";
    private const string PostPath = "posts/2026/entry/index.md";
    private const string SettingsPath = "site/site.yaml";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bocchi-maintenance-tests-");
    private BocchiDataLayout Layout => new(Path.Combine(_root.FullName, "data"));

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void WorkspaceExport_ContainsOnlyContentAndOmitsGitFilesAndDirectories()
    {
        var layout = SeedData();

        using var zip = ZipFile.OpenRead(new DataBackupService(layout, TimeProvider.System).CreateWorkspaceExport());

        zip.Entries.Select(entry => entry.FullName).Should().BeEquivalentTo(SettingsPath, PostPath, ".gitignore");
        ReadEntry(zip, PostPath).Should().Be("Post body");
    }

    [Fact]
    public void WorkspaceExport_WhenMissingOrEmptyCreatesAnEmptyZip()
    {
        var layout = Layout;
        var backup = new DataBackupService(layout, TimeProvider.System);
        using var missing = ZipFile.OpenRead(backup.CreateWorkspaceExport(Path.Combine(_root.FullName, "missing.zip")));
        missing.Entries.Should().BeEmpty();

        Directory.CreateDirectory(layout.WorkspaceRoot);
        using var empty = ZipFile.OpenRead(backup.CreateWorkspaceExport(Path.Combine(_root.FullName, "empty.zip")));
        empty.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Archives_SkipSymbolicLinksToFilesAndDirectoriesOutsideTheDataRoot()
    {
        var layout = SeedData();
        var external = Path.Combine(_root.FullName, "external");
        var outsideFile = Path.Combine(external, "outside.txt");
        WriteFile(outsideFile, "Only outside the data root");

        if (OperatingSystem.IsWindows())
        {
            // Windows 环境常不授予创建符号链接的权限；Linux 和 macOS 执行真实文件系统断言。
            return;
        }

        File.CreateSymbolicLink(Path.Combine(layout.WorkspaceRoot, "linked-file"), outsideFile);
        Directory.CreateSymbolicLink(Path.Combine(layout.WorkspaceRoot, "linked-dir"), external);

        var backup = new DataBackupService(layout, TimeProvider.System);
        using var export = ZipFile.OpenRead(backup.CreateWorkspaceExport());
        export.Entries.Select(entry => entry.FullName).Should().BeEquivalentTo(SettingsPath, PostPath, ".gitignore");
        using var full = ZipFile.OpenRead(backup.CreateBackup());
        full.Entries.Should().NotContain(entry => entry.FullName.Contains("linked-", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkspaceExport_DoesNotTraverseAReparsePointAtWorkspaceRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var external = Path.Combine(_root.FullName, "external");
        WriteFile(Path.Combine(external, "outside.txt"), "Outside");
        var layout = Layout;
        Directory.CreateDirectory(layout.DataRoot);
        Directory.CreateSymbolicLink(layout.WorkspaceRoot, external);

        using var export = ZipFile.OpenRead(new DataBackupService(layout, TimeProvider.System).CreateWorkspaceExport());

        export.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Backup)]
    [InlineData(Export)]
    public async Task MaintenanceDownload_RejectsAnonymousNonAdminAndCrossOrigin(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await StartAppAsync(SeedData());
        using var client = app.GetTestClient();
        using var anonymous = await client.PostAsync(path, content: null, ct);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Redirect);
        anonymous.Headers.Location!.AbsolutePath.Should().Be("/Account/Login");

        using var other = await PostAsync(client, path, await SessionCookieAsync(client, "Member"));
        other.StatusCode.Should().Be(HttpStatusCode.Redirect);
        other.Headers.Location!.AbsolutePath.Should().Be("/Account/Denied");

        var admin = await SessionCookieAsync(client, BocchiRoleNames.Admin);
        foreach (var (header, value) in new[]
        {
            ("Sec-Fetch-Site", "cross-site"),
            ("Origin", "null"),
            ("Origin", "https://another.example"),
            ("Origin", "http://localhost/extra-path"),
        })
        {
            using var rejected = await PostAsync(client, path, admin, header, value);
            rejected.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [InlineData(Backup, false)]
    [InlineData(Export, true)]
    public async Task MaintenanceDownload_AdminReceivesTheRequestedZip(string path, bool workspaceOnly)
    {
        var layout = new BocchiDataLayout(SeedData().DataRoot + Path.DirectorySeparatorChar);
        await using var app = await StartAppAsync(layout);
        using var client = app.GetTestClient();
        var admin = await SessionCookieAsync(client, BocchiRoleNames.Admin);

        using var response = await PostAsync(client, path, admin, "Origin", "http://localhost");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/zip");
        response.Content.Headers.ContentDisposition!.FileName.Should().StartWith(workspaceOnly ? "bocchi-workspace-" : "bocchi-backup-");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        if (workspaceOnly)
        {
            zip.Entries.Select(entry => entry.FullName).Should().BeEquivalentTo(SettingsPath, PostPath, ".gitignore");
            ReadEntry(zip, PostPath).Should().Be("Post body");
        }
        else
        {
            zip.Entries.Select(entry => entry.FullName).Should().Contain(
            [
                DataBackupService.ManifestFileName, "workspace/" + SettingsPath, "workspace/" + PostPath,
                "state/bocchi.sqlite", "keys/test-key.xml",
            ]);
            zip.Entries.Should().NotContain(entry => entry.FullName.StartsWith("backups/", StringComparison.Ordinal));
            var file = Path.Combine(_root.FullName, "downloaded.zip");
            await File.WriteAllBytesAsync(file, bytes, TestContext.Current.CancellationToken);
            var restored = new BocchiDataLayout(Path.Combine(_root.FullName, "restored"));
            new DataBackupService(restored, TimeProvider.System).Restore(file, force: false).Should().BeNull();
            File.ReadAllText(Path.Combine(restored.WorkspaceRoot, PostPath)).Should().Be("Post body");
            using var database = new SqliteConnection($"Data Source={restored.SqliteDatabasePath};Pooling=False");
            database.Open();
            using var query = database.CreateCommand();
            query.CommandText = "SELECT Value FROM BackupMarker";
            query.ExecuteScalar().Should().Be("snapshot");
        }
    }

    private static async Task<WebApplication> StartAppAsync(BocchiDataLayout layout)
    {
        // 直接挂载维护端点，用受保护的 Identity 应用 Cookie 验证 Admin 策略。
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(layout);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
            .AddCookie(IdentityConstants.ApplicationScheme, options =>
            {
                options.LoginPath = "/Account/Login";
                options.AccessDeniedPath = "/Account/Denied";
            });
        builder.Services.AddAuthorization(options =>
            options.AddPolicy("Admin", policy => policy.RequireRole(BocchiRoleNames.Admin)));

        var app = builder.Build();
        app.MapPost("/test/session/{role}", async (HttpContext context, string role) =>
        {
            var claims = new[] { new Claim(ClaimTypes.Name, "Test user"), new Claim(ClaimTypes.Role, role) };
            await context.SignInAsync(IdentityConstants.ApplicationScheme,
                new ClaimsPrincipal(new ClaimsIdentity(claims, IdentityConstants.ApplicationScheme)));
        });
        app.MapBocchiMaintenanceEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<string> SessionCookieAsync(HttpClient client, string role)
    {
        using var response = await client.PostAsync($"/test/session/{role}", content: null, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string path, string cookie, string? header = null, string? value = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Cookie", cookie);
        if (header is not null)
        {
            request.Headers.Add(header, value);
        }

        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private BocchiDataLayout SeedData()
    {
        var layout = Layout;
        WriteFile(Path.Combine(layout.WorkspaceRoot, SettingsPath), "title: Test");
        WriteFile(Path.Combine(layout.WorkspaceRoot, PostPath), "Post body");
        WriteFile(Path.Combine(layout.WorkspaceRoot, ".gitignore"), "cache/");
        WriteFile(Path.Combine(layout.WorkspaceRoot, ".git", "config"), "Private repository config");
        WriteFile(Path.Combine(layout.WorkspaceRoot, "posts", ".git"), "gitdir: /private/repository");
        WriteFile(Path.Combine(layout.DataProtectionKeysDirectory, "test-key.xml"), "Key placeholder");
        WriteFile(Path.Combine(layout.BackupsDirectory, "prior.zip"), "Another backup");

        Directory.CreateDirectory(layout.StateDirectory);
        using var database = new SqliteConnection($"Data Source={layout.SqliteDatabasePath};Pooling=False");
        database.Open();
        using var seed = database.CreateCommand();
        seed.CommandText = "CREATE TABLE BackupMarker(Value TEXT); INSERT INTO BackupMarker VALUES ('snapshot');";
        seed.ExecuteNonQuery();
        return layout;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string ReadEntry(ZipArchive archive, string path)
    {
        using var reader = new StreamReader(archive.GetEntry(path)!.Open());
        return reader.ReadToEnd();
    }
}
