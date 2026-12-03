namespace EliteSIP.Audio.Pulse.Tests;

public sealed class CaptureSilenceClockTests
{
    [Fact]
    public void Sends_silence_only_after_capture_stops_and_resets_on_return()
    {
        var clock = new CaptureSilenceClock(48_000, 20, startedAt: 0);

        Assert.Equal(0, clock.Advance(199, captured: false, renderedSamples: 960));
        Assert.Equal(0, clock.Advance(200, captured: false, renderedSamples: 480));
        Assert.Equal(1, clock.Advance(210, captured: false, renderedSamples: 480));
        Assert.Equal(0, clock.Advance(220, captured: false, renderedSamples: 480));
        Assert.Equal(0, clock.Advance(230, captured: true, renderedSamples: 960));
        Assert.Equal(0, clock.Advance(429, captured: false, renderedSamples: 960));
        Assert.Equal(0, clock.Advance(430, captured: false, renderedSamples: 480));
        Assert.Equal(1, clock.Advance(440, captured: false, renderedSamples: 480));
    }
}
