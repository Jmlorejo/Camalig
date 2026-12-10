# Camalig Staff Records & DTR

A local-first demo for Camalig Community College, based on the layout and project scope in `reference/`. It covers a public RFID attendance landing page, authenticated staff pages, employee profiles, HR attendance corrections, a provisional DTR view and CSV export, leave requests and decisions, announcements, cookie-based sign-in, and local SQLite storage.

**This is not approved for real personnel data, payroll, or official DTR use.** The seed profiles are fictional. HR rules, privacy requirements, and deployment controls must be approved before any pilot with real records.

## Run locally (Windows)

1. Install the **.NET 10 SDK**. For a per-user install under `.dotnet`, select its executable explicitly so an older system runtime cannot take precedence. Run all setup commands in the same PowerShell window:

   ```powershell
   $dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
   if (-not (Test-Path -LiteralPath $dotnet)) { throw "Install the .NET 10 SDK or update `$dotnet to its location." }
   & $dotnet --list-sdks
   & $dotnet dev-certs https --trust
   ```

2. Configure the first HR/Admin account. Use a unique passphrase of at least 14 characters; do not commit or share it:

   ```powershell
   $env:CAMALIG_BOOTSTRAP_ADMIN_USERNAME = "hr.admin"
   $secret = Read-Host "Enter a unique bootstrap passphrase" -AsSecureString
   $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
   try {
     $env:CAMALIG_BOOTSTRAP_ADMIN_PASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
   } finally {
     [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
   }
   ```

3. Start the app:

   ```powershell
   & $dotnet run --launch-profile Camalig
   ```

   Open `https://localhost:7060`. The first run restores the SQLite dependency and creates fictional sample employees and announcements. The bootstrap account is created only when the database has no HR/Admin account. After stopping the app, clear the password from the current shell:

   ```powershell
   Remove-Item Env:CAMALIG_BOOTSTRAP_ADMIN_PASSWORD
   ```

4. The public landing page is available without signing in for RFID attendance. Use **Staff sign in** to open the authenticated workspace. HR/Admin can add employee profiles, link cards, view staff data, correct attendance, approve/reject leave, and export a monthly CSV. Employee accounts can view their own attendance and submit leave requests. **Account management** is a placeholder; account changes are not implemented.

## Optional USB RFID keyboard-wedge reader

The public landing page supports generic USB readers that behave like a keyboard and type a card's value into the focused field. This is not a vendor-specific integration; the app does not detect, configure, or communicate directly with the reader.

1. As HR/Admin, open **Employees**. Focus the optional **RFID card** field, tap a card, and create the employee account. The reader must enter the same stable value on every tap. The app stores the value for attendance matching and only displays linked/unlinked status in the directory.
2. On the public landing page, tap the registered card once; the kiosk submits automatically when the USB reader finishes typing. The first successful tap records IN and the next successful tap records OUT. Wait 10 seconds between taps. After a completed pair, further taps are rejected until HR corrects the record. The public response does not reveal the employee's name. Unknown or inactive cards and invalid/duplicate punches receive a generic error.
3. Check **DTR & attendance** after staff sign-in to review the record. HR/Admin can use the existing manual attendance correction flow if a scan needs correction.

The kiosk scan API is intentionally unauthenticated and rate-limited to 30 requests per minute per IP, in addition to the general API limit. **The host/firewall must restrict the site to the secured campus kiosk/LAN; do not expose this endpoint to the public internet.** The server records local date/time to the minute and allows one IN and one OUT per employee per local calendar day; OUT must be in a later minute than IN. Successful taps are throttled for 10 seconds per employee to reduce accidental repeat scans. Overnight shifts, multiple shifts, breaks, and multiple punch pairs are not supported. RFID-only matching is low assurance: a card value can be copied or replayed and is not proof of identity or an access-control credential. Test with fictional records and your reader before any real pilot. Vendor/network readers, mobile NFC, and automatic reader health monitoring are not included.

## Reset a forgotten local HR/Admin password

This resets only the named HR/Admin account and preserves the local database. Stop the running app with `Ctrl+C`, then in the same PowerShell window set the account and a new unique 14+ character passphrase:

```powershell
$env:CAMALIG_RESET_ADMIN_USERNAME = "hr.admin"
$secret = Read-Host "Enter a new unique passphrase" -AsSecureString
$pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
try {
  $env:CAMALIG_RESET_ADMIN_PASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer)
} finally {
  [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer)
}
& $dotnet run --launch-profile Camalig
```

The app applies the reset at startup, records it in the audit log, and clears the reset values from its own process. After stopping the app, clear the reset values from PowerShell with `Remove-Item Env:CAMALIG_RESET_ADMIN_USERNAME,Env:CAMALIG_RESET_ADMIN_PASSWORD`.

The application binds to localhost by default. `App_Data/camalig.db` contains local application data and should not be committed. Daily database backups are written under `App_Data/backups` with the latest 14 retained. Test a restore procedure on a separate machine before relying on backups.

## Included safeguards

- Passwords are stored as salted PBKDF2 hashes; there is no public registration or demo password.
- Authentication uses an 8-hour, non-persistent, `HttpOnly`, `Secure`, `SameSite=Strict` cookie. All app pages and API calls must use HTTPS.
- Unsafe authenticated API requests require a per-session request token. Cross-origin access is not enabled.
- Rate limits: five sign-in attempts per IP per ten minutes, 120 general API requests per IP per minute, and 30 public RFID scan requests per IP per minute.
- API authorization separates HR/Admin from Employee access. Employee accounts are linked to one employee profile.
- Inputs are parameterized in SQLite; rendered user-controlled values are HTML-escaped. CSV values are quoted and formula-prefixed cells are neutralized.
- An append-only application audit table records account sessions, profile creation, attendance creation (including whether a scan came from the public kiosk), leave requests, and decisions. Public kiosk actions currently use the first configured HR/Admin account as the required database audit actor; a dedicated kiosk identity is needed before production use.
- App-level daily SQLite backups are retained locally; the operator remains responsible for disk protection, off-device backup, and restore testing.
- No student records or cloud dependency is included. The public page is only intended for the secured campus kiosk/LAN. Only generic USB keyboard-wedge card entry is supported; vendor/network reader and mobile NFC integrations are not included.

## Demo assumptions and remaining work

- Attendance can be entered manually by HR or with the public generic USB keyboard-wedge kiosk. Firewall/LAN restrictions are an operator responsibility; the reader must type a stable card value. A vendor adapter and Android NFC workflow are not included.
- The displayed hours are gross elapsed time between time-in and time-out; breaks, schedules, overtime, grace periods, and rounding are not calculated.
- Leave categories and request fields are placeholders. Balances, entitlements, approval rules, and DTR/report layouts require HR approval.
- Self-service password changes, account creation/deactivation, employee profile editing, multi-day/multiple-punch shifts, and formal report sign-off are not implemented. Account management is currently a UI placeholder.
- Before a LAN pilot, the college/HR/DPO should confirm data fields, lawful processing basis, privacy notice, access/retention and incident procedures, and approved DTR/leave rules. IT should provide a trusted HTTPS certificate, restrict all app access and the anonymous scan endpoint to the campus LAN/firewall, protect the host and SQLite files, and verify backups. Add a dedicated attendance-only identity and a stronger card verification method before using it for official attendance.
- Follow the project references' two-week parallel run alongside existing records and obtain stakeholder authorization before cutover.

## Project checks

```powershell
& $dotnet build
```
