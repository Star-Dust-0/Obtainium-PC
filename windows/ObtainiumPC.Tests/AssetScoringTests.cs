using ObtainiumPC.Sources;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.6: the release file a Windows user actually wants wins deterministically, and the
/// variant they picked once keeps being picked (version-normalized pattern memory).
public class AssetScoringTests
{
    private static AssetPreferences Prefs(string arch = "x64", bool installer = true, bool msi = false, string? learned = null)
        => new(arch, installer, msi, learned);

    private static int Best(IEnumerable<string> names, AssetPreferences prefs)
        => AssetScoringService.BestIndex(names.ToList(), prefs);

    [Fact]
    public void The_matching_architecture_beats_another_architecture()
    {
        var names = new[] { "tool-1.0-win-arm64.exe", "tool-1.0-win-x64.exe", "tool-1.0-win-ia32.exe" };
        Assert.Equal(1, Best(names, Prefs("x64")));
        Assert.Equal(0, Best(names, Prefs("arm64")));
        Assert.Equal(2, Best(names, Prefs("x86")));
    }

    [Fact]
    public void An_installer_beats_a_portable_archive_unless_the_user_prefers_portable()
    {
        var names = new[] { "tool-1.0-win-x64.zip", "tool-1.0-win-x64.exe" };
        Assert.Equal(1, Best(names, Prefs(installer: true)));
        Assert.Equal(0, Best(names, Prefs(installer: false)));
    }

    [Fact]
    public void Msi_wins_only_when_it_is_preferred()
    {
        var names = new[] { "tool-1.0-win-x64.exe", "tool-1.0-win-x64.msi" };
        Assert.Equal(0, Best(names, Prefs(msi: false)));
        Assert.Equal(1, Best(names, Prefs(msi: true)));
    }

    [Fact]
    public void Legacy_windows_and_debug_helpers_are_pushed_down()
    {
        var names = new[] { "tool-1.0-win7-x64.exe", "tool-1.0-win-x64.exe" };
        Assert.Equal(1, Best(names, Prefs()));
        var debug = new[] { "tool-1.0-win-x64-symbols.exe", "tool-1.0-win-x64.exe" };
        Assert.Equal(1, Best(debug, Prefs()));
    }

    [Fact]
    public void The_variant_picked_before_wins_even_when_another_file_scores_higher_by_rule()
    {
        // The user chose the portable zip once; it must stay the default next release.
        var names = new[] { "tool-2.0-win-x64.exe", "tool-2.0-win-x64.zip" };
        Assert.Equal(0, Best(names, Prefs(installer: true)));
        Assert.Equal(1, Best(names, Prefs(installer: true, learned: "tool-*-win-x64.zip")));
    }

    [Theory]
    [InlineData("tool-1.2.3-win-x64.exe", "tool-*-win-x64.exe")]
    [InlineData("Tool_v1.2.3_x64.msi", "Tool_*_x64.msi")]
    [InlineData("app-2.0.0-beta.1-win64.zip", "app-*-win64.zip")]
    [InlineData("noversion.exe", "noversion.exe")]
    public void The_pattern_replaces_version_tokens_and_leaves_the_rest_alone(string fileName, string expected)
        => Assert.Equal(expected, AssetScoringService.PatternFor(fileName));

    [Fact]
    public void A_pattern_matches_the_same_variant_of_another_release()
    {
        var pattern = AssetScoringService.PatternFor("tool-1.2.3-win-x64.exe");
        Assert.True(AssetScoringService.Matches(pattern, "tool-1.3.0-win-x64.exe"));
        Assert.False(AssetScoringService.Matches(pattern, "tool-1.3.0-win-arm64.exe"));
        Assert.False(AssetScoringService.Matches(pattern, "other-1.3.0-win-x64.exe"));
        Assert.False(AssetScoringService.Matches("", "tool-1.3.0-win-x64.exe"));
    }

    [Fact]
    public void An_empty_release_has_no_best_asset()
        => Assert.Equal(-1, AssetScoringService.BestIndex(Array.Empty<string>(), Prefs()));

    [Fact]
    public void The_current_architecture_is_one_of_the_names_releases_use()
        => Assert.Contains(AssetScoringService.CurrentArch(), new[] { "x64", "x86", "arm64" });
}
