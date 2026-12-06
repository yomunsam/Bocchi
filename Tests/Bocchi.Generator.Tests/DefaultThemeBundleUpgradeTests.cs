using Bocchi.Themes.BuiltIn.Bundle;
using Bocchi.Workspace;

namespace Bocchi.Generator.Tests;

/// <summary>内置 Theme 按文件哈希升级：未改过的文件会被覆盖，改过的保留。</summary>
public sealed class DefaultThemeBundleUpgradeTests
{

    [Fact]
    public async Task EnsureAsync_RemovesObsoleteUntouchedFilesAndTracksLocalEdits()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var root = Path.Combine(directory.FullName, DefaultThemeBundle.ThemeId);
            var nested = Directory.CreateDirectory(Path.Combine(root, "old", "nested")).FullName;
            var obsolete = Path.Combine(nested, "unused");
            var edited = Path.Combine(root, "local");
            await File.WriteAllTextAsync(obsolete, "bundled", ct);
            await File.WriteAllTextAsync(edited, "edited", ct);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("bundled"u8));
            var manifest = DefaultThemeBundle.ResolveHashManifestPath(directory.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
            var previous = new Dictionary<string, string> { ["old/nested/unused"] = hash, ["local"] = hash };
            await File.WriteAllTextAsync(manifest, System.Text.Json.JsonSerializer.Serialize(previous), ct);

            (await DefaultThemeBundle.EnsureAsync(directory.FullName, ct)).Should().Equal("local");
            Directory.Exists(Path.Combine(root, "old")).Should().BeFalse();
            (await File.ReadAllTextAsync(edited, ct)).Should().Be("edited");
            (await DefaultThemeBundle.EnsureAsync(directory.FullName, ct)).Should().Equal("local");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task EnsureAsync_OverwritesUntouchedFiles_AndKeepsEditedOnes()
    {
        var root = Path.Combine(Path.GetTempPath(), "bocchi-bundle-" + Guid.NewGuid().ToString("N"));
        try
        {
            var layout = new BocchiDataLayout(root);
            Directory.CreateDirectory(layout.ThemesDirectory);

            var edited = await DefaultThemeBundle.EnsureAsync(layout.ThemesDirectory, TestContext.Current.CancellationToken);
            edited.Should().BeEmpty();

            var themeRoot = Path.Combine(layout.ThemesDirectory, DefaultThemeBundle.ThemeId);
            var appCss = Path.Combine(themeRoot, "assets", "app.css");
            File.Exists(appCss).Should().BeTrue();
            var original = await File.ReadAllTextAsync(appCss, TestContext.Current.CancellationToken);
            original.Length.Should().BeGreaterThan(0);

            // 模拟用户编辑
            await File.WriteAllTextAsync(appCss, "/* user edit */\n" + original, TestContext.Current.CancellationToken);

            // 再跑一次：改过的文件应保留，并出现在返回列表
            edited = await DefaultThemeBundle.EnsureAsync(layout.ThemesDirectory, TestContext.Current.CancellationToken);
            edited.Should().Contain("assets/app.css");
            (await File.ReadAllTextAsync(appCss, TestContext.Current.CancellationToken)).Should().StartWith("/* user edit */");

            // theme.json 未改过，版本应升到内置的 0.5.0
            var manifest = await File.ReadAllTextAsync(Path.Combine(themeRoot, "theme.json"), TestContext.Current.CancellationToken);
            manifest.Should().Contain("\"version\": \"0.5.0\"");
            File.Exists(DefaultThemeBundle.ResolveHashManifestPath(layout.ThemesDirectory)).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task EnsureAsync_FirstManifest_KeepsPreExistingEditedFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "bocchi-bundle-firstrun-" + Guid.NewGuid().ToString("N"));
        try
        {
            var layout = new BocchiDataLayout(root);
            var themeRoot = Path.Combine(layout.ThemesDirectory, DefaultThemeBundle.ThemeId);
            var appCss = Path.Combine(themeRoot, "assets", "app.css");
            Directory.CreateDirectory(Path.GetDirectoryName(appCss)!);
            const string userContent = "/* local edit before first hash manifest */\nbody { color: red; }\n";
            await File.WriteAllTextAsync(appCss, userContent, TestContext.Current.CancellationToken);

            File.Exists(DefaultThemeBundle.ResolveHashManifestPath(layout.ThemesDirectory)).Should().BeFalse();

            var edited = await DefaultThemeBundle.EnsureAsync(layout.ThemesDirectory, TestContext.Current.CancellationToken);
            edited.Should().Contain("assets/app.css");
            (await File.ReadAllTextAsync(appCss, TestContext.Current.CancellationToken)).Should().Be(userContent);
            File.Exists(DefaultThemeBundle.ResolveHashManifestPath(layout.ThemesDirectory)).Should().BeTrue();

            edited = await DefaultThemeBundle.EnsureAsync(layout.ThemesDirectory, TestContext.Current.CancellationToken);
            edited.Should().Contain("assets/app.css");
            (await File.ReadAllTextAsync(appCss, TestContext.Current.CancellationToken)).Should().Be(userContent);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
