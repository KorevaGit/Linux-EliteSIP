namespace EliteSIP.Audio.Pulse;

/// <summary>Ограничивает пересборку тракта при повторной остановке захвата.</summary>
internal sealed class CaptureRestartThrottle
{
    private const long CooldownMilliseconds = 120_000;
    private readonly object _gate = new();
    private long? _lastAttempt;

    internal bool TryAcquire(long now)
    {
        lock (_gate)
        {
            if (_lastAttempt is long lastAttempt && now - lastAttempt < CooldownMilliseconds)
            {
                return false;
            }

            _lastAttempt = now;
            return true;
        }
    }
}
