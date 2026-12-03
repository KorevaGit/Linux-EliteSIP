namespace EliteSIP.Audio.Pulse;

internal static class PulseCaptureProbe
{
    internal static string? Check(string? inputId, string? outputId = null)
    {
        long deadline = Environment.TickCount64 + 4000;
        using var connection = PulseConnection.Connect("EliteSIP microphone check", out string? failure, deadline);
        if (connection is null)
        {
            return failure ?? "звуковой сервер недоступен";
        }

        try
        {
            var snapshot = PulseIntrospection.Snapshot(connection, deadline);
            var input = inputId is null
                ? snapshot.Default(AudioDeviceDirection.Capture)
                : snapshot.Find(inputId, AudioDeviceDirection.Capture);
            if (input is null || !PulseDeviceRules.IsUsableInput(input))
            {
                return "выбранный микрофон недоступен";
            }

            var output = outputId is null ? null : snapshot.Find(outputId, AudioDeviceDirection.Render);
            if (outputId is not null && (output is null || output.PortUnplugged))
            {
                return "выбранное устройство воспроизведения недоступно";
            }

            using var stream = output is null
                ? PulseDuplex.OpenCapture(connection, input, deadline)
                : PulseDuplex.Open(connection, input, output, static samples => samples.Clear(), static _ => { }, deadline);
            var listen = TimeSpan.FromMilliseconds(Math.Clamp(deadline - Environment.TickCount64, 0, 800));
            return ReceivesFrames(stream, listen) ? null : $"микрофон «{input.DisplayName}» не передаёт кадры";
        }
        catch (Exception error) when (error is PulseFailure or InvalidOperationException)
        {
            return error.Message;
        }
    }

    internal static PreparedRoute? PrepareRoute(string inputId, string outputId)
    {
        long deadline = Environment.TickCount64 + 4000;
        var connection = PulseConnection.Connect("EliteSIP headset return", out _, deadline);
        if (connection is null)
        {
            return null;
        }

        PulseDuplex? stream = null;
        bool prepared = false;
        try
        {
            var snapshot = PulseIntrospection.Snapshot(connection, deadline);
            var input = snapshot.Find(inputId, AudioDeviceDirection.Capture);
            var output = snapshot.Find(outputId, AudioDeviceDirection.Render);
            if (input is null || !PulseDeviceRules.IsUsableInput(input) || output is null || output.PortUnplugged)
            {
                return null;
            }

            stream = PulseDuplex.Open(connection, input, output, static samples => samples.Clear(), static _ => { }, deadline);
            var listen = TimeSpan.FromMilliseconds(Math.Clamp(deadline - Environment.TickCount64, 0, 800));
            if (!ReceivesFrames(stream, listen) || !stream.IsDuplexReady)
            {
                return null;
            }

            prepared = true;
            return new PreparedRoute(connection, stream, input, output);
        }
        catch (Exception error) when (error is PulseFailure or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (!prepared)
            {
                stream?.Dispose();
                connection.Dispose();
            }
        }
    }

    internal sealed class PreparedRoute(PulseConnection connection, PulseDuplex stream, PulseDevice input, PulseDevice output) : IDisposable
    {
        private bool _transferred;
        internal (PulseConnection Connection, PulseDuplex Stream, PulseDevice Input, PulseDevice Output) Take()
        {
            _transferred = true;
            return (connection, stream, input, output);
        }

        internal bool IsReady => stream.IsDuplexReady;

        public void Dispose()
        {
            if (!_transferred)
            {
                stream.Dispose();
                connection.Dispose();
            }
        }
    }

    private static bool ReceivesFrames(PulseDuplex stream, TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (stream.CaptureFragments == 0 && limit - clock.Elapsed is { Ticks: > 0 } remaining)
        {
            stream.CaptureReady.WaitOne(remaining);
        }

        return stream.CaptureFragments != 0;
    }
}
