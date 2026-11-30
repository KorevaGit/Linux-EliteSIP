namespace EliteSIP.Platform.Linux.Tests;

public sealed class WindowClickEvidenceTests
{
    private static readonly MouseEdge Down = new(1000, 101, 202);
    private static readonly PointerPress Mouse = new(8, "mouse", false);

    [Fact]
    public void LongHoldIsCorrelatedByBothEventsAndConsumedOnce()
    {
        var evidence = new WindowClickEvidence();
        evidence.Down(Down, Mouse);
        evidence.Up(6000, Mouse.SourceId);
        var gesture = new MouseGesture(Down, 6000);
        Assert.Equal(Mouse, evidence.Take(gesture));
        Assert.Null(evidence.Take(gesture));
    }

    [Theory]
    [InlineData(1001, 101, 202, 2000, 8)]
    [InlineData(1000, 150, 202, 2000, 8)]
    [InlineData(1000, 101, 202, 2010, 8)]
    [InlineData(1000, 101, 202, 2000, 4)]
    public void DifferentGestureOrDeviceDoesNotAuthorizeAnswer(int time, int x, int y, int up, int id)
    {
        var evidence = new WindowClickEvidence();
        evidence.Down(Down, Mouse);
        evidence.Up(2000, id);
        Assert.Null(evidence.Take(new MouseGesture(new MouseEdge((uint)time, x, y), (uint)up)));
    }
}
