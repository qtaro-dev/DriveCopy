namespace DriveCopy.Core.Storage;

public sealed class TempQuotaExceededException : Exception
{
    public long RequestedBytes { get; }
    public long AvailableAllowanceBytes { get; }
    public bool IsDiskSpaceConstraint { get; }

    public TempQuotaExceededException(
        string message,
        long requestedBytes = 0,
        long availableAllowanceBytes = 0,
        bool isDiskSpaceConstraint = false)
        : base(message)
    {
        RequestedBytes = requestedBytes;
        AvailableAllowanceBytes = availableAllowanceBytes;
        IsDiskSpaceConstraint = isDiskSpaceConstraint;
    }
}
