namespace EliteSIP.Audio.Pulse.Tests;

public sealed class PulseUsbAudioRepairTests
{
    [Theory]
    [InlineData("/devices/pci0000:00/usb1/1-13.2/1-13.2:1.0/sound/card2", @"elitesip-rebind-usb-audio@1\x2d13.2:1.0.service")]
    [InlineData("/devices/pci0000:00/sound/card0", null)]
    [InlineData("/devices/usb1/1-13/sound/card2", null)]
    [InlineData("/devices/1-13:1.0.service/sound/card2", null)]
    [InlineData(null, null)]
    public void Only_usb_interface_segments_can_select_the_repair_service(string? path, string? expected)
        => Assert.Equal(expected, PulseUsbAudioRepair.ServiceForDevicePath(path));
}
