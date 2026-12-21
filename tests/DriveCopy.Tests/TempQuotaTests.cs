using DriveCopy.Core.Storage;
using Xunit;

namespace DriveCopy.Tests;

public sealed class TempQuotaTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "DriveCopyQuotaTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void GigabytesToBytes_UsesExactDecimalGigabytes()
    {
        Assert.Equal(20_000_000_000L, TempQuotaManager.GigabytesToBytes(20));
        Assert.Equal(1_000_000_000L, TempQuotaManager.GigabytesToBytes(1));
    }

    [Fact]
    public async Task QuotaManager_TracksResidualWrittenAndReservedWithoutDoubleCounting()
    {
        Directory.CreateDirectory(_tempDir);
        // Pre-existing user file (100 bytes -> 4096 aligned on 4096 cluster disk)
        var userFilePath = Path.Combine(_tempDir, "user-important-file.txt");
        await File.WriteAllBytesAsync(userFilePath, new byte[100]);

        var disk = new TestDiskSpaceProvider(100_000_000, clusterSizeBytes: 4096);
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: 20_000, disk, safetyMarginBytes: 0);

        var initialSnap = manager.GetSnapshot();
        Assert.Equal(4096, initialSnap.UnmanagedResidualBytes);
        Assert.Equal(4096, initialSnap.UsedBytes);
        Assert.Equal(0, initialSnap.ReservedUnusedBytes);
        Assert.Equal(20_000 - 4096, initialSnap.RemainingAllowanceBytes);

        // Reserve 10_000 bytes
        using var ticket = await manager.ReserveAsync("job1", "item1", 10_000);
        var reservedSnap = manager.GetSnapshot();
        Assert.Equal(4096, reservedSnap.UsedBytes);
        Assert.Equal(10_000, reservedSnap.ReservedUnusedBytes);
        Assert.Equal(14_096, reservedSnap.TotalCommittedBytes);

        // Write 4_000 bytes through QuotaEnforcingStream -> Used increases by 4_000, ReservedUnused decreases by 4_000 (no double counting!)
        await using (var stream = manager.OpenQuotaEnforcingWriteStream(ticket))
        {
            await stream.WriteAsync(new byte[4000]);
            await stream.FlushAsync();

            var midWriteSnap = manager.GetSnapshot();
            Assert.Equal(4096 + 4000, midWriteSnap.UsedBytes);
            Assert.Equal(6000, midWriteSnap.ReservedUnusedBytes);
            Assert.Equal(14_096, midWriteSnap.TotalCommittedBytes); // Exact invariance!
        }

        // Verify & delete ticket -> job-owned temp file deleted, pre-existing user file untouched!
        ticket.MarkVerifiedAndDelete();
        Assert.False(File.Exists(ticket.TempFilePath));
        Assert.True(File.Exists(userFilePath));

        var afterDeleteSnap = manager.GetSnapshot();
        Assert.Equal(4096, afterDeleteSnap.TotalCommittedBytes);
    }

    [Fact]
    public async Task QuotaManager_WhenAlreadyOverCap_RejectsNewReservations()
    {
        Directory.CreateDirectory(_tempDir);
        await File.WriteAllBytesAsync(Path.Combine(_tempDir, "leftover.dat"), new byte[12_000]);

        var disk = new TestDiskSpaceProvider(1_000_000, clusterSizeBytes: 1);
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: 10_000, disk, safetyMarginBytes: 0);

        await Assert.ThrowsAsync<TempQuotaExceededException>(() =>
            manager.ReserveAsync("job1", "item1", 100));
    }

    [Fact]
    public async Task QuotaEnforcingStream_UnexpectedWriteBeyondReservation_ThrowsAndBlocks()
    {
        var disk = new TestDiskSpaceProvider(1_000_000, clusterSizeBytes: 1);
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: 10_000, disk, safetyMarginBytes: 0);

        using var ticket = await manager.ReserveAsync("job1", "item1", 1_000);
        await using var stream = manager.OpenQuotaEnforcingWriteStream(ticket);

        await stream.WriteAsync(new byte[800]);
        await Assert.ThrowsAsync<TempQuotaExceededException>(() =>
            stream.WriteAsync(new byte[300]).AsTask());
    }

    [Fact]
    public async Task QuotaEnforcingStream_SuddenDiskFreeDrop_StopsSafelyWithoutAlteringCap()
    {
        var disk = new TestDiskSpaceProvider(50_000, clusterSizeBytes: 1);
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: 20_000, disk, safetyMarginBytes: 10_000);

        using var ticket = await manager.ReserveAsync("job1", "item1", 5_000);
        await using var stream = manager.OpenQuotaEnforcingWriteStream(ticket);

        await stream.WriteAsync(new byte[1_000]);

        // External process consumes disk space leaving only 10_500 bytes while safety margin is 10_000
        disk.AvailableFreeBytes = 10_500;

        var ex = await Assert.ThrowsAsync<TempQuotaExceededException>(() =>
            stream.WriteAsync(new byte[1_000]).AsTask());

        Assert.True(ex.IsDiskSpaceConstraint);
        Assert.Equal(20_000, manager.MaxQuotaBytes); // Cap never altered!
    }

    [Fact]
    public async Task FailedReservation_DisposedWithoutVerify_RetainsTempFileAndCountsInUsedBytes()
    {
        var disk = new TestDiskSpaceProvider(1_000_000, clusterSizeBytes: 1);
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: 10_000, disk, safetyMarginBytes: 0);

        string failedFilePath;
        using (var ticket = await manager.ReserveAsync("job1", "failedItem", 3_000))
        {
            failedFilePath = ticket.TempFilePath;
            await using var stream = manager.OpenQuotaEnforcingWriteStream(ticket);
            await stream.WriteAsync(new byte[2_200]);
            // Dispose ticket WITHOUT MarkVerifiedAndDelete (simulates failure/crash)
        }

        Assert.True(File.Exists(failedFilePath));
        var snap = manager.GetSnapshot();
        Assert.Equal(2_200, snap.UsedBytes);
        Assert.Equal(0, snap.ReservedUnusedBytes);
        Assert.Equal(7_800, snap.RemainingAllowanceBytes);
    }

    [Fact]
    public async Task ParallelReservationContention_NeverExceedsMaxQuotaBytes()
    {
        var disk = new TestDiskSpaceProvider(10_000_000, clusterSizeBytes: 1);
        const long cap = 10_000;
        var manager = new TempQuotaManager(_tempDir, maxQuotaBytes: cap, disk, safetyMarginBytes: 0);
        long peakObservedCommitted = 0;

        var workers = Enumerable.Range(0, 12).Select(async i =>
        {
            using var ticket = await manager.WaitAndReserveAsync("job-parallel", $"item-{i}", 3_000);
            var snapBefore = manager.GetSnapshot();
            UpdateMax(ref peakObservedCommitted, snapBefore.TotalCommittedBytes);
            Assert.True(snapBefore.TotalCommittedBytes <= cap);

            await using (var stream = manager.OpenQuotaEnforcingWriteStream(ticket))
            {
                await stream.WriteAsync(new byte[3_000]);
            }

            var snapMid = manager.GetSnapshot();
            UpdateMax(ref peakObservedCommitted, snapMid.TotalCommittedBytes);
            Assert.True(snapMid.TotalCommittedBytes <= cap);

            await Task.Delay(10);
            ticket.MarkVerifiedAndDelete();
        });

        await Task.WhenAll(workers);

        Assert.True(peakObservedCommitted <= cap);
        Assert.Equal(0, manager.GetSnapshot().TotalCommittedBytes);
    }

    private static void UpdateMax(ref long target, long candidate)
    {
        long current;
        do
        {
            current = Interlocked.Read(ref target);
            if (candidate <= current)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, current) != current);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
