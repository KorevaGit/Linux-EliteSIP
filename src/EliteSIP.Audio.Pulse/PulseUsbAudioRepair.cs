using System.Diagnostics;
using System.Text.RegularExpressions;

namespace EliteSIP.Audio.Pulse;

internal static partial class PulseUsbAudioRepair
{
    [GeneratedRegex(@"^[0-9]+-[0-9]+(?:\.[0-9]+)*:[0-9]+\.[0-9]+$")]
    private static partial Regex UsbInterface();

    internal static string? ServiceForDevicePath(string? path)
    {
        if (path is null)
        {
            return null;
        }

        foreach (string segment in path.Split('/').Reverse())
        {
            if (UsbInterface().IsMatch(segment))
            {
                return $"elitesip-rebind-usb-audio@{segment.Replace("-", @"\x2d", StringComparison.Ordinal)}.service";
            }
        }

        return null;
    }

    internal static void Request(string? inputId, Action<string> log)
    {
        var snapshot = PulseDeviceCatalog.Snapshot();
        var input = inputId is null
            ? snapshot.Default(AudioDeviceDirection.Capture)
            : snapshot.Find(inputId, AudioDeviceDirection.Capture);
        if (input is not { Transport: AudioTransport.Usb } || ServiceForDevicePath(input.Property("sysfs.path")) is not { } service)
        {
            return;
        }

        var start = new ProcessStartInfo("/usr/bin/systemctl")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--no-ask-password");
        start.ArgumentList.Add("--no-block");
        start.ArgumentList.Add("start");
        start.ArgumentList.Add(service);
        using var request = Process.Start(start);
        if (request is not null && request.WaitForExit(2000))
        {
            log(request.ExitCode == 0 ? "запрошен перезапуск интерфейса USB-аудио"
                : $"перезапуск USB-аудио недоступен: {request.StandardError.ReadToEnd().Trim()}");
        }
    }
}
