using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Camalig;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<AppDatabase>();
builder.Services.AddHostedService<DatabaseBackupService>();
builder.Services.AddProblemDetails();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "__Host-Camalig.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.Path = "/";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.LoginPath = "/"; // API responses below are JSON, not redirects.
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return context.Response.WriteAsJsonAsync(new { error = "Authentication required." });
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsJsonAsync(new { error = "You do not have permission for this action." });
        };
    });
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("HrOnly", policy => policy.RequireRole("HR/Admin"));
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("api", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("public-scan", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

var app = builder.Build();
var database = app.Services.GetRequiredService<AppDatabase>();
await database.InitializeAsync(
    app.Configuration["CAMALIG_BOOTSTRAP_ADMIN_USERNAME"],
    app.Configuration["CAMALIG_BOOTSTRAP_ADMIN_PASSWORD"],
    app.Configuration["CAMALIG_RESET_ADMIN_USERNAME"],
    app.Configuration["CAMALIG_RESET_ADMIN_PASSWORD"]);
if (app.Configuration["CAMALIG_RESET_ADMIN_USERNAME"] is not null
    || app.Configuration["CAMALIG_RESET_ADMIN_PASSWORD"] is not null)
{
    app.Configuration["CAMALIG_RESET_ADMIN_USERNAME"] = null;
    app.Configuration["CAMALIG_RESET_ADMIN_PASSWORD"] = null;
    Environment.SetEnvironmentVariable("CAMALIG_RESET_ADMIN_USERNAME", null);
    Environment.SetEnvironmentVariable("CAMALIG_RESET_ADMIN_PASSWORD", null);
}

app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
    if (exception is BadHttpRequestException badRequest)
    {
        context.Response.StatusCode = badRequest.StatusCode;
        await context.Response.WriteAsJsonAsync(new { error = badRequest.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? "Request body is too large."
            : "Request body is invalid." });
        return;
    }

    await Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
        title: "An unexpected error occurred.").ExecuteAsync(context);
}));
app.UseHttpsRedirection();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; base-uri 'self'; object-src 'none'; frame-ancestors 'none'; form-action 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'";
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.Use(async (context, next) =>
{
    var method = context.Request.Method;
    var isMutation = HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
        || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);
    if (context.Request.Path.StartsWithSegments("/api")
        && isMutation
        && !context.Request.Path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase)
        && context.User.Identity?.IsAuthenticated == true)
    {
        var expected = context.User.FindFirstValue("csrf");
        var supplied = context.Request.Headers["X-CSRF-TOKEN"].ToString();
        if (string.IsNullOrEmpty(expected)
            || string.IsNullOrEmpty(supplied)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid request token." });
            return;
        }
    }

    await next();
});

app.MapGet("/api/setup-state", async (AppDatabase db) =>
    Results.Ok(new { configured = await db.HasUsersAsync() }));

app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext context, AppDatabase db) =>
{
    if (!await db.VerifyLoginAsync(request.Username, request.Password))
        return Results.Unauthorized();

    var user = await db.FindUserAsync(request.Username);
    if (user is null)
        return Results.Unauthorized();

    var csrf = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.Username),
        new(ClaimTypes.Role, user.Role),
        new("csrf", csrf)
    };
    if (user.EmployeeId.HasValue)
        claims.Add(new Claim("employeeId", user.EmployeeId.Value.ToString()));

    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)),
        new AuthenticationProperties { IsPersistent = false, AllowRefresh = true });

    await db.WriteAuditAsync(user.Id, "auth.login", "user", user.Id.ToString());
    return Results.Ok(new { user = new { user.Username, user.Role }, csrf });
}).RequireRateLimiting("login");

app.MapPost("/api/auth/logout", async (HttpContext context, AppDatabase db) =>
{
    var userId = int.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    await db.WriteAuditAsync(userId, "auth.logout", "user", userId.ToString());
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
}).RequireAuthorization();

app.MapGet("/api/auth/me", (ClaimsPrincipal user) =>
{
    var employeeId = user.FindFirstValue("employeeId");
    return Results.Ok(new
    {
        username = user.Identity?.Name,
        role = user.FindFirstValue(ClaimTypes.Role),
        employeeId = employeeId is null ? (int?)null : int.Parse(employeeId),
        csrf = user.FindFirstValue("csrf")
    });
}).RequireAuthorization();

app.MapGet("/api/dashboard", async (ClaimsPrincipal user, AppDatabase db) =>
{
    var isHr = user.IsInRole("HR/Admin");
    var employeeId = isHr ? (int?)null : GetEmployeeId(user);
    return Results.Ok(await db.GetDashboardAsync(employeeId));
}).RequireAuthorization();

