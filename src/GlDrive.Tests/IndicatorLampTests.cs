using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

public class IndicatorLampTests
{
    [Theory]
    [InlineData(0, 0, LampState.Off)]   // nothing configured
    [InlineData(0, 3, LampState.Bad)]   // configured, none up
    [InlineData(2, 3, LampState.Warn)]  // partly up
    [InlineData(3, 3, LampState.Ok)]
    [InlineData(4, 3, LampState.Ok)]    // peers can outnumber configured rows
    public void Servers_lamp_follows_connected_over_configured(int connected, int configured, LampState expected) =>
        Assert.Equal(expected, LampStates.FromServers(connected, configured));

    [Theory]
    [InlineData("IRC ○ off", LampState.Off)]
    [InlineData("", LampState.Off)]
    [InlineData(null, LampState.Off)]
    [InlineData("IRC ● sitea", LampState.Ok)]
    [InlineData("IRC ◌ sitea", LampState.Warn)]  // connecting / reconnecting
    [InlineData("IRC ○ sitea", LampState.Bad)]   // configured but disconnected
    [InlineData("IRC ● 2/2", LampState.Ok)]
    [InlineData("IRC ● 1/2", LampState.Warn)]
    [InlineData("IRC ○ 0/2", LampState.Bad)]
    [InlineData("IRC ● 2/2 (3)", LampState.Ok)]  // unread suffix must not read as a ratio
    public void Irc_lamp_reads_the_status_strip_segment(string? segment, LampState expected) =>
        Assert.Equal(expected, LampStates.FromIrc(segment));

    [Theory]
    [InlineData("Problems (0)", LampState.Ok)]
    [InlineData("Problems (3)", LampState.Warn)]
    [InlineData("Problems (12)", LampState.Warn)]
    [InlineData("", LampState.Ok)]
    [InlineData(null, LampState.Ok)]
    public void Health_lamp_reads_the_problems_badge(string? badge, LampState expected) =>
        Assert.Equal(expected, LampStates.FromProblems(badge));

    [Theory]
    [InlineData("MOUNTED", LampState.Ok)]
    [InlineData("CONNECTED", LampState.Ok)]
    [InlineData("PRIMARY", LampState.Ok)]
    [InlineData("PEER", LampState.Ok)]
    [InlineData("OFFLINE", LampState.Bad)]
    [InlineData("DISABLED", LampState.Off)]
    [InlineData("IRC ONLY", LampState.Off)]
    public void Server_row_lamp_follows_the_site_tag(string tag, LampState expected) =>
        Assert.Equal(expected, LampStates.FromSiteTag(tag));

    [Theory]
    [InlineData("Downloading", LampState.Live)]
    [InlineData("Extracting", LampState.Live)]
    [InlineData("Transferring", LampState.Live)]
    [InlineData("Completed", LampState.Ok)]
    [InlineData("Queued", LampState.Warn)]
    [InlineData("Paused", LampState.Warn)]
    [InlineData("Failed", LampState.Bad)]
    [InlineData("Cancelled", LampState.Off)]
    [InlineData("Stopped", LampState.Off)]
    public void Status_words_map_to_lamp_states(string status, LampState expected) =>
        Assert.Equal(expected, LampStates.FromStatus(status));

    [Theory]
    [InlineData(LampState.Ok, LampState.Ok, LampState.Ok, "NOMINAL")]
    [InlineData(LampState.Ok, LampState.Off, LampState.Ok, "NOMINAL")]    // IRC not configured
    [InlineData(LampState.Off, LampState.Ok, LampState.Ok, "NOMINAL")]    // every site is IRC only
    [InlineData(LampState.Warn, LampState.Ok, LampState.Warn, "DEGRADED")]
    [InlineData(LampState.Ok, LampState.Bad, LampState.Warn, "DEGRADED")] // IRC down never outranks FTP
    [InlineData(LampState.Bad, LampState.Ok, LampState.Bad, "ALERT")]
    [InlineData(LampState.Off, LampState.Off, LampState.Off, "STANDBY")]
    public void Overall_status_is_the_worse_of_sites_and_irc(LampState servers, LampState irc, LampState expected, string word)
    {
        Assert.Equal(expected, LampStates.Overall(servers, irc));
        Assert.Equal(word, LampStates.Word(expected));
    }

    [Theory]
    [InlineData("IRC ● 2/3", "2/3")]
    [InlineData("IRC ● sitea", "UP")]
    [InlineData("IRC ◌ sitea", "LINKING")]
    [InlineData("IRC ○ sitea", "DOWN")]
    [InlineData("IRC ○ off", "OFF")]
    public void Irc_tile_shows_a_ratio_or_a_state_word(string segment, string expected) =>
        Assert.Equal(expected, LampStates.IrcValue(segment));

    [Theory]
    [InlineData("Problems (13)", 13)]
    [InlineData("Problems (0)", 0)]
    [InlineData(null, 0)]
    public void Problem_tile_reads_the_badge_count(string? badge, int expected) =>
        Assert.Equal(expected, LampStates.ProblemCount(badge));

    [Fact]
    public void Count_lamp_is_dark_at_zero_and_lit_above()
    {
        Assert.Equal(LampState.Off, LampStates.FromCount(0, LampState.Live));
        Assert.Equal(LampState.Live, LampStates.FromCount(2, LampState.Live));
    }

    [Fact]
    public void Converter_picks_the_mapping_from_its_parameter()
    {
        var converter = new LampStateConverter();
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(LampState.Live, converter.Convert(3, typeof(LampState), "Live", culture));
        Assert.Equal(LampState.Off, converter.Convert(0, typeof(LampState), "Bad", culture));
        Assert.Equal(LampState.Warn, converter.Convert("Problems (1)", typeof(LampState), "problems", culture));
        Assert.Equal(LampState.Bad, converter.Convert(new object?[] { 0, 2 }, typeof(LampState), null, culture));
        Assert.Equal(true, new LiveStatusConverter().Convert("Downloading", typeof(bool), null, culture));
        Assert.Equal(false, new LiveStatusConverter().Convert("Completed", typeof(bool), null, culture));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]   // IRC only
    [InlineData(false, true, false)]
    public void Ftp_is_active_only_for_enabled_servers_with_ftp_on(bool enabled, bool ftp, bool expected) =>
        Assert.Equal(expected, new GlDrive.Config.ServerConfig { Enabled = enabled, FtpEnabled = ftp }.IsFtpActive());

    [Fact]
    public void Servers_keep_ftp_on_unless_told_otherwise() =>
        Assert.True(new GlDrive.Config.ServerConfig().FtpEnabled);

    [Fact]
    public void New_installs_start_in_the_light_theme() =>
        Assert.Equal("Light", new GlDrive.Config.AppConfig().Downloads.Theme);
}
