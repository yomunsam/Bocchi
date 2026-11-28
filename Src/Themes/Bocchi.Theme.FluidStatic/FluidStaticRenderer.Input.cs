using System.Text.Json;

using Bocchi.GeneratorContract;

namespace Bocchi.Theme.FluidStatic;

/// <summary>默认静态 Theme renderer 的 Theme Contract 输入读取与 schema 多语言字段解析。</summary>
public sealed partial class FluidStaticRenderer
{
    /// <summary>读取静态渲染需要的 Theme Contract 输入。</summary>
    private static async Task<ThemeInputSet> ReadInputAsync(string inputDirectory, CancellationToken cancellationToken)
    {
        return new ThemeInputSet(
            await ReadDataAsync(inputDirectory, "theme-context.json", cancellationToken).ConfigureAwait(false),
            ReadNavigationItems(await ReadDataAsync(inputDirectory, "navigation.json", cancellationToken).ConfigureAwait(false)),
            await ReadArrayAsync(inputDirectory, "post-categories.json", cancellationToken).ConfigureAwait(false),
            File.Exists(Path.Combine(inputDirectory, "work-categories.json"))
                ? await ReadArrayAsync(inputDirectory, "work-categories.json", cancellationToken).ConfigureAwait(false)
                : [],
            await ReadArrayAsync(inputDirectory, "posts.json", cancellationToken).ConfigureAwait(false),
            await ReadArrayAsync(inputDirectory, "pages.json", cancellationToken).ConfigureAwait(false),
            await ReadArrayAsync(inputDirectory, "works.json", cancellationToken).ConfigureAwait(false),
            await ReadArrayAsync(inputDirectory, "notes.json", cancellationToken).ConfigureAwait(false),
            await ReadArrayAsync(inputDirectory, "friends.json", cancellationToken).ConfigureAwait(false));
    }

    /// <summary>读取单个 envelope 的 <c>data</c> 对象，并验证 Theme Contract 版本。</summary>
    private static async Task<JsonElement> ReadDataAsync(string inputDirectory, string fileName, CancellationToken cancellationToken)
    {
        var path = Path.Combine(inputDirectory, fileName);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, useAsync: true);
        try
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            var version = root.GetProperty("contractVersion").GetString();
            if (!ThemeContractVersion.IsCompatible(version))
            {
                throw new FluidStaticException($"Theme 输入 '{fileName}' contractVersion='{version}'，当前只支持同 major 且 minor ≤ '{ThemeContractVersion.Current}'。");
            }

            return root.GetProperty("data").Clone();
        }
        catch (JsonException ex)
        {
            throw new FluidStaticException($"Theme 输入 '{fileName}' 不是合法 JSON。", ex);
        }
    }

    /// <summary>读取 envelope 的 <c>data</c> 数组。</summary>
    private static async Task<JsonElement[]> ReadArrayAsync(string inputDirectory, string fileName, CancellationToken cancellationToken)
    {
        var data = await ReadDataAsync(inputDirectory, fileName, cancellationToken).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array)
        {
            throw new FluidStaticException($"Theme 输入 '{fileName}' 的 data 必须是 array。");
        }

        return data.EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    /// <summary>仅导出当前 schema 声明的多语言字段；各语言列表的缺位保留为空。</summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> ReadConfigTextAsync(
        string themeRoot,
        JsonElement context,
        CancellationToken cancellationToken)
    {
        var schema = await TryReadConfigSchemaAsync(themeRoot, cancellationToken).ConfigureAwait(false);
        if (schema is null)
        {
            return new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        }

        using var document = JsonDocument.Parse(schema);
        if (!document.RootElement.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        }

        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.Object))
        {
            if (!group.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var field in fields.EnumerateArray().Where(field => field.ValueKind == JsonValueKind.Object))
            {
                var key = GetString(field, "key");
                if (string.IsNullOrWhiteSpace(key)) continue;
                var path = new[] { "theme", "config" }.Concat(key.Split('.')).ToArray();
                var clientKey = $"theme.config.{key}";
                switch (GetString(field, "type"))
                {
                    case "localizedText":
                        result[clientKey] = ReadLocalizedTextConfig(context, path);
                        break;
                    case "localizedTextList":
                        var lists = ReadLocalizedTextListConfig(context, path);
                        var count = lists.Values.Select(list => list.Length).DefaultIfEmpty().Max();
                        for (var index = 0; index < count; index++)
                        {
                            result[$"{clientKey}.{index}"] = lists.ToDictionary(pair => pair.Key,
                                pair => pair.Value.ElementAtOrDefault(index) ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                        }
                        break;
                }
            }
        }

        return result;
    }

    /// <summary>读取当前 Theme 自己的可选 schema；缺失时不导出配置字段。</summary>
    private static async Task<string?> TryReadConfigSchemaAsync(
        string themeRoot,
        CancellationToken cancellationToken)
    {
        var schemaPath = Path.Combine(themeRoot, "config-schema.json");
        if (File.Exists(schemaPath))
        {
            return await File.ReadAllTextAsync(schemaPath, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>读取 navigation.json 的 items 数组；无菜单时返回空数组。</summary>
    private static JsonElement[] ReadNavigationItems(JsonElement navigationData)
    {
        if (navigationData.ValueKind != JsonValueKind.Object ||
            !navigationData.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return items.EnumerateArray().Select(item => item.Clone()).ToArray();
    }
}
