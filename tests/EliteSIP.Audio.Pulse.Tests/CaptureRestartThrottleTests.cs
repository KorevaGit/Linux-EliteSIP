namespace EliteSIP.Audio.Pulse.Tests;

public sealed class CaptureRestartThrottleTests
{
    [Fact]
    public void Repeated_stall_cannot_restart_a_rebuilt_stream_during_cooldown()
    {
        var throttle = new CaptureRestartThrottle();

        Assert.True(throttle.TryAcquire(0));
        Assert.False(throttle.TryAcquire(5_000));
        Assert.False(throttle.TryAcquire(119_999));
        Assert.True(throttle.TryAcquire(120_000));
        Assert.False(throttle.TryAcquire(120_001));
    }
}
