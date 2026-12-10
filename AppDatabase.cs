using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Camalig;

public sealed class AppDatabase(IWebHostEnvironment environment, ILogger<AppDatabase> logger)
{
    private const int PasswordIterations = 600_000;
    private const int PasswordBytes = 32;
    private readonly string _dataDirectory = Path.Combine(environment.ContentRootPath, "App_Data");
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.Combine(environment.ContentRootPath, "App_Data", "camalig.db"),
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        Pooling = true
    }.ToString();

    public async Task InitializeAsync(string? adminUsername, string? adminPassword, string? resetUsername, string? resetPassword)
    {
        Directory.CreateDirectory(_dataDirectory);
        await using var connection = await OpenConnectionAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                CREATE TABLE IF NOT EXISTS employees (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    full_name TEXT NOT NULL,
                    position TEXT NOT NULL,
                    department TEXT NOT NULL,
                    email TEXT,
                    card_uid TEXT COLLATE NOCASE,
                    status TEXT NOT NULL DEFAULT 'Active' CHECK (status IN ('Active', 'Inactive')),
                    created_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS users (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    username TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    password_salt BLOB NOT NULL,
                    password_hash BLOB NOT NULL,
                    role TEXT NOT NULL CHECK (role IN ('HR/Admin', 'Employee')),
                    employee_id INTEGER UNIQUE REFERENCES employees(id),
                    created_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS attendance (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    employee_id INTEGER NOT NULL REFERENCES employees(id),
                    work_date TEXT NOT NULL,
                    time_in TEXT NOT NULL,
                    time_out TEXT,
                    notes TEXT,
                    created_by INTEGER NOT NULL REFERENCES users(id),
                    created_at TEXT NOT NULL,
                    UNIQUE (employee_id, work_date)
                );
                CREATE TABLE IF NOT EXISTS kiosk_scan_cooldowns (
                    employee_id INTEGER PRIMARY KEY REFERENCES employees(id),
                    last_scan_utc_ticks INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS announcements (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    title TEXT NOT NULL,
                    body TEXT NOT NULL,
                    category TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS leave_requests (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    employee_id INTEGER NOT NULL REFERENCES employees(id),
                    leave_type TEXT NOT NULL,
                    start_date TEXT NOT NULL,
                    end_date TEXT NOT NULL,
                    reason TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'approved', 'rejected')),
                    created_at TEXT NOT NULL,
                    decided_by INTEGER REFERENCES users(id),
                    decided_at TEXT
                );
                CREATE TABLE IF NOT EXISTS audit_log (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id INTEGER NOT NULL REFERENCES users(id),
                    action TEXT NOT NULL,
                    entity_type TEXT NOT NULL,
                    entity_id TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_attendance_work_date ON attendance(work_date);
                CREATE INDEX IF NOT EXISTS ix_leave_status ON leave_requests(status);
                CREATE INDEX IF NOT EXISTS ix_audit_created_at ON audit_log(created_at);
                CREATE TRIGGER IF NOT EXISTS audit_log_no_update
                BEFORE UPDATE ON audit_log BEGIN SELECT RAISE(ABORT, 'Audit entries cannot be updated'); END;
                CREATE TRIGGER IF NOT EXISTS audit_log_no_delete
                BEFORE DELETE ON audit_log BEGIN SELECT RAISE(ABORT, 'Audit entries cannot be deleted'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }
        await EnsureCardUidColumnAsync(connection);

        await SeedDemoDataAsync(connection);
        var hasAdmin = await HasAdminAsync(connection);
        if (!hasAdmin && (adminUsername is not null || adminPassword is not null))
        {
            if (string.IsNullOrWhiteSpace(adminUsername) || string.IsNullOrWhiteSpace(adminPassword))
                throw new InvalidOperationException("Set both CAMALIG_BOOTSTRAP_ADMIN_USERNAME and CAMALIG_BOOTSTRAP_ADMIN_PASSWORD.");
            if (adminUsername.Length > 80 || adminPassword.Length < 14 || adminPassword.Length > 256)
                throw new InvalidOperationException("The bootstrap username must be at most 80 characters and password must be 14-256 characters.");

            var (salt, hash) = HashPassword(adminPassword);
            await using var createAdmin = connection.CreateCommand();
            createAdmin.CommandText = """
                INSERT INTO users (username, password_salt, password_hash, role, created_at)
                VALUES ($username, $salt, $hash, 'HR/Admin', $createdAt);
                """;
            createAdmin.Parameters.AddWithValue("$username", adminUsername.Trim());
            createAdmin.Parameters.AddWithValue("$salt", salt);
            createAdmin.Parameters.AddWithValue("$hash", hash);
            createAdmin.Parameters.AddWithValue("$createdAt", Now());
            await createAdmin.ExecuteNonQueryAsync();
            logger.LogInformation("The initial HR/Admin account was created from local environment configuration.");
        }

        if (resetUsername is not null || resetPassword is not null)
        {
            if (string.IsNullOrWhiteSpace(resetUsername) || string.IsNullOrWhiteSpace(resetPassword))
                throw new InvalidOperationException("Set both CAMALIG_RESET_ADMIN_USERNAME and CAMALIG_RESET_ADMIN_PASSWORD.");
            if (resetUsername.Length > 80 || resetPassword.Length < 14 || resetPassword.Length > 256)
                throw new InvalidOperationException("The reset username must be at most 80 characters and password must be 14-256 characters.");

            var (salt, hash) = HashPassword(resetPassword);
            using var transaction = connection.BeginTransaction();
            await using var reset = connection.CreateCommand();
            reset.Transaction = transaction;
            reset.CommandText = """
                UPDATE users
                SET password_salt = $salt, password_hash = $hash
                WHERE username = $username AND role = 'HR/Admin';
                """;
            reset.Parameters.AddWithValue("$salt", salt);
            reset.Parameters.AddWithValue("$hash", hash);
            reset.Parameters.AddWithValue("$username", resetUsername.Trim());
            if (await reset.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The specified HR/Admin account was not found; no password was changed.");

            await using var audit = connection.CreateCommand();
            audit.Transaction = transaction;
            audit.CommandText = """
                INSERT INTO audit_log (user_id, action, entity_type, entity_id, created_at)
                SELECT id, 'auth.password_reset', 'user', CAST(id AS TEXT), $createdAt
                FROM users WHERE username = $username AND role = 'HR/Admin';
                """;
            audit.Parameters.AddWithValue("$username", resetUsername.Trim());
            audit.Parameters.AddWithValue("$createdAt", Now());
            await audit.ExecuteNonQueryAsync();
            transaction.Commit();
            logger.LogInformation("The local HR/Admin password was reset from one-time environment configuration.");
        }
    }

    public async Task<bool> HasUsersAsync()
    {
        await using var connection = await OpenConnectionAsync();
        return await HasAdminAsync(connection);
    }

    public async Task<bool> VerifyLoginAsync(string? username, string? password)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length > 80 || string.IsNullOrEmpty(password) || password.Length > 256)
        {
            _ = Rfc2898DeriveBytes.Pbkdf2(password ?? "", new byte[16], PasswordIterations, HashAlgorithmName.SHA256, PasswordBytes);
            return false;
        }

        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT password_salt, password_hash FROM users WHERE username = $username;";
        command.Parameters.AddWithValue("$username", username.Trim());
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            _ = Rfc2898DeriveBytes.Pbkdf2(password, new byte[16], PasswordIterations, HashAlgorithmName.SHA256, PasswordBytes);
            return false;
        }

        var salt = (byte[])reader["password_salt"];
        var expected = (byte[])reader["password_hash"];
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, PasswordBytes);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public async Task<AppUser?> FindUserAsync(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
            return null;
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, username, role, employee_id FROM users WHERE username = $username;";
        command.Parameters.AddWithValue("$username", username.Trim());
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        return new AppUser(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3));
    }

    public async Task<object> GetDashboardAsync(int? employeeId)
    {
        await using var connection = await OpenConnectionAsync();
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var employees = employeeId.HasValue
            ? 1
            : await ScalarIntAsync(connection, "SELECT COUNT(*) FROM employees WHERE status = 'Active';");
        var attendance = employeeId.HasValue
            ? await ScalarIntAsync(connection, "SELECT COUNT(*) FROM attendance WHERE work_date = $today AND employee_id = $id;", ("$today", today), ("$id", employeeId.Value))
            : await ScalarIntAsync(connection, "SELECT COUNT(*) FROM attendance WHERE work_date = $today;", ("$today", today));
        var leave = employeeId.HasValue
            ? await ScalarIntAsync(connection, "SELECT COUNT(*) FROM leave_requests WHERE status = 'pending' AND employee_id = $id;", ("$id", employeeId.Value))
            : await ScalarIntAsync(connection, "SELECT COUNT(*) FROM leave_requests WHERE status = 'pending';");
        var announcements = await GetAnnouncementsAsync(connection);
        return new { employees, attendanceToday = attendance, pendingLeave = leave, announcements };
    }

    public async Task<IReadOnlyList<object>> GetAnnouncementsAsync()
    {
        await using var connection = await OpenConnectionAsync();
        return await GetAnnouncementsAsync(connection);
    }

    public async Task<IReadOnlyList<EmployeeRecord>> GetEmployeesAsync()
    {
        var records = new List<EmployeeRecord>();
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT e.id, e.full_name, e.position, e.department, e.email, e.status, e.card_uid IS NOT NULL
            FROM employees e ORDER BY e.full_name COLLATE NOCASE;
            """;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            records.Add(new EmployeeRecord(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetBoolean(6)));
        return records;
    }

    public async Task<int> CreateEmployeeAsync(EmployeeCreateRequest request, int actorId)
    {
        var cardUid = string.IsNullOrWhiteSpace(request.CardUid) ? null : request.CardUid.Trim();
        if (request.FullName.Length > 120 || request.Position.Length > 100 || request.Department.Length > 100
            || request.Username.Length > 80 || request.Email?.Length > 254 || cardUid?.Length > 128
            || cardUid?.Any(char.IsControl) == true)
            throw new InvalidOperationException("One or more fields exceed the allowed length.");

        var (salt, hash) = HashPassword(request.Password);
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();
        try
        {
            await using var employee = connection.CreateCommand();
            employee.Transaction = transaction;
            employee.CommandText = """
                INSERT INTO employees (full_name, position, department, email, card_uid, created_at)
                VALUES ($name, $position, $department, $email, $cardUid, $createdAt);
                SELECT last_insert_rowid();
                """;
            employee.Parameters.AddWithValue("$name", request.FullName.Trim());
            employee.Parameters.AddWithValue("$position", request.Position.Trim());
            employee.Parameters.AddWithValue("$department", request.Department.Trim());
            employee.Parameters.AddWithValue("$email", (object?)request.Email?.Trim() ?? DBNull.Value);
            employee.Parameters.AddWithValue("$cardUid", (object?)cardUid ?? DBNull.Value);
            employee.Parameters.AddWithValue("$createdAt", Now());
            var id = Convert.ToInt32(await employee.ExecuteScalarAsync());

            await using var account = connection.CreateCommand();
            account.Transaction = transaction;
            account.CommandText = """
                INSERT INTO users (username, password_salt, password_hash, role, employee_id, created_at)
                VALUES ($username, $salt, $hash, 'Employee', $employeeId, $createdAt);
                """;
            account.Parameters.AddWithValue("$username", request.Username.Trim());
            account.Parameters.AddWithValue("$salt", salt);
            account.Parameters.AddWithValue("$hash", hash);
            account.Parameters.AddWithValue("$employeeId", id);
            account.Parameters.AddWithValue("$createdAt", Now());
            await account.ExecuteNonQueryAsync();

            await InsertAuditAsync(connection, transaction, actorId, "employee.created", "employee", id.ToString());
            transaction.Commit();
            return id;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            transaction.Rollback();
            throw new InvalidOperationException("That username or RFID card is already assigned.", exception);
        }
    }

    public async Task<IReadOnlyList<AttendanceRecord>> GetAttendanceAsync(DateOnly month, int? employeeId)
    {
        var records = new List<AttendanceRecord>();
        var start = new DateOnly(month.Year, month.Month, 1).ToString("yyyy-MM-dd");
        var end = new DateOnly(month.Year, month.Month, 1).AddMonths(1).ToString("yyyy-MM-dd");
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.id, e.id, e.full_name, e.position, a.work_date, a.time_in, a.time_out, a.notes
            FROM attendance a JOIN employees e ON e.id = a.employee_id
            WHERE a.work_date >= $start AND a.work_date < $end
              AND ($employeeId IS NULL OR a.employee_id = $employeeId)
            ORDER BY a.work_date DESC, e.full_name COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$start", start);
        command.Parameters.AddWithValue("$end", end);
        command.Parameters.AddWithValue("$employeeId", (object?)employeeId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var inTime = TimeOnly.Parse(reader.GetString(5));
            var outText = reader.IsDBNull(6) ? null : reader.GetString(6);
            var hours = outText is null ? 0 : (TimeOnly.Parse(outText).ToTimeSpan() - inTime.ToTimeSpan()).TotalHours;
            records.Add(new AttendanceRecord(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), outText, Math.Round(hours, 2),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }
        return records;
    }

    public async Task<int> CreateAttendanceAsync(int employeeId, DateOnly workDate, TimeOnly timeIn, TimeOnly? timeOut, string? notes, int actorId)
    {
        if (notes?.Length > 300)
            throw new InvalidOperationException("Attendance notes must be 300 characters or fewer.");
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO attendance (employee_id, work_date, time_in, time_out, notes, created_by, created_at)
            SELECT e.id, $date, $timeIn, $timeOut, $notes, $actor, $createdAt
            FROM employees e WHERE e.id = $employeeId AND e.status = 'Active'
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$employeeId", employeeId);
        command.Parameters.AddWithValue("$date", workDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$timeIn", timeIn.ToString("HH:mm"));
        command.Parameters.AddWithValue("$timeOut", (object?)timeOut?.ToString("HH:mm") ?? DBNull.Value);
        command.Parameters.AddWithValue("$notes", (object?)notes?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("$actor", actorId);
        command.Parameters.AddWithValue("$createdAt", Now());
        try
        {
            var result = await command.ExecuteScalarAsync();
            if (result is null)
                throw new InvalidOperationException("Active employee record not found.");
            var id = Convert.ToInt32(result);
            await InsertAuditAsync(connection, transaction, actorId, "attendance.created", "attendance", id.ToString());
            transaction.Commit();
            return id;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            transaction.Rollback();
            throw new InvalidOperationException("An attendance record already exists for that employee and date.", exception);
        }
    }

    public async Task<AttendanceScanResult> RecordPublicAttendanceTapAsync(string cardUid)
    {
        // The current attendance/audit schema requires a user ID; distinguish this system action in the audit name.
        int actorId;
        await using (var connection = await OpenConnectionAsync())
            actorId = await ScalarIntAsync(connection,
                "SELECT COALESCE(MIN(id), 0) FROM users WHERE role = 'HR/Admin';");
        if (actorId == 0)
            throw new InvalidOperationException("The public attendance kiosk is not configured.");
        return await RecordAttendanceScanAsync(cardUid, null, actorId, publicKiosk: true);
    }

    public async Task<AttendanceScanResult> RecordAttendanceScanAsync(string cardUid, string? direction,
        int actorId, bool publicKiosk = false)
    {
        var now = DateTime.Now;
        var workDate = DateOnly.FromDateTime(now);
        var scanTime = TimeOnly.FromDateTime(now);
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();

        int employeeId;
        string employeeName;
        await using (var employee = connection.CreateCommand())
        {
            employee.Transaction = transaction;
            employee.CommandText = """
                SELECT id, full_name FROM employees
                WHERE card_uid = $cardUid AND status = 'Active';
                """;
            employee.Parameters.AddWithValue("$cardUid", cardUid);
            await using var reader = await employee.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("This card is not linked to an active employee.");
            employeeId = reader.GetInt32(0);
            employeeName = reader.GetString(1);
        }

        if (publicKiosk)
        {
            var nowUtcTicks = DateTime.UtcNow.Ticks;
            await using var cooldown = connection.CreateCommand();
            cooldown.Transaction = transaction;
            cooldown.CommandText = "SELECT last_scan_utc_ticks FROM kiosk_scan_cooldowns WHERE employee_id = $employeeId;";
            cooldown.Parameters.AddWithValue("$employeeId", employeeId);
            var previousScan = await cooldown.ExecuteScalarAsync();
            if (previousScan is not null
                && nowUtcTicks - Convert.ToInt64(previousScan) < TimeSpan.FromSeconds(10).Ticks)
                throw new InvalidOperationException("Wait before tapping this card again.");

            if (direction is null)
            {
                await using var previousAttendance = connection.CreateCommand();
                previousAttendance.Transaction = transaction;
                previousAttendance.CommandText = """
                    SELECT time_out FROM attendance
                    WHERE employee_id = $employeeId AND work_date = $workDate;
                    """;
                previousAttendance.Parameters.AddWithValue("$employeeId", employeeId);
                previousAttendance.Parameters.AddWithValue("$workDate", workDate.ToString("yyyy-MM-dd"));
                var previousTimeOut = await previousAttendance.ExecuteScalarAsync();
                direction = previousTimeOut is null ? "IN"
                    : previousTimeOut is DBNull ? "OUT"
                    : throw new InvalidOperationException("This employee already has a complete attendance record today.");
            }
        }

        if (direction is null)
            throw new InvalidOperationException("A scan direction is required.");

        int attendanceId;
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            if (direction == "IN")
            {
                command.CommandText = """
                    INSERT INTO attendance (employee_id, work_date, time_in, created_by, created_at)
                    VALUES ($employeeId, $workDate, $scanTime, $actorId, $createdAt)
                    RETURNING id;
                    """;
            }
            else
            {
                command.CommandText = """
                    UPDATE attendance SET time_out = $scanTime
                    WHERE employee_id = $employeeId AND work_date = $workDate
                      AND time_out IS NULL AND time_in < $scanTime
                    RETURNING id;
                    """;
            }
            command.Parameters.AddWithValue("$employeeId", employeeId);
            command.Parameters.AddWithValue("$workDate", workDate.ToString("yyyy-MM-dd"));
            command.Parameters.AddWithValue("$scanTime", scanTime.ToString("HH:mm"));
            if (direction == "IN")
            {
                command.Parameters.AddWithValue("$actorId", actorId);
                command.Parameters.AddWithValue("$createdAt", Now());
            }

            var result = await command.ExecuteScalarAsync();
            if (result is null)
                throw new InvalidOperationException(direction == "IN"
                    ? "This employee already has a time-in record for today."
                    : "No open time-in was found for today, or time-out must be later than time-in.");
            attendanceId = Convert.ToInt32(result);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19 && direction == "IN")
        {
            throw new InvalidOperationException("This employee already has a time-in record for today.", exception);
        }

        if (publicKiosk)
        {
            await using var cooldown = connection.CreateCommand();
            cooldown.Transaction = transaction;
            cooldown.CommandText = """
                INSERT INTO kiosk_scan_cooldowns (employee_id, last_scan_utc_ticks)
                VALUES ($employeeId, $scanTicks)
                ON CONFLICT(employee_id) DO UPDATE SET last_scan_utc_ticks = excluded.last_scan_utc_ticks;
                """;
            cooldown.Parameters.AddWithValue("$employeeId", employeeId);
            cooldown.Parameters.AddWithValue("$scanTicks", DateTime.UtcNow.Ticks);
            await cooldown.ExecuteNonQueryAsync();
        }

        var action = publicKiosk
            ? $"attendance.public_kiosk_{direction.ToLowerInvariant()}"
            : $"attendance.scan_{direction.ToLowerInvariant()}";
        await InsertAuditAsync(connection, transaction, actorId, action, "attendance", attendanceId.ToString());
        transaction.Commit();
        return new AttendanceScanResult(employeeName, direction, workDate.ToString("yyyy-MM-dd"), scanTime.ToString("HH:mm"));
    }

    public async Task<bool> UpdateAttendanceAsync(int id, TimeOnly timeIn, TimeOnly? timeOut, string? notes, int actorId)
    {
        if (notes?.Length > 300)
            throw new InvalidOperationException("Attendance notes must be 300 characters or fewer.");
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE attendance SET time_in = $timeIn, time_out = $timeOut, notes = $notes
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$timeIn", timeIn.ToString("HH:mm"));
        command.Parameters.AddWithValue("$timeOut", (object?)timeOut?.ToString("HH:mm") ?? DBNull.Value);
        command.Parameters.AddWithValue("$notes", (object?)notes?.Trim() ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        var changed = await command.ExecuteNonQueryAsync();
        if (changed > 0)
            await InsertAuditAsync(connection, transaction, actorId, "attendance.updated", "attendance", id.ToString());
        transaction.Commit();
        return changed > 0;
    }

    public async Task<IReadOnlyList<LeaveRecord>> GetLeaveRequestsAsync(int? employeeId)
    {
        var records = new List<LeaveRecord>();
        await using var connection = await OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT l.id, e.id, e.full_name, l.leave_type, l.start_date, l.end_date, l.reason, l.status
            FROM leave_requests l JOIN employees e ON e.id = l.employee_id
            WHERE ($employeeId IS NULL OR l.employee_id = $employeeId)
            ORDER BY CASE l.status WHEN 'pending' THEN 0 ELSE 1 END, l.created_at DESC;
            """;
        command.Parameters.AddWithValue("$employeeId", (object?)employeeId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            records.Add(new LeaveRecord(reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        return records;
    }

    public async Task<int> CreateLeaveRequestAsync(int employeeId, DateOnly start, DateOnly end, string leaveType, string reason, int actorId)
    {
        var allowedTypes = new[] { "Annual", "Sick", "Personal", "Other" };
        if (!allowedTypes.Contains(leaveType, StringComparer.Ordinal))
            throw new InvalidOperationException("Leave type must be Annual, Sick, Personal, or Other.");
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO leave_requests (employee_id, leave_type, start_date, end_date, reason, created_at)
            SELECT e.id, $type, $start, $end, $reason, $createdAt
            FROM employees e WHERE e.id = $employeeId AND e.status = 'Active'
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$employeeId", employeeId);
        command.Parameters.AddWithValue("$type", leaveType);
        command.Parameters.AddWithValue("$start", start.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$end", end.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$reason", reason.Trim());
        command.Parameters.AddWithValue("$createdAt", Now());
        var result = await command.ExecuteScalarAsync();
        if (result is null)
            throw new InvalidOperationException("Active employee record not found.");
        var id = Convert.ToInt32(result);
        await InsertAuditAsync(connection, transaction, actorId, "leave.requested", "leave_request", id.ToString());
        transaction.Commit();
        return id;
    }

    public async Task<bool> DecideLeaveRequestAsync(int id, string status, int actorId)
    {
        await using var connection = await OpenConnectionAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE leave_requests SET status = $status, decided_by = $actor, decided_at = $decidedAt
            WHERE id = $id AND status = 'pending';
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$actor", actorId);
        command.Parameters.AddWithValue("$decidedAt", Now());
        command.Parameters.AddWithValue("$id", id);
        var changed = await command.ExecuteNonQueryAsync();
        if (changed > 0)
            await InsertAuditAsync(connection, transaction, actorId, $"leave.{status}", "leave_request", id.ToString());
        transaction.Commit();
        return changed > 0;
    }

    public async Task WriteAuditAsync(int userId, string action, string entityType, string entityId)
    {
        await using var connection = await OpenConnectionAsync();
        await InsertAuditAsync(connection, null, userId, action, entityType, entityId);
    }

    public async Task CreateBackupAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var backupDirectory = Path.Combine(_dataDirectory, "backups");
        Directory.CreateDirectory(backupDirectory);
        var backupPath = Path.Combine(backupDirectory, $"camalig-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db");
        await using (var source = await OpenConnectionAsync())
        await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString()))
        {
            await destination.OpenAsync(cancellationToken);
            source.BackupDatabase(destination);
        }

        foreach (var oldBackup in new DirectoryInfo(backupDirectory).GetFiles("camalig-*.db")
                     .OrderByDescending(file => file.CreationTimeUtc).Skip(14))
            oldBackup.Delete();
        logger.LogInformation("Created local database backup at {BackupPath}.", backupPath);
    }

    private async Task SeedDemoDataAsync(SqliteConnection connection)
    {
        if (await ScalarIntAsync(connection, "SELECT COUNT(*) FROM employees;") == 0)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO employees (full_name, position, department, email, created_at) VALUES
                ('Mara Villanueva', 'Instructor', 'Academic Affairs', 'mara.demo@example.invalid', $createdAt),
                ('Tomas Dela Cruz', 'Administrative Assistant', 'Administration', 'tomas.demo@example.invalid', $createdAt),
                ('Lia Reyes', 'Records Clerk', 'Records Office', 'lia.demo@example.invalid', $createdAt);
                """;
            command.Parameters.AddWithValue("$createdAt", Now());
            await command.ExecuteNonQueryAsync();
        }

        if (await ScalarIntAsync(connection, "SELECT COUNT(*) FROM announcements;") == 0)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO announcements (title, body, category, created_at) VALUES
                ('Welcome to the staff demo', 'This sample workspace uses fictional records only. Replace demo content after HR review.', 'Announcement', $createdAt),
                ('DTR policy review pending', 'Work schedules, overtime, leave rules, and the final DTR format must be confirmed by HR before operational use.', 'Reminder', $createdAt);
                """;
            command.Parameters.AddWithValue("$createdAt", Now());
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<IReadOnlyList<object>> GetAnnouncementsAsync(SqliteConnection connection)
    {
        var items = new List<object>();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, title, body, category, created_at FROM announcements ORDER BY id DESC LIMIT 20;";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            items.Add(new { id = reader.GetInt32(0), title = reader.GetString(1), body = reader.GetString(2), category = reader.GetString(3), createdAt = reader.GetString(4) });
        return items;
    }

    private static async Task<bool> HasAdminAsync(SqliteConnection connection) =>
        await ScalarIntAsync(connection, "SELECT COUNT(*) FROM users WHERE role = 'HR/Admin';") > 0;

    private static async Task EnsureCardUidColumnAsync(SqliteConnection connection)
    {
        var hasCardUid = false;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(employees);";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.GetString(1).Equals("card_uid", StringComparison.OrdinalIgnoreCase))
                {
                    hasCardUid = true;
                    break;
                }
            }
        }

        if (!hasCardUid)
        {
            await using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE employees ADD COLUMN card_uid TEXT COLLATE NOCASE;";
            await alter.ExecuteNonQueryAsync();
        }

        await using var index = connection.CreateCommand();
        index.CommandText = "CREATE UNIQUE INDEX IF NOT EXISTS ux_employees_card_uid ON employees(card_uid COLLATE NOCASE) WHERE card_uid IS NOT NULL;";
        await index.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarIntAsync(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task InsertAuditAsync(SqliteConnection connection, SqliteTransaction? transaction,
        int userId, string action, string entityType, string entityId)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO audit_log (user_id, action, entity_type, entity_id, created_at)
            VALUES ($userId, $action, $entityType, $entityId, $createdAt);
            """;
        command.Parameters.AddWithValue("$userId", userId);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$entityType", entityType);
        command.Parameters.AddWithValue("$entityId", entityId);
        command.Parameters.AddWithValue("$createdAt", Now());
        await command.ExecuteNonQueryAsync();
    }

    private async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static (byte[] Salt, byte[] Hash) HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, PasswordIterations, HashAlgorithmName.SHA256, PasswordBytes);
        return (salt, hash);
    }

    private static string Now() => DateTimeOffset.Now.ToString("O");
}
