using System.Windows.Input;
using DriveCopy.App.Commands;
using DriveCopy.App.Resources;
using DriveCopy.App.Services;

namespace DriveCopy.App.ViewModels;

public sealed class PreStartConfirmViewModel : ViewModelBase
{
    public PreStartConfirmViewModel(
        string sourceAccount,
        string destAccount,
        string sourceFolderPath,
        string destFolderPath,
        string destHierarchyPreview,
        string countsSummary,
        string totalSizeText,
        string quotaCapText,
        DurationEstimateResult? durationEstimate = null,
        string? stageParallelismSummary = null)
    {
        SourceAccount = sourceAccount;
        DestAccount = destAccount;
        SourceFolderPath = sourceFolderPath;
        DestFolderPath = destFolderPath;
        DestHierarchyPreview = destHierarchyPreview;
        CountsSummary = countsSummary;
        TotalSizeText = totalSizeText;
        QuotaCapText = quotaCapText;
        StageParallelismSummary = stageParallelismSummary ?? string.Empty;
        HasStageParallelismSummary = !string.IsNullOrWhiteSpace(StageParallelismSummary);

        var estimate = durationEstimate ?? new DurationEstimateResult(false, null, false);
        HasEstimatedDuration = estimate.HasEstimate && estimate.EstimatedDuration.HasValue;
        IsLongTransferWarning = estimate.IsLongTransfer;
        ShowGeneralPowerNotice = !HasEstimatedDuration;
        EstimatedDurationDisplay = HasEstimatedDuration
            ? UiStrings.Format(
                UiStrings.PreStartEstimatedDurationFormat,
                ByteSizeFormatter.FormatDuration(estimate.EstimatedDuration!.Value))
            : UiStrings.PreStartEstimatedDurationUnknown;

        ConfirmCommand = new RelayCommand(() => RequestClose?.Invoke(true));
        CancelCommand = new RelayCommand(() => RequestClose?.Invoke(false));
    }

    public string SourceAccount { get; }
    public string DestAccount { get; }
    public string SourceFolderPath { get; }
    public string DestFolderPath { get; }
    public string DestHierarchyPreview { get; }
    public string CountsSummary { get; }
    public string TotalSizeText { get; }
    public string QuotaCapText { get; }
    public string StageParallelismSummary { get; }
    public bool HasStageParallelismSummary { get; }
    public bool HasEstimatedDuration { get; }
    public bool IsLongTransferWarning { get; }
    public bool ShowGeneralPowerNotice { get; }
    public string EstimatedDurationDisplay { get; }

    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }

    public event Action<bool>? RequestClose;
}
