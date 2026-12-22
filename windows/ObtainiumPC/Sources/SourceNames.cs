namespace ObtainiumPC.Sources;

/// <summary>
/// Pure host/override-name classification: which source owns a URL. No AppSourceBase, no HttpClient,
/// no settings — the app list asks this for every row and on every search keystroke, so it must stay
/// an allocation-free string match. SourceCatalog.Resolve() owns the real object graph.
/// </summary>
public static class SourceNames
{
    /// Sources that serve Windows software. Obtainium-PC is Windows-only: every other source in the
    /// catalog is an Android app store/repository and is not offered for adding, overriding, searching
    /// or importing (its resolver code is kept dormant).
    public static readonly string[] Windows =
        { "GitHub", "GitLab", "Forgejo (Codeberg)", "SourceForge", "SourceHut", "itch.io", "Jenkins", "HTML", "Direct File Link" };

    /// Every name ResolveByName accepts (the "Override Source" catalog).
    public static readonly string[] All =
    {
        "GitHub", "GitLab", "Forgejo (Codeberg)", "SourceForge", "SourceHut", "NeutronCode", "itch.io",
        "F-Droid", "F-Droid Third-Party Repo", "Jenkins", "Telegram App", "IzzyOnDroid", "Tencent App Store",
        "Aptoide", "RockMods", "Farsroid", "Vivo App Store", "LiteAPKs", "Apk4Free", "APKCombo", "APKPure",
        "Uptodown", "RuStore", "APKMirror", "Huawei AppGallery", "Samsung Galaxy Store", "HTML", "Direct File Link",
    };

    /// The source name a host belongs to. Mirrors the host table in SourceCatalog.Resolve()
    /// (SourceCatalogNameTests keeps the two in step).
    public static string? ForHost(string host)
    {
        if (host == "github.com" || host == "www.github.com") return "GitHub";
        if (host == "gitlab.com" || host == "www.gitlab.com") return "GitLab";
        if (host == "codeberg.org" || host == "www.codeberg.org") return "Forgejo (Codeberg)";
        if (host == "apkcombo.com" || host == "www.apkcombo.com") return "APKCombo";
        if (host == "apkpure.net" || host == "apkpure.com" || host.EndsWith(".apkpure.net") || host.EndsWith(".apkpure.com")) return "APKPure";
        if (host == "uptodown.com" || host.EndsWith(".uptodown.com")) return "Uptodown";
        if (host == "rustore.ru" || host.EndsWith(".rustore.ru")) return "RuStore";
        if (host == "apkmirror.com" || host.EndsWith(".apkmirror.com")) return "APKMirror";
        if (host == "galaxystore.samsung.com" || host == "apps.samsung.com" || host == "apps.samsung.cn"
            || host == "galaxyappstore.com" || host == "apps.galaxyappstore.com") return "Samsung Galaxy Store";
        if (host == "appgallery.huawei.com" || host == "appgallery.cloud.huawei.com" || host == "appgallery.huawei.ru"
            || host.EndsWith(".appgallery.huawei.com") || host.EndsWith(".appgallery.cloud.huawei.com") || host.EndsWith(".appgallery.huawei.ru"))
            return "Huawei AppGallery";
        if (host == "apk4free.net" || host == "www.apk4free.net") return "Apk4Free";
        if (host == "liteapks.com" || host == "www.liteapks.com") return "LiteAPKs";
        if (host == "farsroid.com" || host == "www.farsroid.com") return "Farsroid";
        if (host == "h5.appstore.vivo.com.cn" || host == "h5coml.vivo.com.cn" || host == "detail-browser.vivo.com.cn") return "Vivo App Store";
        if (host == "aptoide.com" || host.EndsWith(".aptoide.com")) return "Aptoide";
        if (host == "rockmods.net" || host == "www.rockmods.net") return "RockMods";
        if (host == "sj.qq.com") return "Tencent App Store";
        if (host == "coolapk.com" || host.EndsWith(".coolapk.com")) return "CoolApk";
        if (host == "android.izzysoft.de" || host == "apt.izzysoft.de" || host == "izzysoft.de" || host == "www.izzysoft.de") return "IzzyOnDroid";
        if (host == "telegram.org" || host == "www.telegram.org") return "Telegram App";
        if (host == "f-droid.org" || host == "www.f-droid.org") return "F-Droid";
        if (host == "itch.io" || host.EndsWith(".itch.io")) return "itch.io";
        if (host == "neutroncode.com" || host == "www.neutroncode.com") return "NeutronCode";
        if (host == "git.sr.ht") return "SourceHut";
        if (host == "sourceforge.net" || host == "www.sourceforge.net") return "SourceForge";
        return null;
    }

    /// The source name for a URL, or for an explicit override name. False when the host is unknown or
    /// the override is not a catalog source.
    public static bool TryGet(string url, string? overrideSource, out string? name)
    {
        if (!string.IsNullOrEmpty(overrideSource))
        {
            if (Array.IndexOf(All, overrideSource) < 0) { name = null; return false; }
            name = overrideSource;
            return true;
        }
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";
        name = ForHost(host);
        return name != null;
    }

    /// True when the resolved name is not one of the Windows-capable sources. Unknown records are not
    /// classified as Android: they are kept exactly as they are.
    public static bool IsAndroidOnly(string? name) =>
        name != null && Array.IndexOf(Windows, name) < 0;
}
