using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace TurboCache.Core;

public readonly record struct ChunkKey(ulong FileId, uint Generation, uint ChunkIndex);

public sealed class FileMeta
{
    public ulong FileId { get; }
    public string RelativePath { get; set; }
    private uint _generation;
    private long _lastKnownSize;
    private long _lastKnownWriteTicks;

    public uint Generation => Volatile.Read(ref _generation);
    public long LastKnownSize => Interlocked.Read(ref _lastKnownSize);
    public long LastKnownWriteTicks => Interlocked.Read(ref _lastKnownWriteTicks);

    public FileMeta(ulong fileId, string relativePath, uint generation, long size, long writeTicks)
    {
        FileId = fileId;
        RelativePath = relativePath;
        _generation = generation;
        _lastKnownSize = size;
        _lastKnownWriteTicks = writeTicks;
    }

    public uint BumpGeneration(long newSize, long newWriteTicks)
    {
        Interlocked.Exchange(ref _lastKnownSize, newSize);
        Interlocked.Exchange(ref _lastKnownWriteTicks, newWriteTicks);
        return Interlocked.Increment(ref _generation);
    }

    public void UpdateMetadata(long newSize, long newWriteTicks)
    {
        Interlocked.Exchange(ref _lastKnownSize, newSize);
        Interlocked.Exchange(ref _lastKnownWriteTicks, newWriteTicks);
    }
}

internal sealed class RefCountedBuffer
{
    private byte[]? _buffer;
    private int _refCount;
    public int ValidLength { get; }

    public RefCountedBuffer(byte[] buffer, int validLength)
    {
        _buffer = buffer;
        ValidLength = validLength;
        _refCount = 1;
    }

    public bool TryAddRef()
    {
        while (true)
        {
            int current = Volatile.Read(ref _refCount);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                return true;
        }
    }

    public ReadOnlySpan<byte> Span => (_buffer ?? Array.Empty<byte>()).AsSpan(0, ValidLength);

    public void Release()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            var buf = Interlocked.Exchange(ref _buffer, null);
            if (buf != null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }
}

public sealed class ChunkCacheEngine : IDisposable
{
    private const uint IndexMagic = 0x54434958; // "TCIX"
    private const int IndexVersion = 1;
    private const int LockStripeCount = 256;
    private const int MaxStagingChunks = 64; // ~32 MB max staging buffer for 512 KB chunks

    private struct L2SlotMeta
    {
        public ChunkKey Key;
        public int ValidLength;
        public byte Referenced;
        public byte Occupied;
    }

    private sealed class L1Entry
    {
        public readonly ChunkKey Key;
        public readonly byte[] Data;
        public readonly int ValidLength;
        public volatile byte Referenced;

        public L1Entry(ChunkKey key, byte[] data, int validLength)
        {
            Key = key;
            Data = data;
            ValidLength = validLength;
            Referenced = 1;
        }
    }

    private readonly CacheTaskConfig _config;
    private readonly int _chunkSize;
    private readonly long _minCacheFileSize;
    private readonly int _l2MaxSlots;
    private readonly int _l1MaxSlots;

    private readonly string _l2DataPath;
    private readonly string _l2IndexPath;
    private SafeFileHandle _l2Handle;
    private readonly object _l2FileSwapLock = new();

    // File tracking (path -> FileMeta) for zero-collision FileId & O(1) generation invalidation
    private readonly ConcurrentDictionary<string, FileMeta> _filesByPath = new(StringComparer.OrdinalIgnoreCase);
    private long _nextFileId = 1;

    // L2 NVMe index & striped reader/writer locks
    private readonly ConcurrentDictionary<ChunkKey, int> _l2Map = new();
    private readonly L2SlotMeta[] _l2Slots;
    private readonly ReaderWriterLockSlim[] _slotLocks;
    private readonly object _l2AllocLock = new();
    private int _l2AllocatedSlots;
    private int _l2ClockHand;
    private int _l2OccupiedCount;

    // Optional L1 RAM cache (CLOCK-LRU)
    private readonly ConcurrentDictionary<ChunkKey, L1Entry> _l1Map = new();
    private readonly L1Entry?[] _l1Ring;
    private readonly object _l1AllocLock = new();
    private int _l1ClockHand;
    private int _l1OccupiedCount;

