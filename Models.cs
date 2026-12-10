namespace Camalig;

public sealed record LoginRequest(string Username, string Password);
public sealed record EmployeeCreateRequest(string FullName, string Position, string Department, string? Email, string? CardUid, string Username, string Password);
public sealed record AttendanceCreateRequest(int EmployeeId, string WorkDate, string TimeIn, string? TimeOut, string? Notes);
public sealed record AttendanceUpdateRequest(string TimeIn, string? TimeOut, string? Notes);
public sealed record AttendanceScanRequest(string? CardUid, string? Direction);
public sealed record AttendanceTapRequest(string? CardUid);
public sealed record LeaveCreateRequest(string StartDate, string EndDate, string LeaveType, string Reason);
public sealed record LeaveDecisionRequest(string Status);
public sealed record AppUser(int Id, string Username, string Role, int? EmployeeId);
public sealed record EmployeeRecord(int Id, string FullName, string Position, string Department, string? Email, string Status, bool HasCard);
public sealed record AttendanceRecord(int Id, int EmployeeId, string EmployeeName, string Position, string WorkDate, string TimeIn, string? TimeOut, double Hours, string? Notes);
public sealed record AttendanceScanResult(string EmployeeName, string Direction, string WorkDate, string ScanTime);
public sealed record LeaveRecord(int Id, int EmployeeId, string EmployeeName, string LeaveType, string StartDate, string EndDate, string Reason, string Status);
