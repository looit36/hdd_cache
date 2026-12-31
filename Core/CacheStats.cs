namespace TurboCache.Core;

public readonly record struct SpeedSample(
    double CacheHitMBps,
    double HddMissMBps,
    double WriteMBps);

public sealed class CacheStats
{
    public const int HistoryLength = 60;

    private long _totalReadBytes;
    private long _l1HitBytes;
    private long _stagingHitBytes;
    private long _l2HitBytes;
    private long _hddMissBytes;
    private long _totalWriteBytes;
    private long _l2WrittenBytes;

    private long _readRequests;
    private long _cacheHitRequests;
    private long _cacheMissRequests;
    private long _evictionCount;

    // For 1-second delta speed calculation
    private long _prevCachedBytes;
    private long _prevHddBytes;
    private long _prevWriteBytes;
    private long _lastSampleTick = Environment.TickCount64;

    private readonly object _historyLock = new();
    private readonly SpeedSample[] _history = new SpeedSample[HistoryLength];
    private int _historyCursor;

    public double CurrentCacheSpeedMBps { get; private set; }
    public double CurrentHddSpeedMBps { get; private set; }
    public double CurrentWriteSpeedMBps { get; private set; }
    public double CurrentTotalReadSpeedMBps => CurrentCacheSpeedMBps + CurrentHddSpeedMBps;

    public long TotalReadBytes => Interlocked.Read(ref _totalReadBytes);
    public long L1HitBytes => Interlocked.Read(ref _l1HitBytes);
    public long StagingHitBytes => Interlocked.Read(ref _stagingHitBytes);
    public long L2HitBytes => Interlocked.Read(ref _l2HitBytes);
    public long CachedReadBytes => L1HitBytes + StagingHitBytes + L2HitBytes;
    public long HddMissBytes => Interlocked.Read(ref _hddMissBytes);
    public long TotalWriteBytes => Interlocked.Read(ref _totalWriteBytes);
    public long L2WrittenBytes => Interlocked.Read(ref _l2WrittenBytes);

    public long ReadRequests => Interlocked.Read(ref _readRequests);
    public long CacheHitRequests => Interlocked.Read(ref _cacheHitRequests);
    public long CacheMissRequests => Interlocked.Read(ref _cacheMissRequests);
    public long EvictionCount => Interlocked.Read(ref _evictionCount);

    public double HitRatePercent
    {
        get
        {
            long total = TotalReadBytes;
            if (total <= 0) return 0.0;
            return Math.Clamp((double)CachedReadBytes * 100.0 / total, 0.0, 100.0);
        }
    }

    public void RecordL1Hit(long bytes)
    {
        Interlocked.Add(ref _totalReadBytes, bytes);
        Interlocked.Add(ref _l1HitBytes, bytes);
        Interlocked.Increment(ref _readRequests);
        Interlocked.Increment(ref _cacheHitRequests);
    }

    public void RecordStagingHit(long bytes)
    {
        Interlocked.Add(ref _totalReadBytes, bytes);
        Interlocked.Add(ref _stagingHitBytes, bytes);
        Interlocked.Increment(ref _readRequests);
        Interlocked.Increment(ref _cacheHitRequests);
    }

    public void RecordL2Hit(long bytes)
    {
        Interlocked.Add(ref _totalReadBytes, bytes);
        Interlocked.Add(ref _l2HitBytes, bytes);
        Interlocked.Increment(ref _readRequests);
        Interlocked.Increment(ref _cacheHitRequests);
    }

    public void RecordHddMiss(long bytes)
    {
        Interlocked.Add(ref _totalReadBytes, bytes);
        Interlocked.Add(ref _hddMissBytes, bytes);
        Interlocked.Increment(ref _readRequests);
        Interlocked.Increment(ref _cacheMissRequests);
    }

    public void RecordBypassRead(long bytes)
    {
        Interlocked.Add(ref _totalReadBytes, bytes);
        Interlocked.Add(ref _hddMissBytes, bytes);
        Interlocked.Increment(ref _readRequests);
    }

    public void RecordWrite(long bytes)
    {
        Interlocked.Add(ref _totalWriteBytes, bytes);
    }

    public void RecordL2Write(long bytes)
    {
        Interlocked.Add(ref _l2WrittenBytes, bytes);
    }

    public void RecordEviction()
    {
        Interlocked.Increment(ref _evictionCount);
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _totalReadBytes, 0);
        Interlocked.Exchange(ref _l1HitBytes, 0);
        Interlocked.Exchange(ref _stagingHitBytes, 0);
        Interlocked.Exchange(ref _l2HitBytes, 0);
        Interlocked.Exchange(ref _hddMissBytes, 0);
        Interlocked.Exchange(ref _totalWriteBytes, 0);
        Interlocked.Exchange(ref _l2WrittenBytes, 0);
        Interlocked.Exchange(ref _readRequests, 0);
        Interlocked.Exchange(ref _cacheHitRequests, 0);
        Interlocked.Exchange(ref _cacheMissRequests, 0);
        Interlocked.Exchange(ref _evictionCount, 0);

        lock (_historyLock)
        {
            _prevCachedBytes = 0;
            _prevHddBytes = 0;
            _prevWriteBytes = 0;
            _lastSampleTick = Environment.TickCount64;
            Array.Clear(_history);
            _historyCursor = 0;
            CurrentCacheSpeedMBps = 0;
            CurrentHddSpeedMBps = 0;
            CurrentWriteSpeedMBps = 0;
        }
    }

    public void SampleBandwidth()
    {
        long now = Environment.TickCount64;
        lock (_historyLock)
        {
            double elapsedSec = Math.Max(0.2, (now - _lastSampleTick) / 1000.0);
            _lastSampleTick = now;

            long cached = CachedReadBytes;
            long hdd = HddMissBytes;
            long written = TotalWriteBytes;

            double dCached = Math.Max(0, cached - _prevCachedBytes) / (1024.0 * 1024.0) / elapsedSec;
            double dHdd = Math.Max(0, hdd - _prevHddBytes) / (1024.0 * 1024.0) / elapsedSec;
            double dWrite = Math.Max(0, written - _prevWriteBytes) / (1024.0 * 1024.0) / elapsedSec;

            _prevCachedBytes = cached;
            _prevHddBytes = hdd;
            _prevWriteBytes = written;

            CurrentCacheSpeedMBps = dCached;
            CurrentHddSpeedMBps = dHdd;
            CurrentWriteSpeedMBps = dWrite;

            _history[_historyCursor] = new SpeedSample(dCached, dHdd, dWrite);
            _historyCursor = (_historyCursor + 1) % HistoryLength;
        }
    }

    public SpeedSample[] GetHistorySnapshot()
    {
        lock (_historyLock)
        {
            var copy = new SpeedSample[HistoryLength];
            for (int i = 0; i < HistoryLength; i++)
            {
                copy[i] = _history[(_historyCursor + i) % HistoryLength];
            }
            return copy;
        }
    }
}