    // In-flight staging map & async NVMe writer channel
    private readonly ConcurrentDictionary<ChunkKey, RefCountedBuffer> _stagingMap = new();
    private readonly Channel<ChunkKey> _l2WriteChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _writerTasks;
    private readonly Task _indexSaverTask;

    private volatile bool _isPaused;
    private volatile bool _indexDirty;
    private int _disposed;

    public CacheStats Stats { get; } = new();
    public CacheTaskConfig Config => _config;
    public int ChunkSize => _chunkSize;
    public int L2MaxSlots => _l2MaxSlots;
    public int L2UsedSlots => Volatile.Read(ref _l2OccupiedCount);
    public long L2UsedBytes => (long)L2UsedSlots * _chunkSize;
    public long L2CapacityBytes => (long)_l2MaxSlots * _chunkSize;
    public int L1MaxSlots => _l1MaxSlots;
    public int L1UsedSlots => Volatile.Read(ref _l1OccupiedCount);
    public long L1UsedBytes => (long)L1UsedSlots * _chunkSize;
    public long L1CapacityBytes => (long)_l1MaxSlots * _chunkSize;

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public ChunkCacheEngine(CacheTaskConfig config)
    {
        _config = config.Clone();
        _chunkSize = _config.ChunkSizeBytes;
        _minCacheFileSize = _config.MinCacheFileSizeBytes;

        _l2MaxSlots = (int)Math.Clamp(_config.L2CapacityBytes / _chunkSize, 64, 2_000_000);
        _l1MaxSlots = _config.L1CapacityBytes > 0
            ? (int)Math.Clamp(_config.L1CapacityBytes / _chunkSize, 1, 200_000)
            : 0;

        Directory.CreateDirectory(_config.L2CacheDirectory);
        _l2DataPath = Path.Combine(_config.L2CacheDirectory, "nvme_cache.dat");
        _l2IndexPath = Path.Combine(_config.L2CacheDirectory, "nvme_cache.idx");

        _l2Slots = new L2SlotMeta[_l2MaxSlots];
        _slotLocks = new ReaderWriterLockSlim[LockStripeCount];
        for (int i = 0; i < LockStripeCount; i++)
            _slotLocks[i] = new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion);

        _l1Ring = _l1MaxSlots > 0 ? new L1Entry?[_l1MaxSlots] : Array.Empty<L1Entry?>();

        _l2Handle = OpenL2DataHandle(_l2DataPath);
        TryLoadPersistentIndex();

