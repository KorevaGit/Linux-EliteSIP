using EliteSIP.App.Shell;

namespace EliteSIP.App.Tests;

public sealed class AudioRecoveryBusyTests
{
    [Theory]
    [InlineData(false, 1000, 1000, false)]
    [InlineData(true, null, 1000, false)]
    [InlineData(true, 1000, 1000, true)]
    [InlineData(true, 1000, 12999, true)]
    [InlineData(true, 1000, 13000, false)]
    public void Busy_only_during_the_first_twelve_seconds(bool enabled, int? start, int now, bool expected)
        => Assert.Equal(expected, PhoneService.ShouldRejectDuringAudioRecovery(enabled, start, now));
}
