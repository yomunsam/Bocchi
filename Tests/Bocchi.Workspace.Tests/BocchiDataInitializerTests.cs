namespace Bocchi.Workspace.Tests;

public sealed class BocchiDataInitializerTests
{
    [Fact]
    public async Task Initialize_CreatesAllRequiredDirectoriesAndDefaultFiles()
    {
        using var temp = new TempDataRoot();
        var initializer = new BocchiDataInitializer(temp.Layout);

        await initializer.InitializeAsync();

        Directory.Exists(temp.Layout.StateDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.LogsDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.Workspace.PostsDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.Workspace.PagesDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.Workspace.WorksDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.Workspace.NotesDirectory).Should().BeTrue();
        Directory.Exists(temp.Layout.Workspace.SiteDirectory).Should().BeTrue();

        File.Exists(temp.Layout.Workspace.SiteSettingsFile).Should().BeTrue();
        File.Exists(temp.Layout.Workspace.NavigationFile).Should().BeTrue();
        File.Exists(temp.Layout.Workspace.FriendsFile).Should().BeTrue();
        File.Exists(temp.Layout.Workspace.ReadmeFile).Should().BeTrue();
        File.Exists(temp.Layout.Workspace.GitIgnoreFile).Should().BeTrue();
        var gitIgnore = await File.ReadAllLinesAsync(temp.Layout.Workspace.GitIgnoreFile);
        gitIgnore.Should().NotContain("**/*.webp");
        gitIgnore.Should().Contain(["**/*.thumb.*", "**/*.preview.*", "**/.cache/", ".DS_Store"]);
        var siteYaml = await File.ReadAllTextAsync(temp.Layout.Workspace.SiteSettingsFile);
        siteYaml.Should().Contain("defaultTitle: My Site");
        siteYaml.Should().Contain("copyright: Copyright © 2026 My Site.");
        var navigationYaml = await File.ReadAllTextAsync(temp.Layout.Workspace.NavigationFile);
        navigationYaml.Should().Contain("id: home");
        navigationYaml.Should().Contain("value: posts");
        navigationYaml.Should().Contain("id: about");
        navigationYaml.Should().Contain("label: i18n://common@menu.about");
        navigationYaml[navigationYaml.IndexOf("id: about", StringComparison.Ordinal)..].Should().NotContain("target:");
    }

    [Fact]
    public async Task Initialize_IsIdempotent_AndDoesNotOverwriteUserFiles()
    {
        using var temp = new TempDataRoot();
        var initializer = new BocchiDataInitializer(temp.Layout);
        await initializer.InitializeAsync();

        var customSite = "title: 用户自定义\nbaseUrl: https://me.example/\n";
        await File.WriteAllTextAsync(temp.Layout.Workspace.SiteSettingsFile, customSite);

        // Run again — must not clobber.
        await initializer.InitializeAsync();
        var actual = await File.ReadAllTextAsync(temp.Layout.Workspace.SiteSettingsFile);
        actual.Should().Be(customSite);
    }
}
