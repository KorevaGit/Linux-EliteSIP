using EliteSIP.PanelLink;

namespace EliteSIP.PanelLink.Tests;

public sealed class SleepPolicyTests
{
    [Theory]
    [InlineData(21, false)]
    [InlineData(22, true)]
    [InlineData(0, true)]
    [InlineData(6, false)]
    public void Overnight_work_hours_cover_midnight(int hour, bool expected)
    {
        var policy = new SleepPolicy("work_hours", new TimeOnly(22, 0), new TimeOnly(6, 0));
        Assert.Equal(expected, policy.ShouldHold(false, false, new TimeOnly(hour, 0)));
    }
}
