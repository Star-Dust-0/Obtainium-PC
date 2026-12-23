using System.Formats.Tar;
using System.IO.Compression;
using ObtainiumPC.Services.Download;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 4.5: portable apps can also ship as .tar.gz. The tar path goes through the same staging,
/// zip-slip, name and size guards as the zip path, and a single wrapping folder is flattened away.
public class TarGzExtractionTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "obpc-targz-" + Guid.NewGuid().ToString("N"));

    public TarGzExtractionTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private string MakeTarGz(string name, params (string Entry, string Content)[] entries)
    {
        var path = Path.Combine(_tmp, name);
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionMode.Compress);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true);
        foreach (var (entry, content) in entries)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            var tarEntry = new PaxTarEntry(TarEntryType.RegularFile, entry) { DataStream = new MemoryStream(bytes) };
            writer.WriteEntry(tarEntry);
        }
        return path;
    }

    [Fact]
    public void A_tar_gz_extracts_into_the_obtainium_root()
    {
        var archive = MakeTarGz("tool-1.2.3-win-x64.tar.gz",
            ("tool.exe", "binary"), ("docs/readme.txt", "hello"));
        var root = Path.Combine(_tmp, "Obtainium");
        var result = ZipExtractionService.Extract(archive, root);
        Assert.True(File.Exists(Path.Combine(result.Folder, "tool.exe")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(result.Folder, "docs", "readme.txt")));
        Assert.Equal(2, result.FileCount);
        Assert.EndsWith("tool-1.2.3-win-x64", result.Folder);
    }

    [Fact]
    public void A_single_wrapping_folder_is_flattened_like_a_zip()
    {
        var archive = MakeTarGz("wrapped.tgz",
            ("tool-1.2.3/tool.exe", "binary"), ("tool-1.2.3/licenses/LICENSE", "text"));
        var root = Path.Combine(_tmp, "Obtainium");
        var result = ZipExtractionService.Extract(archive, root);
        Assert.True(File.Exists(Path.Combine(result.Folder, "tool.exe")));
        Assert.True(File.Exists(Path.Combine(result.Folder, "licenses", "LICENSE")));
    }

    [Fact]
    public void An_entry_that_climbs_out_of_the_folder_is_refused()
    {
        var archive = MakeTarGz("evil.tar.gz", ("../../escaped.exe", "binary"));
        var root = Path.Combine(_tmp, "Obtainium");
        Assert.Throws<InvalidDataException>(() => ZipExtractionService.Extract(archive, root));
        Assert.False(File.Exists(Path.Combine(_tmp, "escaped.exe")));
    }

    [Fact]
    public void A_windows_unsafe_name_is_refused()
    {
        var archive = MakeTarGz("bad.tar.gz", ("CON", "binary"));
        var root = Path.Combine(_tmp, "Obtainium");
        Assert.Throws<InvalidDataException>(() => ZipExtractionService.Extract(archive, root));
    }

    // SharpCompress 0.50 can read .7z but not write it, so the fixture is a real archive built once
    // with the 7-Zip CLI (tool.exe + docs/readme.txt).
    private static string SevenZipFixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "portable-tool.7z");

    [Fact]
    public void A_7z_archive_extracts_through_the_same_staging_path()
    {
        var root = Path.Combine(_tmp, "Obtainium");
        var result = ZipExtractionService.Extract(SevenZipFixture, root);
        Assert.True(File.Exists(Path.Combine(result.Folder, "tool.exe")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(result.Folder, "docs", "readme.txt")));
        Assert.Equal(2, result.FileCount);
        Assert.EndsWith("portable-tool", result.Folder);
    }

    // The .7z reader feeds the same StagingWriter as the zip and tar.gz paths, so the unsafe-name and
    // zip-slip guards are exercised once (see the tar.gz cases above) and cannot drift per format.

    [Theory]
    [InlineData("tool.tar.gz", true)]
    [InlineData("tool.TGZ", true)]
    [InlineData("tool.zip", true)]
    [InlineData("tool.7z", true)]
    [InlineData("tool.exe", false)]
    public void The_archive_extensions_a_portable_app_can_ship_in(string name, bool expected)
        => Assert.Equal(expected, ObtainiumPC.Sources.AssetFilterService.IsZipArchive(name));
}
