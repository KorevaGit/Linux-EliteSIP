namespace EliteSIP.Platform.Linux.Tests;

public sealed class WindowClickEvidenceTests
{
    private static readonly PointerPress Mouse = new(8, "mouse", false);

    [Fact]
    public void LongHoldIsCorrelatedByBothEventsAndConsumedOnce()
    {
        var evidence = new WindowClickEvidence();
        evidence.Down(1000, Mouse);
        evidence.Up(6000, Mouse.SourceId);
        var gesture = new MouseGesture(1000, 6000);
        Assert.Equal(Mouse, evidence.Take(gesture));
        Assert.Null(evidence.Take(gesture));
    }

    /// <summary>
    /// 1.0.12 сверяла ещё и пиксель нажатия. У настоящей мыши координаты
    /// дробные, округление у X-сервера и Avalonia разное — живые нажатия
    /// отклонялись. Щелчок опознаётся серверным временем обоих событий.
    /// </summary>
    [Fact]
    public void RealMouseClickIsRecognisedByServerTimesAlone()
    {
        var evidence = new WindowClickEvidence();
        evidence.Down(605048, Mouse);
        evidence.Up(605111, Mouse.SourceId);
        Assert.Equal(Mouse, evidence.Take(new MouseGesture(605048, 605111)));
    }

    [Theory]
    [InlineData(1001, 2000, 8)]
    [InlineData(1000, 2010, 8)]
    [InlineData(1000, 2000, 4)]
    public void DifferentGestureOrDeviceDoesNotAuthorizeAnswer(int down, int up, int id)
    {
        var evidence = new WindowClickEvidence();
        evidence.Down(1000, Mouse);
        evidence.Up(2000, id);
        Assert.Null(evidence.Take(new MouseGesture((uint)down, (uint)up)));
    }
}
