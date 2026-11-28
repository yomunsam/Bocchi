using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Bocchi.ContentModel;
using Bocchi.HomeServer.Services;
using Bocchi.Workspace;
using Bocchi.Workspace.Content;
using Bocchi.Workspace.Content.Loaders;
using Bocchi.Workspace.Scanning;
using Bocchi.Workspace.State;
using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.HomeServer.Tests;

/// <summary>友链写入工作区及索引的回归测试。</summary>
public sealed class FriendLinksServiceTests
{
    [Fact]
    public async Task AdminCanPreviewDraftAndNewAvatarWithoutPublishing()
    {
        var token = TestContext.Current.CancellationToken;
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var admin = await factory.CreateAdminClientAsync();
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<FriendLinksService>();
        var layout = scope.ServiceProvider.GetRequiredService<BocchiDataLayout>();
        const string svg = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><circle cx="16" cy="16" r="12"/></svg>""";
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg));
        var avatar = await service.UploadAvatarAsync("avatar.svg", input, token);
        var url = "/Admin/Site/Friends/Avatar/" + Path.GetFileName(avatar);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        (await anonymous.GetAsync(url, token)).StatusCode.Should().Be(HttpStatusCode.Redirect);
        using var beforeSave = await admin.GetAsync(url, token);
        beforeSave.StatusCode.Should().Be(HttpStatusCode.OK);
        beforeSave.Content.Headers.ContentType!.MediaType.Should().Be("image/svg+xml");
        beforeSave.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("sandbox");
        beforeSave.Headers.GetValues("X-Content-Type-Options").Single().Should().Be("nosniff");
        var snapshot = await service.ReadAsync(token);
        await service.SaveAsync(snapshot.Revision, null, new FriendLink { Name = "Draft friend", Url = "https://draft.example/",
            Status = ContentStatus.Draft, Avatar = new MediaReference(avatar) }, token);
        (await admin.GetStringAsync("/Admin/Site/Friends", token)).Should().Contain("Draft friend").And.Contain(url);
        (await admin.GetStringAsync(url, token)).Should().Be(svg);

        var assets = Path.Combine(layout.Workspace.FriendsDirectory, "assets");
        var outside = Path.Combine(layout.DataRoot, "outside.svg");
        await File.WriteAllTextAsync(outside, "private", token);
        File.CreateSymbolicLink(Path.Combine(assets, "linked.svg"), outside);
        (await admin.GetAsync("/Admin/Site/Friends/Avatar/linked.svg", token)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.Move(assets, assets + "-saved");
        Directory.CreateSymbolicLink(assets, layout.DataRoot);
        (await admin.GetAsync("/Admin/Site/Friends/Avatar/outside.svg", token)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.Delete(assets);
    }

    [Fact]
    public async Task ChangesRoundTripThroughLoaderAndRefreshIndex()
    {
        var token = TestContext.Current.CancellationToken;
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var layout = services.GetRequiredService<BocchiDataLayout>();
        var store = services.GetRequiredService<IContentStateStore>();
        var service = new FriendLinksService(layout, services.GetRequiredService<ContentScanner>(), store);
        await File.WriteAllTextAsync(layout.Workspace.FriendsFile, """
            custom: keep
            friends:
              - name: First
                url: https://first.example/
                extension: preserve-me
            """, token);
        var first = await service.ReadAsync(token);
        await service.SaveAsync(first.Revision, null, new FriendLink { Name = "Second", Url = "https://second.example/" }, token);
        var stale = () => service.DeleteAsync(first.Revision, 0, token);
        await stale.Should().ThrowAsync<InvalidOperationException>();

        var avatar = await service.UploadAvatarAsync("my avatar.png", new MemoryStream([1, 2, 3]), token);
        File.Exists(Path.Combine(layout.Workspace.FriendsDirectory, avatar)).Should().BeTrue();
        var snapshot = await service.ReadAsync(token);
        await service.SaveAsync(snapshot.Revision, 0, snapshot.Links[0] with
        {
            Name = "Renamed", Url = "https://new.example/", Status = ContentStatus.Archived,
            Description = "Description", Avatar = new MediaReference(avatar), Tags = ["web"],
        }, token);
        await service.MoveAsync((await service.ReadAsync(token)).Revision, 1, -1, token);
        (await service.ReadAsync(token)).Links.Select(link => link.Name).Should().Equal("Second", "Renamed");
        await service.MoveAsync((await service.ReadAsync(token)).Revision, 0, 1, token);
        await service.DeleteAsync((await service.ReadAsync(token)).Revision, 1, token);

        var yaml = await File.ReadAllTextAsync(layout.Workspace.FriendsFile, token);
        yaml.Should().Contain("custom: keep").And.Contain("extension: preserve-me");
        var result = FriendLinksLoader.Load(new ContentLocation(layout.WorkspaceRoot, "friends/friends.yaml"), yaml);
        result.Errors.Should().BeEmpty();
        var saved = result.Document.Should().ContainSingle().Which;
        saved.Avatar!.Path.Should().Be(avatar);
        saved.Status.Should().Be(ContentStatus.Archived);
        saved.Tags.Should().Equal("web");
        (await store.ListContentSummariesAsync(ContentKind.FriendLink, token)).Should().ContainSingle().Which.Title.Should().Be("Renamed");

        var revision = (await service.ReadAsync(token)).Revision;
        foreach (var bad in new[] { saved with { Name = " " }, saved with { Url = "javascript:alert(1)" } })
        {
            var edit = () => service.SaveAsync(revision, 0, bad, token);
            await edit.Should().ThrowAsync<InvalidDataException>();
        }
        foreach (var name in new[] { "../x.png", @"..\x.png", "x.exe" })
        {
            var upload = () => service.UploadAvatarAsync(name, Stream.Null, token);
            await upload.Should().ThrowAsync<InvalidDataException>();
        }
        var tooLarge = () => service.UploadAvatarAsync("big.png", new MemoryStream(new byte[FriendLinksService.MaxAvatarBytes + 1]), token);
        await tooLarge.Should().ThrowAsync<InvalidDataException>();
        await File.WriteAllTextAsync(layout.Workspace.SiteSettingsFile, "formatVersion: 99", token);
        var current = await service.ReadAsync(token);
        var delete = () => service.DeleteAsync(current.Revision, 0, token);
        await delete.Should().ThrowAsync<InvalidOperationException>();
        (await File.ReadAllTextAsync(layout.Workspace.FriendsFile, token)).Should().Be(yaml);
    }
}
