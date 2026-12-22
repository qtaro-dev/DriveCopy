using System.Globalization;
using System.Resources;

namespace DriveCopy.Core.Resources;

/// <summary>
/// Strongly-typed accessor for localized user-facing messages stored in CoreStrings.resx.
/// </summary>
public static class CoreStrings
{
    private static readonly ResourceManager s_resourceManager =
        new("DriveCopy.Core.Resources.CoreStrings", typeof(CoreStrings).Assembly);

    private static string GetString(string name) =>
        s_resourceManager.GetString(name, CultureInfo.CurrentUICulture)
        ?? s_resourceManager.GetString(name, CultureInfo.InvariantCulture)
        ?? throw new MissingManifestResourceException($"Missing resource key: {name}");

    public static string Format(string template, params object?[] args) =>
        string.Format(CultureInfo.CurrentUICulture, template, args);

    public static string SecretProtectionFailed => GetString(nameof(SecretProtectionFailed));
    public static string SecretUnprotectionFailed => GetString(nameof(SecretUnprotectionFailed));
    public static string SecretInvalidKey => GetString(nameof(SecretInvalidKey));

    public static string OAuthClientIdRequired => GetString(nameof(OAuthClientIdRequired));
    public static string OAuthClientSecretRequired => GetString(nameof(OAuthClientSecretRequired));
    public static string OAuthApiKeyNotSupported => GetString(nameof(OAuthApiKeyNotSupported));
    public static string OAuthInvalidClientJson => GetString(nameof(OAuthInvalidClientJson));
    public static string OAuthWebClientJsonNotSupported => GetString(nameof(OAuthWebClientJsonNotSupported));
    public static string OAuthPlaceholderRejected => GetString(nameof(OAuthPlaceholderRejected));
    public static string OAuthStateMismatch => GetString(nameof(OAuthStateMismatch));
    public static string OAuthAuthorizationError => GetString(nameof(OAuthAuthorizationError));
    public static string OAuthAuthorizationCodeMissing => GetString(nameof(OAuthAuthorizationCodeMissing));
    public static string OAuthTokenExchangeFailed => GetString(nameof(OAuthTokenExchangeFailed));
    public static string OAuthTokenRefreshFailed => GetString(nameof(OAuthTokenRefreshFailed));
    public static string OAuthNoRefreshToken => GetString(nameof(OAuthNoRefreshToken));
    public static string OAuthNotAuthenticated => GetString(nameof(OAuthNotAuthenticated));
    public static string OAuthRoleSource => GetString(nameof(OAuthRoleSource));
    public static string OAuthRoleDestination => GetString(nameof(OAuthRoleDestination));
    public static string OAuthBrowserSuccessTitle => GetString(nameof(OAuthBrowserSuccessTitle));
    public static string OAuthBrowserSuccessHeading => GetString(nameof(OAuthBrowserSuccessHeading));
    public static string OAuthBrowserSuccessBody => GetString(nameof(OAuthBrowserSuccessBody));
    public static string OAuthBrowserErrorTitle => GetString(nameof(OAuthBrowserErrorTitle));
    public static string OAuthBrowserErrorHeading => GetString(nameof(OAuthBrowserErrorHeading));
    public static string OAuthBrowserErrorBody => GetString(nameof(OAuthBrowserErrorBody));
    public static string OAuthDisconnectRemoteRevokeWarning => GetString(nameof(OAuthDisconnectRemoteRevokeWarning));

    public static string DriveApiRequestFailed => GetString(nameof(DriveApiRequestFailed));
    public static string DriveApiInvalidResponse => GetString(nameof(DriveApiInvalidResponse));
    public static string DriveApiMissingUploadLocation => GetString(nameof(DriveApiMissingUploadLocation));
    public static string UploadChunkAlignmentError => GetString(nameof(UploadChunkAlignmentError));
    public static string UploadRangeInvalidError => GetString(nameof(UploadRangeInvalidError));
    public static string UploadSessionFailed => GetString(nameof(UploadSessionFailed));

    public static string VerificationPassed => GetString(nameof(VerificationPassed));
    public static string VerificationSourceModified => GetString(nameof(VerificationSourceModified));
    public static string VerificationSizeMismatch => GetString(nameof(VerificationSizeMismatch));
    public static string VerificationMissingSize => GetString(nameof(VerificationMissingSize));
    public static string VerificationHashMismatch => GetString(nameof(VerificationHashMismatch));
    public static string VerificationDestinationMissing => GetString(nameof(VerificationDestinationMissing));

