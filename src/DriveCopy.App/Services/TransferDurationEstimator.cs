using DriveCopy.Core.Persistence;
using DriveCopy.Core.Scanning;
using DriveCopy.Core.Transfer;

namespace DriveCopy.App.Services;

public sealed record DurationEstimateResult(
    bool HasEstimate,
    TimeSpan? EstimatedDuration,
    bool IsLongTransfer);

public static class TransferDurationEstimator
{
    public static readonly TimeSpan LongTransferWarningThreshold = TimeSpan.FromMinutes(30);

    public static DurationEstimateResult EstimatePreTransfer(
        ScanSummary? summary,
        HistoricalTransferStats? history,
        int targetParallelism) =>
        EstimatePreTransfer(summary, history, targetParallelism, targetParallelism, targetParallelism);

    public static DurationEstimateResult EstimatePreTransfer(
        ScanSummary? summary,
        HistoricalTransferStats? history,
        int downloadParallelism,
        int uploadParallelism,
        int verifyParallelism)
    {
        if (summary is null ||
            history is null ||
            history.SampleVerifiedBytes <= 0 ||
            history.EffectiveBytesPerSecond <= 0 ||
            double.IsNaN(history.EffectiveBytesPerSecond) ||
            double.IsInfinity(history.EffectiveBytesPerSecond))
        {
            return new DurationEstimateResult(false, null, false);
        }

        if (summary.TotalBinaryBytes <= 0 && summary.TotalBinaryFileCount <= 0 && summary.TotalFolderCount <= 0)
        {
            return new DurationEstimateResult(true, TimeSpan.Zero, false);
        }

        var dl = Math.Clamp(downloadParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);
        var ul = Math.Clamp(uploadParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);
        var ver = Math.Clamp(verifyParallelism, TransferOptions.MinParallelism, TransferOptions.MaxAllowedStageParallelism);

        var bottleneckParallelism = Math.Min(dl, ul);
        var refParallelism = Math.Max(1, history.ReferenceParallelism);
        var scaleFactor = Math.Clamp(Math.Sqrt((double)bottleneckParallelism / refParallelism), 0.5, 2.5);
        var adjustedBps = history.EffectiveBytesPerSecond * scaleFactor;

        if (adjustedBps <= 0 || double.IsNaN(adjustedBps) || double.IsInfinity(adjustedBps))
        {
            return new DurationEstimateResult(false, null, false);
        }

        var transferSeconds = summary.TotalBinaryBytes / adjustedBps;
        var itemCount = Math.Max(0, summary.TotalBinaryFileCount + summary.TotalFolderCount);
        var perItemConcurrency = Math.Max(1, Math.Min(ul, ver));
        var overheadSeconds = Math.Max(0.0, history.OverheadSecondsPerItem) * itemCount / Math.Sqrt(perItemConcurrency);
        var totalSeconds = transferSeconds + overheadSeconds;

        if (double.IsNaN(totalSeconds) ||
            double.IsInfinity(totalSeconds) ||
            totalSeconds < 0 ||
            totalSeconds > TimeSpan.MaxValue.TotalSeconds * 0.5)
        {
            return new DurationEstimateResult(false, null, false);
        }

        var estimated = TimeSpan.FromSeconds(totalSeconds);
        return new DurationEstimateResult(true, estimated, estimated >= LongTransferWarningThreshold);
    }

    public static bool EvaluateRemainingTime(TimeSpan? remaining)
    {
        if (!remaining.HasValue)
        {
            return false;
        }

        var seconds = remaining.Value.TotalSeconds;
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
        {
            return false;
        }

        return remaining.Value >= LongTransferWarningThreshold;
    }
}
