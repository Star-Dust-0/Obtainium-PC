using ObtainiumPC.Services.Settings;
using ObtainiumPC.Sources;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 1.1: source classification must be pure name matching. The app list calls it for every row
/// and on every search keystroke, so building an AppSourceBase (and, before the shared clients, an
/// HttpClient with its handler) just to read a string was a per-keystroke allocation storm.
public class SourceCatalogNameTests
{
    private static AppSettings Settings() => new();

    [Theory]
    [InlineData("https://github.com/a/b", "GitHub")]
    [InlineData("https://www.github.com/a/b", "GitHub")]
    [InlineData("https://gitlab.com/a/b", "GitLab")]
    [InlineData("https://codeberg.org/a/b", "Forgejo (Codeberg)")]
    [InlineData("https://sourceforge.net/projects/x", "SourceForge")]
    [InlineData("https://git.sr.ht/~u/repo", "SourceHut")]
    [InlineData("https://itch.io/game/x", "itch.io")]
    [InlineData("https://f-droid.org/packages/x", "F-Droid")]
    [InlineData("https://apkpure.com/x", "APKPure")]
    [InlineData("https://uptodown.com/x", "Uptodown")]
    [InlineData("https://example.com/file.exe", null)]
    public void TryGetSourceName_matches_the_host(string url, string? expected)
    {
        var ok = SourceNames.TryGet(url, null, out var name);
        Assert.Equal(expected != null, ok);
        Assert.Equal(expected, name);
    }

    [Fact]
    public void An_override_name_wins_and_an_unknown_override_is_unresolvable()
    {
        Assert.True(SourceNames.TryGet("https://example.com/x", "HTML", out var html));
        Assert.Equal("HTML", html);
        Assert.False(SourceNames.TryGet("https://github.com/a/b", "NotASource", out var none));
        Assert.Null(none);
    }

    /// The host table in NameForHost must agree with the real Resolve() for every source; otherwise the
    /// list would label a row differently from the source that actually handles it.
    [Theory]
    [InlineData("https://github.com/a/b")]
    [InlineData("https://gitlab.com/a/b")]
    [InlineData("https://codeberg.org/a/b")]
    [InlineData("https://sourceforge.net/projects/x")]
    [InlineData("https://git.sr.ht/~u/repo")]
    [InlineData("https://itch.io/game/x")]
    [InlineData("https://f-droid.org/packages/x")]
    [InlineData("https://apkpure.com/x")]
    [InlineData("https://uptodown.com/x")]
    [InlineData("https://apkmirror.com/x")]
    [InlineData("https://rustore.ru/x")]
    [InlineData("https://aptoide.com/x")]
    public void Pure_name_matches_what_Resolve_returns(string url)
    {
        var resolved = SourceCatalog.Resolve(url, Settings());
        Assert.True(SourceNames.TryGet(url, null, out var name));
        Assert.Equal(resolved.Name, name);
    }

    [Fact]
    public void Every_override_name_resolves_to_that_source()
    {
        foreach (var name in SourceCatalog.OverrideSourceNames)
        {
            Assert.True(SourceNames.TryGet("https://example.com/x", name, out var got));
            Assert.Equal(name, got);
        }
    }

    [Fact]
    public void Classification_builds_no_source_objects()
    {
        var before = SourceCatalog.SourcesBuilt;
        for (var i = 0; i < 200; i++)
        {
            SourceNames.TryGet("https://github.com/a/b", null, out _);
            SourceNames.TryGet("https://apkpure.com/x", "HTML", out _);
            SourceCatalog.IsAndroidOnlyApp("https://github.com/a/b", null, Settings());
            SourceCatalog.IsAndroidOnlyApp("https://apkpure.com/x", null, Settings());
        }
        Assert.Equal(before, SourceCatalog.SourcesBuilt);
    }

    [Fact]
    public void Android_only_classification_uses_the_same_pure_table()
    {
        Assert.False(SourceCatalog.IsAndroidOnlyApp("https://github.com/a/b", null, Settings()));
        Assert.False(SourceCatalog.IsAndroidOnlyApp("https://example.com/x.exe", null, Settings())); // unknown: kept as-is
        Assert.True(SourceCatalog.IsAndroidOnlyApp("https://apkpure.com/x", null, Settings()));
        Assert.True(SourceCatalog.IsAndroidOnlyApp("https://example.com/x", "APKPure", Settings()));
        Assert.False(SourceCatalog.IsAndroidOnlyApp("https://example.com/x", "NotASource", Settings()));
    }
}
