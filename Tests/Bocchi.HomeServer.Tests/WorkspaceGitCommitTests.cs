using System.Reflection;

using Bocchi.HomeServer.Data;
using Bocchi.HomeServer.Services;
using Bocchi.Workspace.Git;

using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

using WorkspacePage = Bocchi.HomeServer.Components.Pages.Admin.Workspace;

namespace Bocchi.HomeServer.Tests;

/// <summary>在真实工作区检验组件的提交和脏工作树保护。</summary>
public sealed class WorkspaceGitCommitTests
{
    [Fact]
    public async Task CommitAndRemoteGuards_ReadLiveWorktreeAndCommitWithSiteAuthor()
    {
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var client = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var ct = TestContext.Current.CancellationToken;
        var settings = services.GetRequiredService<SiteProfileSettingsService>();
        await settings.SaveExtendedSettingsAsync(new SiteExtendedSettings { AuthorName = "Writer", AuthorEmail = "writer@example.org" }, ct);
        var repository = services.GetRequiredService<IContentRepository>();
        await repository.InitializeAsync(ct);
        await repository.CommitAllAsync("Initial", new("Initial", "initial@local"), ct);
        var before = await repository.GetStatusAsync(ct);
        var page = new WorkspacePage();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (var property in typeof(WorkspacePage).GetProperties(flags).Where(property => property.IsDefined(typeof(InjectAttribute))))
        {
            property.SetValue(page, services.GetRequiredService(property.PropertyType));
        }

        void Set(string name, object value) => typeof(WorkspacePage).GetField(name, flags)!.SetValue(page, value);
        Task Act(string name) => (Task)typeof(WorkspacePage).GetMethod(name, flags)!.Invoke(page, [])!;
        Set("_gitStatus", before);
        var root = Path.Combine(factory.DataRoot, "workspace");
        await File.WriteAllTextAsync(Path.Combine(root, "changed.txt"), "pending", ct);
        var i18n = services.GetRequiredService<DashboardLocalizationService>();
        foreach (var (action, key) in new[] { ("PushRemoteAsync", "workspace.git.commitBeforePush"), ("PullRemoteAsync", "workspace.git.commitBeforePull") })
        {
            Set("_gitStatus", before);
            Set("_workspaceRemotes", new List<ContentWorkspaceRemoteRecord> { new() { Id = 100 } });
            await Act(action);
            typeof(WorkspacePage).GetField("_remoteMessage", flags)!.GetValue(page).Should().Be(i18n[key]);
            (await repository.GetStatusAsync(ct)).DirtyFileCount.Should().BeGreaterThan(0);
        }

        Set("_commitMessage", "Dashboard edit");
        await Act("CommitAsync");
        var after = await repository.GetStatusAsync(ct);
        after.DirtyFileCount.Should().Be(0);
        after.HeadCommitSha.Should().NotBe(before.HeadCommitSha);
        after.HeadCommitSummary.Should().Be("Dashboard edit");
        using var git = new LibGit2Sharp.Repository(root);
        git.Head.Tip.Author.Name.Should().Be("Writer");
        git.Head.Tip.Author.Email.Should().Be("writer@example.org");
        await Act("CommitAsync");
        (await repository.GetStatusAsync(ct)).HeadCommitSha.Should().Be(after.HeadCommitSha);
    }
}
