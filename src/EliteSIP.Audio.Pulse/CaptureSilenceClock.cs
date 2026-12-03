namespace EliteSIP.Audio.Pulse;

/// <summary>Поддерживает такт RTP, когда поток захвата перестаёт отдавать отсчёты.</summary>
internal sealed class CaptureSilenceClock(int sampleRate, int packetMilliseconds, long startedAt)
{
    private const int CaptureGraceMilliseconds = 200;
    private ReceiveOnlyClock _packetClock = new(sampleRate, packetMilliseconds);
    private long _lastCapture = startedAt;
    private bool _sendingSilence;

    internal int Advance(long now, bool captured, int renderedSamples)
    {
        if (captured)
        {
            _lastCapture = now;
            if (_sendingSilence)
            {
                _packetClock = new ReceiveOnlyClock(sampleRate, packetMilliseconds);
                _sendingSilence = false;
            }

            return 0;
        }

        if (now - _lastCapture < CaptureGraceMilliseconds)
        {
            return 0;
        }

        _sendingSilence = true;
        return _packetClock.Advance(renderedSamples);
    }
}