    public static string HoldReasonGoogleNativeFormat => GetString(nameof(HoldReasonGoogleNativeFormat));
    public static string HoldReasonShortcut => GetString(nameof(HoldReasonShortcut));
    public static string HoldReasonCannotDownload => GetString(nameof(HoldReasonCannotDownload));
    public static string HoldReasonUnknownSize => GetString(nameof(HoldReasonUnknownSize));
    public static string HoldReasonExceedsTempLimit => GetString(nameof(HoldReasonExceedsTempLimit));
    public static string HoldReasonNameConflict => GetString(nameof(HoldReasonNameConflict));
    public static string HoldReasonChunkedStreamDisabled => GetString(nameof(HoldReasonChunkedStreamDisabled));

    public static string FolderInvalidInput => GetString(nameof(FolderInvalidInput));
    public static string FolderNotFound => GetString(nameof(FolderNotFound));
    public static string FolderNotAFolder => GetString(nameof(FolderNotAFolder));
    public static string MyDriveRootName => GetString(nameof(MyDriveRootName));

    public static string TempQuotaExceeded => GetString(nameof(TempQuotaExceeded));
    public static string TempQuotaAlreadyOverCap => GetString(nameof(TempQuotaAlreadyOverCap));
    public static string TempQuotaUnexpectedGrowth => GetString(nameof(TempQuotaUnexpectedGrowth));
    public static string TempQuotaDiskSpaceDrop => GetString(nameof(TempQuotaDiskSpaceDrop));
    public static string TempQuotaInvalidLimit => GetString(nameof(TempQuotaInvalidLimit));
    public static string TempQuotaChunkTooSmall => GetString(nameof(TempQuotaChunkTooSmall));

    public static string TransferCancelled => GetString(nameof(TransferCancelled));
    public static string TransferPaused => GetString(nameof(TransferPaused));
    public static string TransferCompletedWithIssues => GetString(nameof(TransferCompletedWithIssues));
    public static string TransferCompletedAllVerified => GetString(nameof(TransferCompletedAllVerified));
    public static string DestinationSameAsSourceWarning => GetString(nameof(DestinationSameAsSourceWarning));

    public static string LogStatusCompleted => GetString(nameof(LogStatusCompleted));
    public static string LogStatusReusedTemp => GetString(nameof(LogStatusReusedTemp));
    public static string LogStatusResumedUpload => GetString(nameof(LogStatusResumedUpload));
    public static string LogStatusDeduplicated => GetString(nameof(LogStatusDeduplicated));
    public static string LogStatusFailed => GetString(nameof(LogStatusFailed));
    public static string LogStatusOnHold => GetString(nameof(LogStatusOnHold));
    public static string LogStatusSkipped => GetString(nameof(LogStatusSkipped));
    public static string AppPropertiesLimitExceeded => GetString(nameof(AppPropertiesLimitExceeded));
    public static string JobNotFound => GetString(nameof(JobNotFound));

    public static string AuditCompleteSuccess => GetString(nameof(AuditCompleteSuccess));
    public static string AuditCompletedWithHolds => GetString(nameof(AuditCompletedWithHolds));
    public static string AuditCompletedWithFailures => GetString(nameof(AuditCompletedWithFailures));
    public static string AuditHierarchyMismatch => GetString(nameof(AuditHierarchyMismatch));

    public static string HoldReasonUnsupportedOtherSpecial => GetString(nameof(HoldReasonUnsupportedOtherSpecial));
    public static string ScanFailedChildFolder => GetString(nameof(ScanFailedChildFolder));

    public static string LogCategoryFolder => GetString(nameof(LogCategoryFolder));
    public static string LogCategoryBinaryFile => GetString(nameof(LogCategoryBinaryFile));
    public static string LogCategoryGoogleWorkspace => GetString(nameof(LogCategoryGoogleWorkspace));
    public static string LogCategoryShortcut => GetString(nameof(LogCategoryShortcut));
    public static string LogCategoryDownloadRestricted => GetString(nameof(LogCategoryDownloadRestricted));
    public static string LogCategoryUnknownSize => GetString(nameof(LogCategoryUnknownSize));
    public static string LogCategoryUnsupportedSpecial => GetString(nameof(LogCategoryUnsupportedSpecial));
    public static string LogCategoryScanFailed => GetString(nameof(LogCategoryScanFailed));

    public static string ComparisonStatusMatched => GetString(nameof(ComparisonStatusMatched));
    public static string ComparisonStatusRenamed => GetString(nameof(ComparisonStatusRenamed));
    public static string ComparisonStatusMissingOnDest => GetString(nameof(ComparisonStatusMissingOnDest));
    public static string ComparisonStatusExtraOrDuplicateOnDest => GetString(nameof(ComparisonStatusExtraOrDuplicateOnDest));
    public static string ComparisonStatusExcludedOrHold => GetString(nameof(ComparisonStatusExcludedOrHold));
    public static string ComparisonStatusFailed => GetString(nameof(ComparisonStatusFailed));
    public static string ComparisonStatusMismatch => GetString(nameof(ComparisonStatusMismatch));