app.MapGet("/api/announcements", async (AppDatabase db) =>
    Results.Ok(await db.GetAnnouncementsAsync())).RequireAuthorization();

app.MapGet("/api/employees", async (AppDatabase db) =>
    Results.Ok(await db.GetEmployeesAsync())).RequireAuthorization("HrOnly");

app.MapPost("/api/employees", async (EmployeeCreateRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    if (string.IsNullOrWhiteSpace(request.FullName) || string.IsNullOrWhiteSpace(request.Position)
        || string.IsNullOrWhiteSpace(request.Department))
        return Results.BadRequest(new { error = "Name, position, and department are required." });
    if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password)
        || request.Password.Length < 14 || request.Password.Length > 256)
        return Results.BadRequest(new { error = "A username and a password of 14-256 characters are required." });
    if (!string.IsNullOrWhiteSpace(request.Email) && !System.Net.Mail.MailAddress.TryCreate(request.Email, out _))
        return Results.BadRequest(new { error = "Enter a valid email address." });
    if (request.CardUid?.Trim().Length > 128 || request.CardUid?.Any(char.IsControl) == true)
        return Results.BadRequest(new { error = "RFID card value must be 128 characters or fewer and contain no control characters." });

    try
    {
        var id = await db.CreateEmployeeAsync(request, CurrentUserId(user));
        return Results.Created($"/api/employees/{id}", new { id });
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
}).RequireAuthorization("HrOnly");

