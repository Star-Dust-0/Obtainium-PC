using ObtainiumPC.Services.Versioning;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.9: the update dialog labels an update as major, minor or patch, and says nothing
/// when the versions cannot be compared as numbers.
public class VersionChangeClassifierTests
{
    [Theory]
    [InlineData("1.2.3", "2.0.0", VersionChange.Major)]
    [InlineData("1.2.3", "1.3.0", VersionChange.Minor)]
    [InlineData("1.2.3", "1.2.4", VersionChange.Patch)]
    [InlineData("v1.2.3", "v1.2.10", VersionChange.Patch)]
    [InlineData("1.2", "1.3", VersionChange.Minor)]
    [InlineData("2.0.0", "1.9.9", VersionChange.Major)] // a downgrade still classifies
    [InlineData("1.2.3", "1.2.3", VersionChange.Unknown)]
    [InlineData("1.2.3", "nightly", VersionChange.Unknown)]
    [InlineData(null, "1.0.0", VersionChange.Unknown)]
    [InlineData("1.0.0", "", VersionChange.Unknown)]
    public void An_update_is_classified_by_its_numeric_parts(string? installed, string? latest, VersionChange expected)
        => Assert.Equal(expected, VersionChangeClassifier.Classify(installed, latest));

    [Theory]
    [InlineData(VersionChange.Major, "Major update")]
    [InlineData(VersionChange.Minor, "Minor update")]
    [InlineData(VersionChange.Patch, "Patch update")]
    [InlineData(VersionChange.Unknown, "")]
    public void Each_change_has_a_label_or_none(VersionChange change, string expected)
        => Assert.Equal(expected, VersionChangeClassifier.Describe(change));
}
