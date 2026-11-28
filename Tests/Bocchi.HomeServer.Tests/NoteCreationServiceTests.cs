using Bocchi.HomeServer.Services;
using Bocchi.Workspace;
using Bocchi.Workspace.Scanning;
using Microsoft.Extensions.DependencyInjection;

namespace Bocchi.HomeServer.Tests;

/// <summary>动态目录和发布时间应采用同一个站点时区。</summary>
public sealed class NoteCreationServiceTests
{
    [Theory]
    [InlineData("Asia/Tokyo", "0621/0130", "+09:00")]
    [InlineData("Unknown/Zone", "0620/1630", "+00:00")]
    public async Task CreateUsesSiteTimeOrLocalFallback(string zone, string directory, string offset)
    {
        var token = TestContext.Current.CancellationToken;
        using var factory = new IsolatedDataRootWebApplicationFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var layout = services.GetRequiredService<BocchiDataLayout>();
        await File.WriteAllTextAsync(layout.Workspace.SiteSettingsFile, $"formatVersion: 1\ntimeZone: {zone}\n", token);
        var creator = new NoteCreationService(layout, services.GetRequiredService<ContentScanner>(), new FixedClock(),
            services.GetRequiredService<SiteProfileSettingsService>());
        var path = await creator.CreateAsync("Hello", token);
        path.Should().StartWith($"notes/2026/{directory}-");
        var yaml = await File.ReadAllTextAsync(Path.Combine(layout.WorkspaceRoot, path), token);
        yaml.Should().Contain($"00{offset}").And.Contain("status: published");
        var folder = Path.GetFileName(Path.GetDirectoryName(path))!;
        yaml.Should().Contain($"id: {folder[5..]}");
    }

    private sealed class FixedClock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 6, 20, 16, 30, 0, TimeSpan.Zero);
    }
}