app.MapPost("/api/attendance/scan", async (AttendanceScanRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    var cardUid = request.CardUid?.Trim();
    var direction = request.Direction?.Trim().ToUpperInvariant();
    if (string.IsNullOrWhiteSpace(cardUid) || cardUid.Length > 128 || cardUid.Any(char.IsControl))
        return Results.BadRequest(new { error = "Scan a valid RFID card value." });
    if (direction is not ("IN" or "OUT"))
        return Results.BadRequest(new { error = "Choose IN or OUT before scanning." });

    try
    {
        return Results.Ok(await db.RecordAttendanceScanAsync(cardUid, direction, CurrentUserId(user)));
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
}).RequireAuthorization("HrOnly");

app.MapPost("/api/public/attendance/tap", async (AttendanceTapRequest request, AppDatabase db) =>
{
    var cardUid = request.CardUid?.Trim();
    if (string.IsNullOrWhiteSpace(cardUid) || cardUid.Length > 128 || cardUid.Any(char.IsControl))
        return Results.BadRequest(new { error = "Scan a valid RFID card value." });

    try
    {
        var result = await db.RecordPublicAttendanceTapAsync(cardUid);
        return Results.Ok(new { result.Direction, result.WorkDate, result.ScanTime });
    }
    catch (InvalidOperationException)
    {
        return Results.Conflict(new { error = "Tap not recorded. Wait a few seconds and try once, or contact HR." });
    }
}).RequireRateLimiting("public-scan");

app.MapGet("/api/attendance", async (string? month, ClaimsPrincipal user, AppDatabase db) =>
{
    var selectedMonth = DateOnly.TryParseExact(month, "yyyy-MM", out var parsed)
        ? parsed
        : new DateOnly(DateTime.Now.Year, DateTime.Now.Month, 1);
    if (month is not null && !DateOnly.TryParseExact(month, "yyyy-MM", out _))
        return Results.BadRequest(new { error = "Month must use YYYY-MM format." });
    var employeeId = user.IsInRole("HR/Admin") ? (int?)null : GetEmployeeId(user);
    if (employeeId is null && !user.IsInRole("HR/Admin"))
        return Results.Forbid();
    return Results.Ok(await db.GetAttendanceAsync(selectedMonth, employeeId));
}).RequireAuthorization();

app.MapPost("/api/attendance", async (AttendanceCreateRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    if (!DateOnly.TryParseExact(request.WorkDate, "yyyy-MM-dd", out var workDate)
        || !TimeOnly.TryParseExact(request.TimeIn, "HH:mm", out var timeIn))
        return Results.BadRequest(new { error = "Date and time-in must use YYYY-MM-DD and HH:mm formats." });
    TimeOnly? timeOut = null;
    if (!string.IsNullOrWhiteSpace(request.TimeOut))
    {
        if (!TimeOnly.TryParseExact(request.TimeOut, "HH:mm", out var parsedOut) || parsedOut <= timeIn)
            return Results.BadRequest(new { error = "Time-out must be later than time-in and use HH:mm format." });
        timeOut = parsedOut;
    }
    if (workDate > DateOnly.FromDateTime(DateTime.Now.AddDays(1)))
        return Results.BadRequest(new { error = "Attendance cannot be entered that far in the future." });

    try
    {
        var id = await db.CreateAttendanceAsync(request.EmployeeId, workDate, timeIn, timeOut, request.Notes, CurrentUserId(user));
        return Results.Created($"/api/attendance/{id}", new { id });
    }
    catch (InvalidOperationException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
}).RequireAuthorization("HrOnly");

app.MapPut("/api/attendance/{id:int}", async (int id, AttendanceUpdateRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    if (!TimeOnly.TryParseExact(request.TimeIn, "HH:mm", out var timeIn))
        return Results.BadRequest(new { error = "Time-in must use HH:mm format." });
    TimeOnly? timeOut = null;
    if (!string.IsNullOrWhiteSpace(request.TimeOut))
    {
        if (!TimeOnly.TryParseExact(request.TimeOut, "HH:mm", out var parsedOut) || parsedOut <= timeIn)
            return Results.BadRequest(new { error = "Time-out must be later than time-in and use HH:mm format." });
        timeOut = parsedOut;
    }

    try
    {
        var changed = await db.UpdateAttendanceAsync(id, timeIn, timeOut, request.Notes, CurrentUserId(user));
        return changed ? Results.NoContent() : Results.NotFound(new { error = "Attendance record not found." });
    }
    catch (InvalidOperationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
}).RequireAuthorization("HrOnly");

app.MapGet("/api/leave", async (ClaimsPrincipal user, AppDatabase db) =>
{
    var employeeId = user.IsInRole("HR/Admin") ? (int?)null : GetEmployeeId(user);
    if (employeeId is null && !user.IsInRole("HR/Admin"))
        return Results.Forbid();
    return Results.Ok(await db.GetLeaveRequestsAsync(employeeId));
}).RequireAuthorization();

app.MapPost("/api/leave", async (LeaveCreateRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    var employeeId = GetEmployeeId(user);
    if (employeeId is null)
        return Results.BadRequest(new { error = "Employee account is not linked to an employee record." });
    if (!DateOnly.TryParseExact(request.StartDate, "yyyy-MM-dd", out var start)
        || !DateOnly.TryParseExact(request.EndDate, "yyyy-MM-dd", out var end)
        || end < start || end < DateOnly.FromDateTime(DateTime.Now)
        || string.IsNullOrWhiteSpace(request.LeaveType)
        || !new[] { "Annual", "Sick", "Personal", "Other" }.Contains(request.LeaveType, StringComparer.Ordinal)
        || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
        return Results.BadRequest(new { error = "Provide a valid future date range and a reason of at most 500 characters." });
    try
    {
        var id = await db.CreateLeaveRequestAsync(employeeId.Value, start, end, request.LeaveType, request.Reason, CurrentUserId(user));
        return Results.Created($"/api/leave/{id}", new { id });
    }
    catch (InvalidOperationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
}).RequireAuthorization();

app.MapPost("/api/leave/{id:int}/decision", async (int id, LeaveDecisionRequest request, ClaimsPrincipal user, AppDatabase db) =>
{
    if (request.Status is not ("approved" or "rejected"))
        return Results.BadRequest(new { error = "Decision must be approved or rejected." });
    var changed = await db.DecideLeaveRequestAsync(id, request.Status, CurrentUserId(user));
    return changed ? Results.NoContent() : Results.NotFound(new { error = "Pending leave request not found." });
}).RequireAuthorization("HrOnly");

app.MapGet("/api/reports/dtr.csv", async (string? month, AppDatabase db) =>
{
    if (!DateOnly.TryParseExact(month, "yyyy-MM", out var selectedMonth))
        return Results.BadRequest(new { error = "Month must use YYYY-MM format." });
    var rows = await db.GetAttendanceAsync(selectedMonth, null);
    var csv = new StringBuilder("Employee,Position,Date,Time In,Time Out,Hours,Notes\r\n");
    foreach (var row in rows)
    {
        var cells = new[]
        {
            row.EmployeeName, row.Position, row.WorkDate, row.TimeIn, row.TimeOut ?? "",
            row.Hours.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), row.Notes ?? ""
        };
        csv.AppendLine(string.Join(",", cells.Select(CsvCell)));
    }
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"dtr-{selectedMonth:yyyy-MM}.csv");
}).RequireAuthorization("HrOnly");

app.MapFallback("/api/{**path}", () => Results.NotFound(new { error = "API endpoint not found." }));
app.MapFallbackToFile("index.html");
app.Run();

static string CsvCell(string value)
{
    var safe = value.TrimStart() is { Length: > 0 } && "=+-@".Contains(value.TrimStart()[0])
        ? "'" + value
        : value;
    return "\"" + safe.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ") + "\"";
}
static int CurrentUserId(ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
static int? GetEmployeeId(ClaimsPrincipal user) =>
    int.TryParse(user.FindFirstValue("employeeId"), out var employeeId) ? employeeId : null;

public partial class Program { }
