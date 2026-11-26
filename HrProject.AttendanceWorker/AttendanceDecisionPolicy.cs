namespace HrProject.AttendanceWorker;

public readonly record struct FinalAttendanceResult(string Status, int LateMinutes, int MissingMinutes);

public static class AttendanceDecisionPolicy
{
    public static FinalAttendanceResult Resolve(
        string calculatedStatus, int calculatedLateMinutes, int calculatedMissingMinutes,
        bool approvedLateDispute, bool approvedAbsentDispute)
    {
        var lateMinutes = approvedLateDispute ? 0 : calculatedLateMinutes;
        var missingMinutes = approvedAbsentDispute ? 0 : calculatedMissingMinutes;
        var status = missingMinutes > 0 ? "ABSENT"
            : lateMinutes > 0 ? "LATE"
            : calculatedStatus == "IN_PROGRESS" ? "IN_PROGRESS" : "PRESENT";
        return new FinalAttendanceResult(status, lateMinutes, missingMinutes);
    }
}
