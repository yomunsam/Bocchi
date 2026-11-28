using Bocchi.Workspace.Content;
using Bocchi.Workspace.Content.Loaders;

namespace Bocchi.Workspace.Tests;

/// <summary>验证文件读取、写入防线和站点加载器对格式版本的共同约定。</summary>
public sealed class WorkspaceFormatVersionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("formatVersion:\n")]
    [InlineData("formatVersion: \"    \"\n")]
    public void Read_MissingOrBlankScalar_UsesVersionOne(string versionLine)
    {
        var yaml = versionLine + "title: Test\n";

        WorkspaceFormatVersion.TryReadFromYamlText(yaml, out var version).Should().BeTrue();
        version.Should().Be(1);
    }

    [Theory]
    [InlineData("\"abc\"")]
    [InlineData("\"2.0\"")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("[1]")]
    [InlineData("{ major: 1 }")]
    [InlineData("2147483648")]
    public async Task Read_InvalidVersion_RefusesWritesAndReportsLoaderError(string value)
    {
        using var temp = new TempDataRoot();
        var path = temp.Layout.Workspace.SiteSettingsFile;
        Directory.CreateDirectory(temp.Layout.Workspace.SiteDirectory);
        var yaml = $"title: Test\nformatVersion: {value}\n";
        await File.WriteAllTextAsync(path, yaml);
        var before = await File.ReadAllBytesAsync(path);

        WorkspaceFormatVersion.TryReadFromYamlText(yaml, out _).Should().BeFalse();
        WorkspaceFormatVersion.TryReadFromFile(path, out _).Should().BeFalse();
        var check = () => WorkspaceFormatVersion.EnsureExistingFileAllowsWrite(path);
        check.Should().Throw<InvalidOperationException>().WithMessage("*formatVersion*正整数*");
        (await File.ReadAllBytesAsync(path)).Should().Equal(before);

        var location = new ContentLocation(temp.Layout.WorkspaceRoot, "site/site.yaml");
        var loaded = SiteSettingsLoader.Load(location, yaml, null, null);
        loaded.Document.Should().BeNull();
        loaded.Errors.Should().ContainSingle(x => x.Code == "SITE_FORMAT_VERSION_INVALID");
    }
}
