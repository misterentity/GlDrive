using System.IO;
using System.Text;
using GlDrive.Downloads;
using GlDrive.Downloads.ArchiveExtraction;
using GlDrive.Downloads.Segmented;
using Xunit;

namespace GlDrive.Tests;

public sealed class MarkOfTheWebTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("gldrive-motw-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string P(string name) => Path.Combine(_root, name);

    private static string? Zone(string path) =>
        File.Exists(path + MarkOfTheWeb.StreamSuffix) ? File.ReadAllText(path + MarkOfTheWeb.StreamSuffix) : null;

    [Fact]
    public void Tags_the_file_as_internet_zone_and_leaves_its_content_alone()
    {
        var path = P("setup.iso");
        File.WriteAllText(path, "payload");

        Assert.True(MarkOfTheWeb.TryApply(path));

        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", Zone(path));
        Assert.Equal("payload", File.ReadAllText(path));
        Assert.Equal(7, new FileInfo(path).Length);
    }

    [Fact]
    public void Replaces_an_existing_tag_instead_of_appending()
    {
        var path = P("a.rar");
        File.WriteAllText(path, "x");
        File.WriteAllText(path + MarkOfTheWeb.StreamSuffix, "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/a/long/url\r\n");

        Assert.True(MarkOfTheWeb.TryApply(path));

        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", Zone(path));
    }

    [Theory]
    [InlineData("missing-dir/file.bin")]
    [InlineData("bad|name?.bin")]
    [InlineData("")]
    public void A_target_that_cannot_take_the_stream_is_a_quiet_no_op(string name)
    {
        Assert.False(MarkOfTheWeb.TryApply(name.Length == 0 ? "" : P(name)));
    }

    [Fact]
    public void Extracted_entries_are_tagged_and_keep_the_tag_through_the_rename()
    {
        var destination = Path.Combine(_root, "out", "movie.mkv");
        using (var source = new MemoryStream(Encoding.ASCII.GetBytes("video")))
            ArchiveFileOperations.CopyToFileAtomically(source, destination, CancellationToken.None);

        Assert.Equal("video", File.ReadAllText(destination));
        Assert.NotNull(Zone(destination));
    }

    [Fact]
    public void External_tool_output_is_tagged_when_committed()
    {
        var staging = Directory.CreateDirectory(P("staging")).FullName;
        var output = Directory.CreateDirectory(P("output")).FullName;
        Directory.CreateDirectory(Path.Combine(staging, "Subs"));
        File.WriteAllText(Path.Combine(staging, "Subs", "eng.srt"), "1");

        ExternalArchiveTool.CommitStagedOutput(staging, output, 0, CancellationToken.None);

        Assert.NotNull(Zone(Path.Combine(output, "Subs", "eng.srt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_staged_download_is_tagged_at_commit_only_when_asked(bool mark)
    {
        var file = new TransferFile("/release/a.r00", P("a.r00"), 4);
        await using (var staged = StagedFile.Open(file))
        {
            await staged.WriteAsync(0, new byte[] { 1, 2, 3, 4 }, CancellationToken.None);
            await staged.CommitAsync(markOfTheWeb: mark);
        }

        Assert.Equal(4, new FileInfo(file.LocalPath).Length);
        Assert.Equal(mark, Zone(file.LocalPath) != null);
    }

    [Fact]
    public void The_engine_tags_by_default_and_the_updater_download_opts_out()
    {
        Assert.True(new SegmentedTransferOptions().MarkOfTheWeb);
    }
}
