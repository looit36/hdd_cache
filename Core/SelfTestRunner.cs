using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace TurboCache.Core;

public static class SelfTestRunner
{
    public static int Run()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "TurboCache_SelfTest_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Path.Combine(tempRoot, "SourceHDD");
        string l2Dir = Path.Combine(tempRoot, "NVMeL2");
        string reportPath = Path.Combine(tempRoot, "report.txt");
        var log = new List<string>();

        void Log(string msg)
        {
            log.Add($"[{DateTime.Now:HH:mm:ss.fff}] {msg}");
            Console.WriteLine(msg);
        }

        try
        {
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(l2Dir);

            var freeLetters = FormatHelper.GetFreeDriveLetters();
            if (freeLetters.Count == 0)
            {
                Log("FAIL: No free drive letter available for self-test.");
                return 1;
            }
            string mountDrive = freeLetters[0];
            Log($"SelfTest root: {tempRoot}, Mount: {mountDrive}");

            // 1. Create a 32 MB test file simulating a game asset pack
            string srcFile = Path.Combine(srcDir, "pakchunk0_test.ucas");
            const int fileBytes = 32 * 1024 * 1024;
            byte[] pattern = new byte[fileBytes];
            new Random(42).NextBytes(pattern);
            File.WriteAllBytes(srcFile, pattern);
            string expectedHash = Convert.ToHexString(SHA256.HashData(pattern));
            Log($"Created 32 MB test pack. SHA256={expectedHash[..16]}...");

            var cfg = new CacheTaskConfig
            {
                Id = "selftest",
                Name = "SelfTest",
                SourcePath = srcDir,
                MountDrive = mountDrive,
                VolumeLabel = "TurboTest",
                L1SizeMB = 0, // Test pure L2 NVMe mode
                L2CacheDirectory = l2Dir,
                L2SizeGB = 0.25, // 256 MB cap
                ChunkSizeKB = 512,
                MinCacheFileSizeKB = 64
            };

            string virtualFile = Path.Combine(mountDrive + "\\", "pakchunk0_test.ucas");

            // 2. Mount & Cold Read + Hot Read + Write Invalidation
            using (var rt = new CacheTaskRuntime(cfg))
            {
                rt.Start();
                Log($"Mounted {mountDrive}\\ successfully.");

                // Pass 1: Cold Read (64 KB slices -> tests staging buffer + async NVMe fill!)
                var sw1 = Stopwatch.StartNew();
                string coldHash = HashFileInSlices(virtualFile, 64 * 1024);
                sw1.Stop();
                if (coldHash != expectedHash)
                    throw new Exception($"Cold read hash mismatch! Expected {expectedHash}, got {coldHash}");

                double coldSpeed = 32.0 / Math.Max(0.001, sw1.Elapsed.TotalSeconds);
                Log($"PASS 1 (Cold Read 32 MB in 64 KB slices): {sw1.ElapsedMilliseconds} ms ({coldSpeed:0.0} MB/s) | HitRate={rt.Engine!.Stats.HitRatePercent:0.0}% | StagingHits={FormatHelper.Bytes(rt.Engine.Stats.StagingHitBytes)}");

                // Wait briefly for async NVMe writer to finish flushing staging queue
                Thread.Sleep(400);
                Log($"L2 Slots Populated: {rt.Engine.L2UsedSlots} / {rt.Engine.L2MaxSlots} ({FormatHelper.Bytes(rt.Engine.L2UsedBytes)})");
                if (rt.Engine.L2UsedSlots < 60)
                    throw new Exception($"Expected >= 60 L2 slots for 32 MB file (64 chunks of 512 KB), got {rt.Engine.L2UsedSlots}");

                // Pass 2: Hot Read from L2 NVMe
                rt.Engine.Stats.ResetCounters();
                var sw2 = Stopwatch.StartNew();
                string hotHash = HashFileInSlices(virtualFile, 128 * 1024);
                sw2.Stop();
                if (hotHash != expectedHash)
                    throw new Exception($"Hot read hash mismatch!");

                double hotSpeed = 32.0 / Math.Max(0.001, sw2.Elapsed.TotalSeconds);
                Log($"PASS 2 (Hot L2 Read 32 MB): {sw2.ElapsedMilliseconds} ms ({hotSpeed:0.0} MB/s) | HitRate={rt.Engine.Stats.HitRatePercent:0.0}% | L2Hits={FormatHelper.Bytes(rt.Engine.Stats.L2HitBytes)}");
                if (rt.Engine.Stats.HitRatePercent < 99.0)
                    throw new Exception($"Expected >= 99% L2 hit rate on Pass 2, got {rt.Engine.Stats.HitRatePercent:0.0}%");

                // Pass 3: Write-Through & Cache Invalidation
                byte[] patch = [0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE, 0xBA, 0xBE];
                long patchOffset = 1_500_000; // Inside chunk 2
                using (var fs = new FileStream(virtualFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.Seek(patchOffset, SeekOrigin.Begin);
                    fs.Write(patch, 0, patch.Length);
                    fs.Flush(true);
                }
                byte[] readBack = new byte[patch.Length];
                using (var fs = new FileStream(virtualFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(patchOffset, SeekOrigin.Begin);
                    fs.ReadExactly(readBack);
                }
                if (!readBack.SequenceEqual(patch))
                    throw new Exception("Write-Through / Cache Invalidation failed: read stale bytes!");

                // Verify real source file on HDD also has the patch
                byte[] srcReadBack = new byte[patch.Length];
                using (var fs = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(patchOffset, SeekOrigin.Begin);
                    fs.ReadExactly(srcReadBack);
                }
                if (!srcReadBack.SequenceEqual(patch))
                    throw new Exception("Write-Through failed: source file did not receive written bytes!");

                // Update expected buffer with patch
                Array.Copy(patch, 0, pattern, patchOffset, patch.Length);
                expectedHash = Convert.ToHexString(SHA256.HashData(pattern));
                Log("PASS 3 (Write-Through + Chunk Invalidation): OK!");
            }

            // Pass 4: Persistent L2 Cache reload after unmount & remount!
            Thread.Sleep(250);
            using (var rt2 = new CacheTaskRuntime(cfg))
            {
                rt2.Start();
                int loadedSlots = rt2.Engine!.L2UsedSlots;
                Log($"Remounted {mountDrive}\\ — Persistent L2 slots loaded from disk: {loadedSlots}");
                if (loadedSlots < 60)
                    throw new Exception($"Expected >= 60 persisted L2 slots after remount, got {loadedSlots}");

                var sw4 = Stopwatch.StartNew();
                string persistHash = HashFileInSlices(virtualFile, 256 * 1024);
                sw4.Stop();
                if (persistHash != expectedHash)
                    throw new Exception("Persistent reload read hash mismatch!");

                double persistSpeed = 32.0 / Math.Max(0.001, sw4.Elapsed.TotalSeconds);
                Log($"PASS 4 (Persistent L2 Reload Read): {sw4.ElapsedMilliseconds} ms ({persistSpeed:0.0} MB/s) | HitRate={rt2.Engine.Stats.HitRatePercent:0.0}%");
                if (rt2.Engine.Stats.HitRatePercent < 95.0)
                    throw new Exception($"Expected >= 95% persistent hit rate, got {rt2.Engine.Stats.HitRatePercent:0.0}%");
            }

            Log("ALL SELFTESTS PASSED 100%!");
            File.WriteAllLines(reportPath, log);
            return 0;
        }
        catch (Exception ex)
        {
            Log("SELFTEST FAILED: " + ex);
            return 1;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static string HashFileInSlices(string path, int sliceSize)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[sliceSize];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.None);
        int n;
        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
        {
            sha.AppendData(buf, 0, n);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
