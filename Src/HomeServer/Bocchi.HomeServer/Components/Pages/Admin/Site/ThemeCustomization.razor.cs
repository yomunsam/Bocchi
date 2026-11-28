using System.Text.Json;

using Bocchi.HomeServer.Services;

namespace Bocchi.HomeServer.Components.Pages.Admin.Site;

/// <summary>按内存中的表单值决定字段是否显示。</summary>
public partial class ThemeCustomization
{
    private bool IsFieldVisible(ThemeConfigFieldView field)
        => field.VisibleWhen?.Matches(ReadFormValue) ?? true;

    private JsonElement? ReadFormValue(string key)
    {
        var field = _customization?.Groups.SelectMany(group => group.Fields).FirstOrDefault(item => item.Key == key);
        return field is null ? null : ThemeSettingsService.GetComparisonValue(field, BuildValueInput(field));
    }
}
