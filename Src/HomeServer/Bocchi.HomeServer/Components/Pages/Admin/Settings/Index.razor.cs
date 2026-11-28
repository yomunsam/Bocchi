using Bocchi.ContentModel;
using Bocchi.HomeServer.Services;

namespace Bocchi.HomeServer.Components.Pages.Admin.Settings;

/// <summary>站点扩展配置表单独立读写工作区。</summary>
public partial class Index
{
    private string? _authorName, _authorEmail, _authorBio, _authorAvatar;
    private bool _enableRss, _enableSitemap, _enableSearch, _extendedSaving, _profileLoaded;
    private int _feedCount;
    private string _robotsAllow = "/", _robotsDisallow = "";
    private string? _extendedFeedback;
    private List<SocialRow> _social = [];

    protected override async Task OnParametersSetAsync()
    {
        if (CurrentSection != ProfileSection)
        {
            _profileLoaded = false;
            return;
        }

        if (_profileLoaded)
        {
            return;
        }

        var value = await SiteProfileSettings.GetExtendedSettingsAsync();
        _authorName = value.AuthorName;
        _authorEmail = value.AuthorEmail;
        _authorBio = value.AuthorBio;
        _authorAvatar = value.AuthorAvatar;
        _social = value.Social.Select(link => new SocialRow { Platform = link.Platform, Url = link.Url }).ToList();
        _enableRss = value.EnableRss;
        _enableSitemap = value.EnableSitemap;
        _enableSearch = value.EnableSearch;
        _feedCount = value.FeedItemCount;
        _robotsAllow = string.Join(Environment.NewLine, value.RobotsAllow);
        _robotsDisallow = string.Join(Environment.NewLine, value.RobotsDisallow);
        _extendedFeedback = null;
        _profileLoaded = true;
    }

    private async Task SaveExtendedAsync()
    {
        if (_extendedSaving)
        {
            return;
        }

        _extendedSaving = true;
        try
        {
            await SiteProfileSettings.SaveExtendedSettingsAsync(new SiteExtendedSettings
            {
                AuthorName = _authorName, AuthorEmail = _authorEmail, AuthorBio = _authorBio, AuthorAvatar = _authorAvatar,
                EnableRss = _enableRss, EnableSitemap = _enableSitemap, EnableSearch = _enableSearch, FeedItemCount = _feedCount,
                Social = _social.Select(row => new SocialLink(row.Platform, row.Url)).ToList(),
                RobotsAllow = _robotsAllow.Split('\n'), RobotsDisallow = _robotsDisallow.Split('\n'),
            });
            _extendedFeedback = I18n["settings.profile.saved"];
        }
        catch (ArgumentException)
        {
            _extendedFeedback = I18n["settings.profile.invalidExtended"];
        }
        catch (InvalidOperationException)
        {
            _extendedFeedback = I18n["settings.profile.invalidFile"];
        }
        finally
        {
            _extendedSaving = false;
        }
    }

    /// <summary>用行对象标识控件，删除时保留其他行的编辑状态。</summary>
    private sealed class SocialRow
    {
        /// <summary>社交平台名称。</summary>
        public string Platform { get; set; } = "";

        /// <summary>社交主页地址。</summary>
        public string Url { get; set; } = "";
    }
}
