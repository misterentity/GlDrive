using GlDrive.Irc;
using Xunit;

namespace GlDrive.Tests;

public class IrcConnectTimeoutsTests
{
    [Fact]
    public void Reports_first_timeout_hourly_progress_and_each_new_outage()
    {
        var timeouts = new IrcConnectTimeouts();
        var start = DateTime.UtcNow;
        Assert.True(timeouts.Record(start));
        Assert.False(timeouts.Record(start.AddMinutes(59)));
        Assert.True(timeouts.Record(start.AddHours(1)));
        Assert.False(timeouts.Record(start.AddMinutes(61)));
        Assert.Equal(4, timeouts.Count);
        Assert.Equal(start, timeouts.FirstUtc);
        timeouts.Reset();
        Assert.Equal(0, timeouts.Count);
        Assert.True(timeouts.Record(start.AddMinutes(62)));
        Assert.Equal(start.AddMinutes(62), timeouts.FirstUtc);
    }
}
