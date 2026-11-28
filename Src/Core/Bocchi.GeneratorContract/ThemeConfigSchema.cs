using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bocchi.GeneratorContract;

/// <summary>Theme 配置 schema 字段支持的类型。对应 <c>Docs/Architecture.md §7.4</c>。</summary>
/// <remarks>
/// 枚举值名称（<c>String</c>、<c>Number</c>、<c>Boolean</c> 等）直接对应 Theme Contract 中
/// <c>config-schema.json</c> 的字段 <c>type</c> 取值，不能改名。
/// </remarks>
#pragma warning disable CA1720 // Identifier contains type name — names mandated by Theme Contract v1.
[JsonConverter(typeof(JsonStringEnumConverter<ThemeConfigFieldType>))]
public enum ThemeConfigFieldType
{
    String,
    Number,
    Boolean,
    Select,
    MultiSelect,
    Color,
    Image,
    Url,
    LocalizedText,
    LocalizedTextList,
    Group,
}
#pragma warning restore CA1720

/// <summary>Theme 配置 schema 中的单个字段。</summary>
public sealed record ThemeConfigField
{
    /// <summary>字段 key，支持点分路径，例如 <c>reading.showUpdatedAt</c>。</summary>
    public required string Key { get; init; }

    /// <summary>字段类型，决定 Dashboard 使用的输入控件。</summary>
    public required ThemeConfigFieldType Type { get; init; }

    /// <summary>字段标题。</summary>
    public required string Title { get; init; }

    /// <summary>字段说明。</summary>
    public string? Description { get; init; }

    /// <summary>输入框中的占位文字。</summary>
    public string? Placeholder { get; init; }

    /// <summary>字段的辅助说明。</summary>
    public string? HelpText { get; init; }

    /// <summary>是否为必填字段。</summary>
    public bool Required { get; init; }

    /// <summary>控制字段显隐的条件。</summary>
    public ThemeConfigVisibilityRule? VisibleWhen { get; init; }

    /// <summary>文本字段的可选表现层格式，例如 <c>inlineColor</c>；未声明时按 plain text 处理。</summary>
    public string? TextFormat { get; init; }

    /// <summary>字段默认值，类型由字段声明决定。</summary>
    public object? Default { get; init; }

    /// <summary>Select 和 MultiSelect 字段的可选项，每项是 value/label 对象。</summary>
    public IReadOnlyList<ThemeConfigOption>? Options { get; init; }
}

/// <summary>Theme 配置字段的可选项，Value 用于保存，Label 用于 Dashboard 展示。</summary>
[JsonConverter(typeof(ThemeConfigOptionJsonConverter))]
public sealed record ThemeConfigOption
{
    /// <summary>写入 Theme 配置 JSON 的稳定值。</summary>
    public required string Value { get; init; }

    /// <summary>展示给用户看的标签；缺失时回退到 Value。</summary>
    public string? Label { get; init; }
}

/// <summary>Theme 配置 schema 中的字段分组（对应一个设置 Tab）。</summary>
public sealed record ThemeConfigGroup
{
    /// <summary>分组标识。</summary>
    public required string Id { get; init; }

    /// <summary>分组标题。</summary>
    public required string Title { get; init; }

    /// <summary>分组内字段声明。</summary>
    public IReadOnlyList<ThemeConfigField> Fields { get; init; } = [];
}

/// <summary>
/// Theme 配置 schema。对应 <c>config-schema.json</c>。
/// </summary>
public sealed record ThemeConfigSchema
{
    /// <summary>配置结构版本，缺省时使用 1.0。</summary>
    public string? SchemaVersion { get; init; }

    /// <summary>Theme 配置字段分组。</summary>
    public IReadOnlyList<ThemeConfigGroup> Groups { get; init; } = [];
}

/// <summary>配置字段的条件，可按键比较或组合子条件。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ThemeConfigVisibilityRule
{
    /// <summary>要读取的配置键。</summary>
    public string? Key { get; init; }

    /// <summary>要求字段值等于此值。</summary>
    [JsonPropertyName("equals")]
    public JsonElement? EqualValue { get; init; }

    /// <summary>要求字段值不同于此值。</summary>
    [JsonPropertyName("notEquals")]
    public JsonElement? NotEquals { get; init; }

    /// <summary>允许的值。</summary>
    public IReadOnlyList<JsonElement>? In { get; init; }

    /// <summary>要求所有子条件成立。</summary>
    public IReadOnlyList<ThemeConfigVisibilityRule>? All { get; init; }

    /// <summary>要求至少一个子条件成立。</summary>
    public IReadOnlyList<ThemeConfigVisibilityRule>? Any { get; init; }

    /// <summary>检查叶子和组合结构，最多允许十层。</summary>
    public bool IsValid(int depth = 1)
    {
        if (depth > 10)
        {
            return false;
        }

        if (All is null && Any is null)
        {
            return !string.IsNullOrWhiteSpace(Key) && (EqualValue.HasValue || NotEquals.HasValue || In is { Count: > 0 });
        }

        var children = All ?? Any!;
        return Key is null && EqualValue is null && NotEquals is null && In is null &&
            (All is null || Any is null) && children.Count > 0 &&
            children.All(child => child is not null && child.IsValid(depth + 1));
    }

    /// <summary>用表单中当前的 JSON 值求解已校验的条件。</summary>
    public bool Matches(Func<string, JsonElement?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (All is not null)
        {
            return All.All(rule => rule.Matches(read));
        }

        if (Any is not null)
        {
            return Any.Any(rule => rule.Matches(read));
        }

        return Key is not null && read(Key) is { } value &&
            (EqualValue is null || JsonElement.DeepEquals(value, EqualValue.Value)) &&
            (NotEquals is null || !JsonElement.DeepEquals(value, NotEquals.Value)) &&
            (In is null || In.Any(item => JsonElement.DeepEquals(value, item)));
    }
}

/// <summary>读写 value/label 形式的 option 对象。</summary>
internal sealed class ThemeConfigOptionJsonConverter : JsonConverter<ThemeConfigOption>
{
    /// <inheritdoc />
    public override ThemeConfigOption Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Theme config option must be an object with value/label.");
        }

        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        var valueText = ReadString(root, "value");
        if (string.IsNullOrWhiteSpace(valueText))
        {
            throw new JsonException("Theme config option object must contain a non-empty value.");
        }

        return new ThemeConfigOption
        {
            Value = valueText.Trim(),
            Label = ReadString(root, "label")?.Trim(),
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ThemeConfigOption value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("value", value.Value);
        if (!string.IsNullOrWhiteSpace(value.Label))
        {
            writer.WriteString("label", value.Label);
        }

        writer.WriteEndObject();
    }

    /// <summary>安全读取 option 对象中的字符串字段。</summary>
    private static string? ReadString(JsonElement root, string propertyName)
        => root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