    public static string AccountCompareOutcomeMatched => GetString(nameof(AccountCompareOutcomeMatched));
    public static string AccountCompareOutcomeMatchedByDistinctName => GetString(nameof(AccountCompareOutcomeMatchedByDistinctName));
    public static string AccountCompareOutcomeGoogleNativeNameMatched => GetString(nameof(AccountCompareOutcomeGoogleNativeNameMatched));
    public static string AccountCompareOutcomeMissingOnDest => GetString(nameof(AccountCompareOutcomeMissingOnDest));
    public static string AccountCompareOutcomeSizeOrChecksumMismatch => GetString(nameof(AccountCompareOutcomeSizeOrChecksumMismatch));
    public static string AccountCompareOutcomeGoogleNativeOnlyOnSource => GetString(nameof(AccountCompareOutcomeGoogleNativeOnlyOnSource));
    public static string AccountCompareOutcomeExcludedSystemFile => GetString(nameof(AccountCompareOutcomeExcludedSystemFile));
    public static string AccountCompareOutcomeExcludedByExtensionFilter => GetString(nameof(AccountCompareOutcomeExcludedByExtensionFilter));
    public static string AccountCompareOutcomeExtraOnDest => GetString(nameof(AccountCompareOutcomeExtraOnDest));
    public static string AccountCompareOutcomeScanError => GetString(nameof(AccountCompareOutcomeScanError));
    public static string AccountComparePhaseResolving => GetString(nameof(AccountComparePhaseResolving));
    public static string AccountComparePhaseScanning => GetString(nameof(AccountComparePhaseScanning));
    public static string AccountComparePhaseMatching => GetString(nameof(AccountComparePhaseMatching));
    public static string AccountCompareReasonDistinctName => GetString(nameof(AccountCompareReasonDistinctName));
    public static string AccountCompareReasonZeroByteDest => GetString(nameof(AccountCompareReasonZeroByteDest));
    public static string AccountCompareReasonSizeMismatch => GetString(nameof(AccountCompareReasonSizeMismatch));
    public static string AccountCompareReasonSha256Mismatch => GetString(nameof(AccountCompareReasonSha256Mismatch));
    public static string AccountCompareReasonMd5Mismatch => GetString(nameof(AccountCompareReasonMd5Mismatch));
    public static string AccountCompareReasonChecksumMismatch => GetString(nameof(AccountCompareReasonChecksumMismatch));
    public static string AccountCompareReasonMissingOnDest => GetString(nameof(AccountCompareReasonMissingOnDest));
    public static string AccountCompareReasonExtraOnDest => GetString(nameof(AccountCompareReasonExtraOnDest));
    public static string AccountCompareReasonGoogleNativeNameOnly => GetString(nameof(AccountCompareReasonGoogleNativeNameOnly));
    public static string AccountCompareReasonGoogleNativeSourceOnly => GetString(nameof(AccountCompareReasonGoogleNativeSourceOnly));
    public static string AccountCompareReasonSystemNoiseSource => GetString(nameof(AccountCompareReasonSystemNoiseSource));
    public static string AccountCompareReasonSystemNoiseDest => GetString(nameof(AccountCompareReasonSystemNoiseDest));
    public static string AccountCompareReasonExtensionFilterSource => GetString(nameof(AccountCompareReasonExtensionFilterSource));
    public static string AccountCompareReasonExtensionFilterDest => GetString(nameof(AccountCompareReasonExtensionFilterDest));

    public static string LocalSkipReasonAccessDenied => GetString(nameof(LocalSkipReasonAccessDenied));
    public static string LocalSkipReasonNotFound => GetString(nameof(LocalSkipReasonNotFound));
    public static string LocalSkipReasonLocked => GetString(nameof(LocalSkipReasonLocked));
    public static string LocalSkipReasonCloudUnavailable => GetString(nameof(LocalSkipReasonCloudUnavailable));
    public static string LocalSkipReasonUnreadableIo => GetString(nameof(LocalSkipReasonUnreadableIo));
    public static string LocalInvalidFolderPath => GetString(nameof(LocalInvalidFolderPath));
    public static string LocalInvalidChildName => GetString(nameof(LocalInvalidChildName));
    public static string LocalUploadSessionInvalid => GetString(nameof(LocalUploadSessionInvalid));
    public static string AccountComparePhaseHashing => GetString(nameof(AccountComparePhaseHashing));
    public static string DesktopDriveDisplayNameFormat => GetString(nameof(DesktopDriveDisplayNameFormat));
    public static string DesktopDriveDefaultLabel => GetString(nameof(DesktopDriveDefaultLabel));
    public static string DesktopCustomFolderDisplayFormat => GetString(nameof(DesktopCustomFolderDisplayFormat));
}