        _l2WriteChannel = Channel.CreateBounded<ChunkKey>(new BoundedChannelOptions(MaxStagingChunks)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });

        // 2 async NVMe writer threads keep queue drained without ever blocking game reads
        _writerTasks =
        [
            Task.Run(() => L2WriterLoopAsync(_cts.Token)),
            Task.Run(() => L2WriterLoopAsync(_cts.Token))
        ];

        _indexSaverTask = Task.Run(() => PeriodicIndexSaveLoopAsync(_cts.Token));
    }

    private static SafeFileHandle OpenL2DataHandle(string path)
    {
        return File.OpenHandle(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.RandomAccess);
    }

    public FileMeta RegisterOrValidateFile(string relativePath, long fileSize, long lastWriteTicks)
    {
        string norm = NormalizeRelPath(relativePath);
        if (_filesByPath.TryGetValue(norm, out var existing))
        {
            if (existing.LastKnownSize != fileSize || existing.LastKnownWriteTicks != lastWriteTicks)
            {
                existing.BumpGeneration(fileSize, lastWriteTicks);
                _indexDirty = true;
            }
            return existing;
        }

        ulong newId = (ulong)Interlocked.Increment(ref _nextFileId);
        var created = new FileMeta(newId, norm, 1, fileSize, lastWriteTicks);
        var actual = _filesByPath.GetOrAdd(norm, created);
        if (ReferenceEquals(actual, created))
        {
            _indexDirty = true;
        }
        else if (actual.LastKnownSize != fileSize || actual.LastKnownWriteTicks != lastWriteTicks)
        {
            actual.BumpGeneration(fileSize, lastWriteTicks);
            _indexDirty = true;
        }
        return actual;
    }

    public void InvalidateFile(string relativePath)
    {
        string norm = NormalizeRelPath(relativePath);
        if (_filesByPath.TryGetValue(norm, out var meta))
        {
            meta.BumpGeneration(0, 0);
            _indexDirty = true;
        }
    }

    public void RenameFile(string oldRelativePath, string newRelativePath)
    {
        string oldNorm = NormalizeRelPath(oldRelativePath);
        string newNorm = NormalizeRelPath(newRelativePath);

        if (_filesByPath.TryRemove(oldNorm, out var oldMeta))
        {
            oldMeta.BumpGeneration(0, 0);
            _indexDirty = true;
        }
        if (_filesByPath.TryGetValue(newNorm, out var targetMeta))
        {
            targetMeta.BumpGeneration(0, 0);
            _indexDirty = true;
        }
    }

    public void InvalidateRange(FileMeta? meta, long offset, int length, long newFileSize, long newWriteTicks)
    {
        if (meta == null) return;

        meta.UpdateMetadata(newFileSize, newWriteTicks);
        if (length <= 0) return;

        uint gen = meta.Generation;
        uint firstChunk = (uint)(offset / _chunkSize);
        uint lastChunk = (uint)((offset + length - 1) / _chunkSize);

        for (uint c = firstChunk; c <= lastChunk; c++)
        {
            var key = new ChunkKey(meta.FileId, gen, c);

            if (_stagingMap.TryRemove(key, out var staged))
                staged.Release();

            _l1Map.TryRemove(key, out _);

            if (_l2Map.TryRemove(key, out int slot))
            {
                var rw = _slotLocks[slot & (LockStripeCount - 1)];
                rw.EnterWriteLock();
                try
                {
                    if (_l2Slots[slot].Occupied != 0 && _l2Slots[slot].Key == key)
                    {
                        _l2Slots[slot].Occupied = 0;
                        _l2Slots[slot].ValidLength = 0;
                        Interlocked.Decrement(ref _l2OccupiedCount);
                        _indexDirty = true;
                    }
                }
                finally
                {
                    rw.ExitWriteLock();
                }
            }
        }
    }

    /// <summary>
    /// Reads up to destination.Length bytes starting at offset into destination (which may point directly to WinFsp buffer).
    /// Returns number of bytes transferred.
    /// </summary>
    public int ReadCached(
        FileMeta? fileMeta,
        SafeFileHandle sourceHandle,
        long fileSize,
        long offset,
        Span<byte> destination)
    {
        if (offset >= fileSize || destination.IsEmpty)
            return 0;

        int maxToRead = (int)Math.Min(destination.Length, fileSize - offset);
        if (maxToRead <= 0)
            return 0;

        // Bypass cache when paused, file too small, or metadata missing
        if (_isPaused || fileMeta == null || fileSize < _minCacheFileSize)
        {
            int directRead = RandomAccess.Read(sourceHandle, destination[..maxToRead], offset);
            if (directRead > 0)
                Stats.RecordBypassRead(directRead);
            return directRead;
        }

        uint gen = fileMeta.Generation;
        ulong fileId = fileMeta.FileId;

        int totalCopied = 0;
        while (totalCopied < maxToRead)
        {
            long curOffset = offset + totalCopied;
            uint chunkIndex = (uint)(curOffset / _chunkSize);
            int inChunkOffset = (int)(curOffset - (long)chunkIndex * _chunkSize);
            int copyLen = Math.Min(maxToRead - totalCopied, _chunkSize - inChunkOffset);

            var key = new ChunkKey(fileId, gen, chunkIndex);
            var targetSlice = destination.Slice(totalCopied, copyLen);

            // 1) Try L1 RAM Cache (if enabled)
            if (_l1MaxSlots > 0 && TryReadFromL1(key, inChunkOffset, targetSlice, out int l1Bytes))
            {
                Stats.RecordL1Hit(l1Bytes);
                totalCopied += l1Bytes;
                if (l1Bytes < copyLen) break;
                continue;
            }

            // 2) Try Staging Buffer (chunks recently read from HDD awaiting NVMe flush)
            if (TryReadFromStaging(key, inChunkOffset, targetSlice, out int stagingBytes))
            {
                Stats.RecordStagingHit(stagingBytes);
                totalCopied += stagingBytes;
                if (stagingBytes < copyLen) break;
                continue;
            }

            // 3) Try L2 NVMe Cache (direct zero-copy slice read into WinFsp buffer!)
            if (TryReadFromL2(key, inChunkOffset, targetSlice, out int l2Bytes))
            {
                Stats.RecordL2Hit(l2Bytes);
                totalCopied += l2Bytes;
                if (l2Bytes < copyLen) break;
                continue;
            }

            // 4) Cache Miss -> Read full aligned chunk from source HDD, serve game immediately, async-write to NVMe
            long chunkStart = (long)chunkIndex * _chunkSize;
            int expectedChunkBytes = (int)Math.Min(_chunkSize, fileSize - chunkStart);
            if (expectedChunkBytes <= 0) break;

            byte[]? rented = ArrayPool<byte>.Shared.Rent(_chunkSize);
            int hddRead = 0;
            try
            {
                hddRead = ReadFullChunk(sourceHandle, rented.AsSpan(0, expectedChunkBytes), chunkStart);
                if (hddRead <= inChunkOffset)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = null;
                    break;
                }

                int available = Math.Min(copyLen, hddRead - inChunkOffset);
                rented.AsSpan(inChunkOffset, available).CopyTo(targetSlice);
                Stats.RecordHddMiss(available);
                totalCopied += available;

                // Promote to L1 RAM if enabled
                if (_l1MaxSlots > 0)
                {
                    InsertIntoL1(key, rented.AsSpan(0, hddRead));
                }

                // Queue async write to L2 NVMe (EnqueueForL2 takes ownership of 'rented')
                EnqueueForL2(key, rented, hddRead);
                rented = null;

                if (available < copyLen) break;
            }
            catch
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }

        return totalCopied;
    }

    private static int ReadFullChunk(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = RandomAccess.Read(handle, buffer[total..], offset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private bool TryReadFromL1(ChunkKey key, int inChunkOffset, Span<byte> target, out int copied)
    {
        if (_l1Map.TryGetValue(key, out var entry))
        {
            if (inChunkOffset < entry.ValidLength)
            {
                int n = Math.Min(target.Length, entry.ValidLength - inChunkOffset);
                entry.Data.AsSpan(inChunkOffset, n).CopyTo(target);
                entry.Referenced = 1;
                copied = n;
                return true;
            }
        }
        copied = 0;
        return false;
    }

    private bool TryReadFromStaging(ChunkKey key, int inChunkOffset, Span<byte> target, out int copied)
    {
        if (_stagingMap.TryGetValue(key, out var buf) && buf.TryAddRef())
        {
            try
            {
                if (inChunkOffset < buf.ValidLength)
                {
                    int n = Math.Min(target.Length, buf.ValidLength - inChunkOffset);
                    buf.Span.Slice(inChunkOffset, n).CopyTo(target);
                    copied = n;
                    return true;
                }
            }
            finally
            {
                buf.Release();
            }
        }
        copied = 0;
        return false;
    }

    private bool TryReadFromL2(ChunkKey key, int inChunkOffset, Span<byte> target, out int copied)
    {
        if (!_l2Map.TryGetValue(key, out int slot))
        {
            copied = 0;
            return false;
        }

        var rw = _slotLocks[slot & (LockStripeCount - 1)];
        rw.EnterReadLock();
        try
        {
            ref var meta = ref _l2Slots[slot];
            if (meta.Occupied == 0 || meta.Key != key || inChunkOffset >= meta.ValidLength)
            {
                copied = 0;
                return false;
            }

            int n = Math.Min(target.Length, meta.ValidLength - inChunkOffset);
            long l2Offset = (long)slot * _chunkSize + inChunkOffset;

            int totalRead = 0;
            var handle = _l2Handle;
            while (totalRead < n)
            {
                int r = RandomAccess.Read(handle, target.Slice(totalRead, n - totalRead), l2Offset + totalRead);
                if (r <= 0) break;
                totalRead += r;
            }

            if (totalRead <= 0)
            {
                copied = 0;
                return false;
            }

            meta.Referenced = 1;
            copied = totalRead;

            // Optional promotion to L1 RAM is skipped for partial slices to avoid extra NVMe read amplification
            return true;
        }
        catch
        {
            copied = 0;
            return false;
        }
        finally
        {
            rw.ExitReadLock();
        }
    }

    private void InsertIntoL1(ChunkKey key, ReadOnlySpan<byte> data)
    {
        if (_l1MaxSlots <= 0 || _l1Map.ContainsKey(key))
            return;

        byte[] copy = new byte[data.Length];
        data.CopyTo(copy);
        var entry = new L1Entry(key, copy, data.Length);

        lock (_l1AllocLock)
        {
            if (_l1Map.ContainsKey(key)) return;

            while (true)
            {
                int hand = _l1ClockHand;
                _l1ClockHand = (_l1ClockHand + 1) % _l1MaxSlots;

                var existing = _l1Ring[hand];
                if (existing == null)
                {
                    _l1Ring[hand] = entry;
                    _l1Map[key] = entry;
                    Interlocked.Increment(ref _l1OccupiedCount);
                    return;
                }

                if (existing.Referenced != 0)
                {
                    existing.Referenced = 0;
                    continue;
                }

                _l1Map.TryRemove(existing.Key, out _);
                _l1Ring[hand] = entry;
                _l1Map[key] = entry;
                return;
            }
        }
    }

    private void EnqueueForL2(ChunkKey key, byte[] rentedBuffer, int validLength)
    {
        if (_stagingMap.Count >= MaxStagingChunks)
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
            return;
        }

        var rc = new RefCountedBuffer(rentedBuffer, validLength);
        if (!_stagingMap.TryAdd(key, rc))
        {
            // Another thread already staged this exact chunk
            rc.Release();
            return;
        }

        if (!_l2WriteChannel.Writer.TryWrite(key))
        {
            if (_stagingMap.TryRemove(key, out var removed))
            {
                removed.Release();
            }
        }
    }

    private async Task L2WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var key in _l2WriteChannel.Reader.ReadAllAsync(ct))
            {
                if (!_stagingMap.TryGetValue(key, out var buf))
                    continue;

                if (!buf.TryAddRef())
                {
                    if (_stagingMap.TryRemove(key, out var dead)) dead.Release();
                    continue;
                }

                try
                {
                    if (!_isPaused && !_l2Map.ContainsKey(key))
                    {
                        WriteChunkToL2(key, buf.Span);
                    }
                }
                catch
                {
                    // Never crash background writer on transient NVMe I/O issue
                }
                finally
                {
                    buf.Release();
                    if (_stagingMap.TryRemove(key, out var done))
                        done.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
    }

    private void WriteChunkToL2(ChunkKey key, ReadOnlySpan<byte> data)
    {
        int targetSlot = AllocateOrEvictL2Slot(out bool wasEviction);
        if (targetSlot < 0) return;

        var rw = _slotLocks[targetSlot & (LockStripeCount - 1)];
        rw.EnterWriteLock();
        try
        {
            ref var meta = ref _l2Slots[targetSlot];
            bool wasOccupied = meta.Occupied != 0;
            if (wasOccupied)
            {
                _l2Map.TryRemove(meta.Key, out _);
                meta.Occupied = 0;
                meta.ValidLength = 0;
            }

            long l2Offset = (long)targetSlot * _chunkSize;
            RandomAccess.Write(_l2Handle, data, l2Offset);
            Stats.RecordL2Write(data.Length);

            meta.Key = key;
            meta.ValidLength = data.Length;
            meta.Referenced = 1;
            meta.Occupied = 1;

            _l2Map[key] = targetSlot;
            if (!wasOccupied)
                Interlocked.Increment(ref _l2OccupiedCount);
            if (wasEviction)
                Stats.RecordEviction();

            _indexDirty = true;
        }
        finally
        {
            rw.ExitWriteLock();
        }
    }

    private int AllocateOrEvictL2Slot(out bool wasEviction)
    {
        lock (_l2AllocLock)
        {
            // Lazy growth: allocate fresh slot until hitting max capacity
            if (_l2AllocatedSlots < _l2MaxSlots)
            {
                wasEviction = false;
                return _l2AllocatedSlots++;
            }

            // CLOCK (Second-Chance LRU) eviction
            wasEviction = true;
            int scanned = 0;
            int limit = _l2MaxSlots * 2 + 1;
            while (scanned < limit)
            {
                int hand = _l2ClockHand;
                _l2ClockHand = (_l2ClockHand + 1) % _l2MaxSlots;
                scanned++;

                ref var meta = ref _l2Slots[hand];
                if (meta.Occupied == 0)
                {
                    wasEviction = false;
                    return hand;
                }

                if (meta.Referenced != 0)
                {
                    meta.Referenced = 0;
                    continue;
                }

                return hand;
            }

            return _l2ClockHand;
        }
    }

    /// <summary>
    /// Clears both L1 RAM and L2 NVMe cache and reclaims NVMe disk space immediately.
    /// </summary>
    public void ClearCache()
    {
        // Acquire all stripe write locks in order to guarantee no concurrent L2 read/write
        for (int i = 0; i < LockStripeCount; i++)
            _slotLocks[i].EnterWriteLock();

        try
        {
            // Clear Staging
            foreach (var kv in _stagingMap)
            {
                if (_stagingMap.TryRemove(kv.Key, out var b))
                    b.Release();
            }

            // Clear L1
            lock (_l1AllocLock)
            {
                _l1Map.Clear();
                Array.Clear(_l1Ring);
                _l1ClockHand = 0;
                Interlocked.Exchange(ref _l1OccupiedCount, 0);
            }

            // Clear L2 index & truncate NVMe file to 0 bytes
            lock (_l2AllocLock)
            {
                _l2Map.Clear();
                Array.Clear(_l2Slots);
                _l2AllocatedSlots = 0;
                _l2ClockHand = 0;
                Interlocked.Exchange(ref _l2OccupiedCount, 0);
            }

            _filesByPath.Clear();
            Interlocked.Exchange(ref _nextFileId, 1);

            lock (_l2FileSwapLock)
            {
                _l2Handle.Dispose();
                try { if (File.Exists(_l2DataPath)) File.Delete(_l2DataPath); } catch { }
                try { if (File.Exists(_l2IndexPath)) File.Delete(_l2IndexPath); } catch { }
                _l2Handle = OpenL2DataHandle(_l2DataPath);
            }

            Stats.ResetCounters();
            _indexDirty = false;
        }
        finally
        {
            for (int i = LockStripeCount - 1; i >= 0; i--)
                _slotLocks[i].ExitWriteLock();
        }
    }

    private async Task PeriodicIndexSaveLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_indexDirty)
                {
                    SavePersistentIndex();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
    }

    public void SavePersistentIndex()
    {
        try
        {
            string tmpPath = _l2IndexPath + ".tmp";
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(IndexMagic);
                bw.Write(IndexVersion);
                bw.Write(_chunkSize);
                bw.Write(_l2MaxSlots);
                bw.Write(Volatile.Read(ref _l2AllocatedSlots));
                bw.Write(Interlocked.Read(ref _nextFileId));

                // Write file metadata table
                var files = _filesByPath.Values.ToArray();
                bw.Write(files.Length);
                foreach (var f in files)
                {
                    bw.Write(f.FileId);
                    bw.Write(f.RelativePath);
                    bw.Write(f.Generation);
                    bw.Write(f.LastKnownSize);
                    bw.Write(f.LastKnownWriteTicks);
                }

                // Write occupied L2 slots
                int allocCount = Math.Min(Volatile.Read(ref _l2AllocatedSlots), _l2MaxSlots);
                var validSlots = new List<(int Slot, L2SlotMeta Meta)>(Math.Min(allocCount, _l2MaxSlots));
                for (int i = 0; i < allocCount; i++)
                {
                    var rw = _slotLocks[i & (LockStripeCount - 1)];
                    rw.EnterReadLock();
                    try
                    {
                        var m = _l2Slots[i];
                        if (m.Occupied != 0 && m.ValidLength > 0)
                            validSlots.Add((i, m));
                    }
                    finally
                    {
                        rw.ExitReadLock();
                    }
                }

                bw.Write(validSlots.Count);
                foreach (var (slot, meta) in validSlots)
                {
                    bw.Write(slot);
                    bw.Write(meta.Key.FileId);
                    bw.Write(meta.Key.Generation);
                    bw.Write(meta.Key.ChunkIndex);
                    bw.Write(meta.ValidLength);
                }
            }

            File.Move(tmpPath, _l2IndexPath, overwrite: true);
            _indexDirty = false;
        }
        catch
        {
            // Non-fatal: cache still operates in-session even if index save fails
        }
    }

    private void TryLoadPersistentIndex()
    {
        if (!File.Exists(_l2IndexPath) || !File.Exists(_l2DataPath))
            return;

        try
        {
            long dataLen = RandomAccess.GetLength(_l2Handle);
            if (dataLen <= 0) return;

            using var fs = new FileStream(_l2IndexPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var br = new BinaryReader(fs);

            uint magic = br.ReadUInt32();
            int version = br.ReadInt32();
            int savedChunkSize = br.ReadInt32();
            int savedMaxSlots = br.ReadInt32();
            int savedAllocated = br.ReadInt32();
            long savedNextFileId = br.ReadInt64();

            if (magic != IndexMagic || version != IndexVersion || savedChunkSize != _chunkSize)
            {
                // Config changed -> start clean
                return;
            }

            int fileCount = br.ReadInt32();
            for (int i = 0; i < fileCount; i++)
            {
                ulong fileId = br.ReadUInt64();
                string relPath = br.ReadString();
                uint gen = br.ReadUInt32();
                long size = br.ReadInt64();
                long writeTicks = br.ReadInt64();
                _filesByPath[relPath] = new FileMeta(fileId, relPath, gen, size, writeTicks);
            }

            Interlocked.Exchange(ref _nextFileId, Math.Max(1, savedNextFileId));

            int slotCount = br.ReadInt32();
            int maxSlotSeen = 0;
            int loaded = 0;
            for (int i = 0; i < slotCount; i++)
            {
                int slot = br.ReadInt32();
                ulong fileId = br.ReadUInt64();
                uint gen = br.ReadUInt32();
                uint chunkIndex = br.ReadUInt32();
                int validLen = br.ReadInt32();

                if (slot < 0 || slot >= _l2MaxSlots || validLen <= 0 || validLen > _chunkSize)
                    continue;

                long endOffset = (long)slot * _chunkSize + validLen;
                if (endOffset > dataLen)
                    continue;

                var key = new ChunkKey(fileId, gen, chunkIndex);
                _l2Slots[slot] = new L2SlotMeta
                {
                    Key = key,
                    ValidLength = validLen,
                    Referenced = 0,
                    Occupied = 1
                };
                _l2Map[key] = slot;
                if (slot + 1 > maxSlotSeen) maxSlotSeen = slot + 1;
                loaded++;
            }

            _l2AllocatedSlots = Math.Min(_l2MaxSlots, Math.Max(maxSlotSeen, Math.Min(savedAllocated, _l2MaxSlots)));
            _l2OccupiedCount = loaded;
        }
        catch
        {
            // Corrupted index -> safely ignore and start fresh
            _filesByPath.Clear();
            _l2Map.Clear();
            Array.Clear(_l2Slots);
            _l2AllocatedSlots = 0;
            _l2OccupiedCount = 0;
        }
    }

    private static string NormalizeRelPath(string relPath)
    {
        if (string.IsNullOrEmpty(relPath)) return "\\";
        return relPath.StartsWith('\\') ? relPath : "\\" + relPath;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _l2WriteChannel.Writer.TryComplete();
        _cts.Cancel();

        try
        {
            Task.WaitAll(_writerTasks, TimeSpan.FromSeconds(5));
        }
        catch { }

        try
        {
            _indexSaverTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { }

        // Persist index cleanly on shutdown so cache survives reboot!
        SavePersistentIndex();

        foreach (var kv in _stagingMap)
        {
            if (_stagingMap.TryRemove(kv.Key, out var b))
                b.Release();
        }

        _l2Handle.Dispose();
        _cts.Dispose();
        for (int i = 0; i < LockStripeCount; i++)
            _slotLocks[i].Dispose();
    }
}
