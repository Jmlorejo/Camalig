const state = {
  user: null,
  csrf: "",
  page: "home",
  month: localToday().slice(0, 7),
  editingAttendance: null,
  scanDirection: "IN",
  lastScan: null,
  publicScanTimer: null,
  publicScanInProgress: false
};

const main = document.querySelector("#main-content");
const loginScreen = document.querySelector("#login-screen");
const publicScreen = document.querySelector("#public-screen");
const appShell = document.querySelector("#app-shell");
const toastElement = document.querySelector("#toast");

function localToday() {
  const date = new Date();
  date.setMinutes(date.getMinutes() - date.getTimezoneOffset());
  return date.toISOString().slice(0, 10);
}

const esc = (value) => String(value ?? "").replace(/[&<>"']/g, (character) => ({
  "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
})[character]);

async function api(path, options = {}) {
  const headers = new Headers(options.headers || {});
  if (options.body && !headers.has("Content-Type")) headers.set("Content-Type", "application/json");
  if (options.method && options.method !== "GET" && options.method !== "HEAD" && state.csrf) {
    headers.set("X-CSRF-TOKEN", state.csrf);
  }
  const response = await fetch(path, { ...options, headers, credentials: "same-origin" });
  if (response.status === 401 && !path.includes("/auth/login")) {
    if (path !== "/api/auth/me") showLogin();
    throw new Error("Your session has ended. Please sign in again.");
  }
  if (!response.ok) {
    let message = `Request failed (${response.status}).`;
    try {
      const payload = await response.json();
      message = payload.error || payload.title || message;
    } catch { /* Keep the status message for empty responses. */ }
    throw new Error(message);
  }
  if (response.status === 204) return null;
  const type = response.headers.get("content-type") || "";
  return type.includes("application/json") ? response.json() : response;
}

function showPublicLanding() {
  state.user = null;
  state.csrf = "";
  window.clearTimeout(state.publicScanTimer);
  state.publicScanTimer = null;
  appShell.hidden = true;
  loginScreen.hidden = true;
  publicScreen.hidden = false;
  document.querySelector("#public-scan-form").reset();
  document.querySelector("#public-scan-message").textContent = "";
  document.querySelector("#public-scan-card").focus({ preventScroll: true });
}

function showLogin() {
  state.user = null;
  state.csrf = "";
  window.clearTimeout(state.publicScanTimer);
  state.publicScanTimer = null;
  document.querySelector("#public-scan-form").reset();
  appShell.hidden = true;
  publicScreen.hidden = true;
  loginScreen.hidden = false;
  document.querySelector("#login-error").textContent = "";
  document.querySelector("#login-form").reset();
}

function showApp(user) {
  state.user = user;
  publicScreen.hidden = true;
  loginScreen.hidden = true;
  appShell.hidden = false;
  document.querySelector("#user-badge").textContent = `${user.username} · ${user.role}`;
  document.querySelectorAll("[data-role]").forEach((item) => {
    item.hidden = user.role !== item.dataset.role;
  });
  renderPage();
}

function showToast(message, isError = false) {
  toastElement.textContent = message;
  toastElement.style.background = isError ? "#9e3434" : "";
  toastElement.classList.add("show");
  window.clearTimeout(showToast.timeout);
  showToast.timeout = window.setTimeout(() => toastElement.classList.remove("show"), 3200);
}

function dateLabel(value, options = { month: "short", day: "numeric", year: "numeric" }) {
  const date = new Date(`${value}T12:00:00`);
  return Number.isNaN(date.valueOf()) ? esc(value) : date.toLocaleDateString(undefined, options);
}

function statusPill(status) {
  const style = status === "approved" || status === "Active" ? "green"
    : status === "pending" ? "amber" : status === "rejected" || status === "Inactive" ? "gray" : "";
  const label = status ? status[0].toUpperCase() + status.slice(1) : "—";
  return `<span class="pill ${style}">${esc(label)}</span>`;
}

function pageHeading(title, description, actions = "") {
  return `<div class="page-heading"><div><p class="eyebrow">STAFF WORKSPACE</p><h1>${title}</h1><p class="muted">${description}</p></div><div class="heading-actions">${actions}</div></div>`;
}

async function renderPage() {
  document.querySelector("#sidebar").classList.remove("open");
  document.querySelectorAll(".nav-item[data-page]").forEach((item) => {
    item.classList.toggle("active", item.dataset.page === state.page);
  });
  const titles = {
    home: "Overview", announcements: "Announcements", attendance: "DTR & attendance",
    scanner: "Scan kiosk", employees: "Employees", leave: "Leave requests", calendar: "Calendar",
    account: "Account management", settings: "Setup & security"
  };
  document.querySelector("#page-title").textContent = titles[state.page] || "Overview";
  main.innerHTML = `<div class="empty-state">Loading your workspace…</div>`;

  try {
    switch (state.page) {
      case "announcements": await renderAnnouncements(); break;
      case "attendance": await renderAttendance(); break;
      case "scanner": renderScanner(); break;
      case "employees": await renderEmployees(); break;
      case "leave": await renderLeave(); break;
      case "calendar": await renderCalendar(); break;
      case "account": renderAccountManagement(); break;
      case "settings": renderSettings(); break;
      default: await renderHome();
    }
    main.focus({ preventScroll: true });
    if (state.page === "scanner") document.querySelector("#scan-card")?.focus({ preventScroll: true });
  } catch (error) {
    main.innerHTML = `<div class="notice notice-warn">${esc(error.message)}</div>`;
  }
}

async function renderHome() {
  const dashboard = await api("/api/dashboard");
  const isHr = state.user.role === "HR/Admin";
  const cards = [
    isHr ? ["♙", "Employees", dashboard.employees, "Active staff profiles", ""] : ["◷", "My attendance", dashboard.attendanceToday, "Entries recorded today", "green"],
    ["◷", isHr ? "Entries today" : "Pending leave", isHr ? dashboard.attendanceToday : dashboard.pendingLeave, isHr ? "Attendance records logged" : "Requests awaiting review", "green"],
    ["▤", isHr ? "Leave to review" : "DTR period", isHr ? dashboard.pendingLeave : state.month, isHr ? "Pending staff requests" : "Current month", "amber"]
  ];
  const announcements = dashboard.announcements || [];
  main.innerHTML = `
    <section class="hero">
      <div class="hero-content"><p class="eyebrow">CAMALIG COMMUNITY COLLEGE · STAFF SERVICES</p>
        <h1>Good ${greeting()}, ${esc(state.user.username)}.</h1>
        <p>One local workspace for staff records, attendance, and leave requests.</p>
      </div>
      <div class="hero-mark" aria-hidden="true">C</div>
      <span class="demo-ribbon">Fictional demo data</span>
    </section>
    <section class="stats-grid" aria-label="Workspace summary">
      ${cards.map(([icon, label, value, note, color]) => `<article class="stat-card"><span class="stat-icon ${color}">${icon}</span><div><div class="stat-number">${esc(value)}</div><div class="stat-label">${label} · ${note}</div></div></article>`).join("")}
    </section>
    <section class="dashboard-grid">
      <div class="panel">
        <div class="panel-head"><h2>Latest announcements</h2><button class="button button-quiet" data-page="announcements">View all →</button></div>
        <div class="panel-body"><div class="announcement-list">
          ${announcements.length ? announcements.slice(0, 3).map(announcementCard).join("") : `<div class="empty-state">There are no announcements yet.</div>`}
        </div></div>
      </div>
      <aside class="panel">
        <div class="panel-head"><h2>Institutional information</h2></div>
        <div class="panel-body"><div class="mini-list">
          <div class="mini-item"><div><strong>Attendance hardware</strong><small>USB keyboard-wedge scan flow · reader not connected</small></div><span class="pill gray">Demo</span></div>
          <div class="mini-item"><div><strong>DTR and leave policies</strong><small>Pending confirmation by college HR</small></div><span class="pill amber">Review</span></div>
          <div class="mini-item"><div><strong>Deployment</strong><small>Local application with SQLite storage</small></div><span class="pill amber">Host only</span></div>
        </div></div>
      </aside>
    </section>
    <div class="notice notice-warn" style="margin-top:17px">This is a demo. Do not enter real personnel or attendance information. HR must approve schedules, leave rules, calculations, and report formats before use.</div>`;
}

function greeting() {
  const hour = new Date().getHours();
  return hour < 12 ? "morning" : hour < 18 ? "afternoon" : "evening";
}

function announcementCard(item) {
  return `<article class="announcement-card"><div class="announcement-top">${statusPill(item.category === "Reminder" ? "pending" : "Active")}<span class="muted">${dateLabel(item.createdAt.slice(0, 10))}</span></div><h3>${esc(item.title)}</h3><p>${esc(item.body)}</p></article>`;
}

async function renderAnnouncements() {
  const items = await api("/api/announcements");
  main.innerHTML = `${pageHeading("Announcements", "Institutional updates and staff reminders.")}<div class="announcement-list">${items.length ? items.map(announcementCard).join("") : `<div class="panel empty-state">No announcements posted.</div>`}</div>`;
}

async function renderAttendance() {
  const isHr = state.user.role === "HR/Admin";
  const rows = await api(`/api/attendance?month=${encodeURIComponent(state.month)}`);
  state.attendanceRows = rows;
  const employees = isHr ? await api("/api/employees") : [];
  const action = isHr ? `<a class="button button-secondary" href="/api/reports/dtr.csv?month=${encodeURIComponent(state.month)}">Export CSV</a>` : "";
  const form = isHr ? `
    <section class="panel form-panel">
      <div class="panel-head"><h2>Record attendance</h2><span class="pill gray">Manual entry</span></div>
      <div class="panel-body">
        <form id="attendance-form" class="form-grid">
          <label>Employee<select name="employeeId" required>${employees.map((employee) => `<option value="${employee.id}">${esc(employee.fullName)} · ${esc(employee.department)}</option>`).join("")}</select></label>
          <label>Work date<input name="workDate" type="date" max="${localToday()}" required></label>
          <label>Time in<input name="timeIn" type="time" required></label>
          <label>Time out<input name="timeOut" type="time"></label>
          <label style="grid-column:1/-1">Notes (optional)<input name="notes" maxlength="300" placeholder="Reason for manual entry or correction"></label>
          <div style="grid-column:1/-1"><button class="button button-primary" type="submit">Save attendance</button><p class="form-help" style="margin-top:8px">Times and hours shown are provisional. Breaks, overtime, grace periods, and rounding are not calculated.</p></div>
        </form>
      </div>
    </section>` : "";
  const editing = isHr ? rows.find((row) => row.id === state.editingAttendance) : null;
  const editForm = editing ? `
    <section class="panel form-panel"><div class="panel-head"><h2>Correct attendance</h2><span class="pill amber">${esc(editing.employeeName)} · ${dateLabel(editing.workDate)}</span></div>
      <div class="panel-body"><form id="attendance-edit-form" class="form-grid">
        <input type="hidden" name="id" value="${editing.id}">
        <label>Time in<input name="timeIn" type="time" value="${esc(editing.timeIn)}" required></label>
        <label>Time out<input name="timeOut" type="time" value="${esc(editing.timeOut || "")}"></label>
        <label style="grid-column:1/-1">Correction note<input name="notes" maxlength="300" value="${esc(editing.notes || "")}" placeholder="Record the reason for this correction"></label>
        <div style="grid-column:1/-1" class="heading-actions"><button class="button button-primary" type="submit">Save correction</button><button class="button button-secondary" type="button" data-cancel-edit>Cancel</button><p class="form-help" style="align-self:center">Changes are recorded in the audit history.</p></div>
      </form></div>
    </section>` : "";
  main.innerHTML = `${pageHeading("DTR & attendance", "Review attendance entries for the selected month.", action)}
    ${form}
    ${editForm}
    <section class="panel"><div class="panel-head"><h2>Attendance entries</h2><span class="pill gray">${rows.length} records</span></div>
      <div class="toolbar" style="padding:13px 15px 0"><div class="toolbar-left"><label class="muted" for="attendance-month">Month</label><input id="attendance-month" class="field month-field" type="month" value="${esc(state.month)}"></div></div>
      <div class="table-wrap"><table><thead><tr>${isHr ? "<th>Employee</th><th>Position</th>" : ""}<th>Date</th><th>Time in</th><th>Time out</th><th>Elapsed hours</th>${isHr ? "<th>Notes</th><th>Action</th>" : ""}</tr></thead><tbody>
      ${rows.length ? rows.map((row) => `<tr>${isHr ? `<td><strong>${esc(row.employeeName)}</strong></td><td>${esc(row.position)}</td>` : ""}<td>${dateLabel(row.workDate)}</td><td>${esc(row.timeIn)}</td><td>${esc(row.timeOut || "—")}</td><td>${row.timeOut ? esc(row.hours) : "In progress"}</td>${isHr ? `<td>${esc(row.notes || "—")}</td><td><button class="button button-secondary button-small" data-edit-attendance="${row.id}">Edit</button></td>` : ""}</tr>`).join("") : `<tr><td class="table-empty" colspan="${isHr ? 7 : 4}">No attendance records for this month.</td></tr>`}
      </tbody></table></div><div style="padding:0 15px 15px"><p class="table-note">This DTR is a demonstration output, not an approved payroll or statutory record. HR must confirm the reporting format and calculation rules.</p></div>
    </section>`;
}

async function renderEmployees() {
  const employees = await api("/api/employees");
  main.innerHTML = `${pageHeading("Employee directory", "Fictional staff profiles and individual sign-in accounts.")}
    <section class="panel form-panel"><div class="panel-head"><h2>Add employee</h2><span class="pill gray">HR/Admin</span></div>
      <div class="panel-body"><form id="employee-form" class="form-grid">
        <label>Full name<input name="fullName" maxlength="120" autocomplete="off" required></label>
        <label>Position<input name="position" maxlength="100" required></label>
        <label>Department<input name="department" maxlength="100" required></label>
        <label>Email (optional)<input name="email" type="email" maxlength="254"></label>
        <label>RFID card (optional)<input name="cardUid" type="text" maxlength="128" autocomplete="off" placeholder="Focus here, then tap the card"><span class="form-help">A USB reader types the card value into this field.</span></label>
        <label>Sign-in username<input name="username" maxlength="80" autocomplete="off" required></label>
        <label>Initial passphrase<input name="password" type="password" minlength="14" maxlength="256" autocomplete="new-password" required></label>
        <div style="grid-column:1/-1"><button class="button button-primary" type="submit">Create profile &amp; account</button><p class="form-help" style="margin-top:8px">Use a unique passphrase of at least 14 characters and share it securely. Card values can be copied; they are for attendance matching, not identity proof or door access.</p></div>
      </form></div>
    </section>
    <section class="panel"><div class="panel-head"><h2>Staff profiles</h2><span class="pill gray">${employees.length} profiles</span></div>
      <div class="table-wrap"><table><thead><tr><th>Name</th><th>Position</th><th>Department</th><th>Email</th><th>Card</th><th>Status</th></tr></thead><tbody>
      ${employees.length ? employees.map((employee) => `<tr><td><strong>${esc(employee.fullName)}</strong></td><td>${esc(employee.position)}</td><td>${esc(employee.department)}</td><td>${esc(employee.email || "—")}</td><td>${employee.hasCard ? `<span class="pill green">Linked</span>` : `<span class="pill gray">None</span>`}</td><td>${statusPill(employee.status)}</td></tr>`).join("") : `<tr><td class="table-empty" colspan="6">No employee profiles.</td></tr>`}
      </tbody></table></div></section>`;
}

function renderScanner() {
  const last = state.lastScan;
  main.innerHTML = `${pageHeading("Attendance scan kiosk", "Tap a registered USB RFID card to record attendance. Select direction before each scan.")}
    <section class="panel scan-panel">
      <div class="panel-head"><h2>Choose scan direction</h2><span class="pill gray">HR/Admin kiosk</span></div>
      <div class="panel-body">
        <div class="scan-directions" role="group" aria-label="Scan direction">
          <button type="button" class="scan-direction ${state.scanDirection === "IN" ? "selected" : ""}" data-scan-direction="IN" aria-pressed="${state.scanDirection === "IN"}"><span>↓</span><strong>TIME IN</strong><small>Start today’s attendance entry</small></button>
          <button type="button" class="scan-direction ${state.scanDirection === "OUT" ? "selected" : ""}" data-scan-direction="OUT" aria-pressed="${state.scanDirection === "OUT"}"><span>↑</span><strong>TIME OUT</strong><small>Close the open entry for today</small></button>
        </div>
        <form id="scan-form" class="scan-form">
          <label for="scan-card">Card value <small>Keep this field focused; tap the card or type a test value.</small></label>
          <div class="scan-input-row"><input id="scan-card" name="cardUid" type="text" maxlength="128" autocomplete="off" autocapitalize="off" spellcheck="false" placeholder="Ready for card tap" required><button class="button button-primary" type="submit">Record ${state.scanDirection}</button></div>
          <p class="form-help">If the reader sends Enter, the scan submits automatically. Otherwise tap the button after scanning.</p>
        </form>
        ${last ? `<div class="scan-result" role="status" aria-live="polite"><span class="status-dot"></span><div><strong>${esc(last.employeeName)} · ${esc(last.direction)}</strong><small>${dateLabel(last.workDate)} at ${esc(last.scanTime)} · recorded on this server</small></div></div>` : ""}
      </div>
    </section>
    <div class="notice notice-warn" style="margin-top:16px">Demo limit: one IN and one OUT per employee per local calendar day; times are recorded to the minute, so OUT must be in a later minute than IN. Overnight/multiple shifts and break punches aren’t supported. Use an HR-reviewed manual correction if a scan is wrong. A card value can be copied, so this is not proof of identity.</div>`;
}

async function renderLeave() {
  const isHr = state.user.role === "HR/Admin";
  const records = await api("/api/leave");
  const form = !isHr ? `
    <section class="panel form-panel"><div class="panel-head"><h2>Request leave</h2><span class="pill gray">Employee</span></div><div class="panel-body">
      <form id="leave-form" class="form-grid">
        <label>Leave type<select name="leaveType" required><option>Annual</option><option>Sick</option><option>Personal</option><option>Other</option></select></label>
        <label>Reason<input name="reason" maxlength="500" required></label>
        <label>Start date<input name="startDate" type="date" min="${localToday()}" required></label>
        <label>End date<input name="endDate" type="date" min="${localToday()}" required></label>
        <div style="grid-column:1/-1"><button class="button button-primary" type="submit">Submit request</button><p class="form-help" style="margin-top:8px">Submitting a request does not guarantee approval. Categories are demo placeholders; HR must confirm leave entitlements and procedures.</p></div>
      </form></div></section>` : "";
  main.innerHTML = `${pageHeading("Leave requests", isHr ? "Review and decide on staff leave requests." : "Submit a request and follow its status.")}${form}
    <section class="panel"><div class="panel-head"><h2>${isHr ? "All requests" : "My requests"}</h2><span class="pill gray">${records.length} requests</span></div>
    <div class="table-wrap"><table><thead><tr>${isHr ? "<th>Employee</th>" : ""}<th>Type</th><th>Dates</th><th>Reason</th><th>Status</th>${isHr ? "<th>Action</th>" : ""}</tr></thead><tbody>
    ${records.length ? records.map((item) => `<tr>${isHr ? `<td><strong>${esc(item.employeeName)}</strong></td>` : ""}<td>${esc(item.leaveType)}</td><td>${dateLabel(item.startDate)} – ${dateLabel(item.endDate)}</td><td>${esc(item.reason)}</td><td>${statusPill(item.status)}</td>${isHr ? `<td>${item.status === "pending" ? `<div class="action-cell"><button class="button button-small button-primary" data-decision="approved" data-id="${item.id}">Approve</button><button class="button button-small button-danger" data-decision="rejected" data-id="${item.id}">Reject</button></div>` : "—"}</td>` : ""}</tr>`).join("") : `<tr><td class="table-empty" colspan="${isHr ? 6 : 4}">No leave requests yet.</td></tr>`}
    </tbody></table></div></section>`;
}

async function renderCalendar() {
  const records = await api("/api/leave");
  const items = records.filter((item) => item.status !== "rejected");
  main.innerHTML = `${pageHeading("Staff calendar", "Approved and pending leave dates. Confirmed institutional dates will be added after HR review.")}
    <div class="notice notice-info" style="margin-bottom:15px">This view contains leave requests only. College holidays and work schedules are not configured in the demo.</div>
    <section class="panel"><div class="panel-head"><h2>Leave schedule</h2><span class="pill gray">${items.length} items</span></div>
    <div class="panel-body"><div class="mini-list">${items.length ? items.map((item) => `<div class="mini-item"><div><strong>${esc(item.employeeName)} · ${esc(item.leaveType)}</strong><small>${dateLabel(item.startDate)} – ${dateLabel(item.endDate)} · ${esc(item.reason)}</small></div>${statusPill(item.status)}</div>`).join("") : `<div class="empty-state">No pending or approved leave dates.</div>`}</div></div></section>`;
}

function renderSettings() {
  main.innerHTML = `${pageHeading("Setup & security", "Environment details and production-readiness checklist.")}
    <div class="notice notice-warn" style="margin-bottom:16px"><strong>Demo only.</strong> The app is designed for local evaluation, not yet approved to process real employee data or official DTRs.</div>
    <section class="setup-grid">
      <article class="setup-item"><strong>Authentication &amp; sessions</strong><p>Role-based access, hashed passwords, an 8-hour HttpOnly/Secure/SameSite cookie, and request-token checks on changes.</p></article>
      <article class="setup-item"><strong>Abuse controls</strong><p>Login attempts are limited to 5 per IP per 10 minutes; general API requests to 120 per IP per minute; public RFID scans to 30 per IP per minute.</p></article>
      <article class="setup-item"><strong>Local storage &amp; backups</strong><p>SQLite data is stored in <span class="code-chip">App_Data</span>. Encrypted disk, OS access control, and tested off-device backups still need to be configured by the operator.</p></article>
      <article class="setup-item"><strong>Attendance hardware</strong><p>A generic USB keyboard-wedge reader can type card values into the public attendance kiosk. No reader is connected or automatically detected; the page must be restricted to the campus LAN. Vendor/network readers and Android NFC need separate integration.</p></article>
      <article class="setup-item"><strong>DTR and leave policy</strong><p>References mention 8:00–5:00, 9:00–6:00, and shifting schedules. HR still needs to assign schedules and approve breaks, overtime, rounding, leave balances, and the final report format.</p></article>
      <article class="setup-item"><strong>Audit history</strong><p>Changes to employee records, attendance, leave decisions, and sessions are recorded in the local database. Access is limited to the application host.</p></article>
    </section>
    <section class="panel" style="margin-top:17px"><div class="panel-head"><h2>Before a live pilot</h2><span class="pill amber">HR / IT sign-off</span></div><div class="panel-body"><div class="mini-list">
      ${["Confirm the approved personal-data fields, lawful processing basis, privacy notice, access/retention rules, and incident contact with the institution's Data Protection Officer.", "Approve work schedules, attendance correction process, leave categories and approvals, DTR calculations, and printed/exported report format.", "Set unique accounts and enforce TLS with a certificate trusted by campus devices; restrict access to the campus LAN and host firewall.", "Test restore from a backup on a separate device; conduct the documented two-week parallel run against existing records.", "Confirm RFID/NFC equipment details and access-control requirements before connecting any reader or mobile app."].map((item) => `<div class="mini-item"><span class="pill gray">To do</span><div><small>${esc(item)}</small></div></div>`).join("")}
    </div></div></section>`;
}

function renderAccountManagement() {
  main.innerHTML = `${pageHeading("Account management", "Account settings and administration will be added here.")}
    <section class="panel account-placeholder">
      <div class="panel-head"><h2>Signed-in account</h2><span class="pill gray">${esc(state.user.role)}</span></div>
      <div class="panel-body">
        <p><strong>Username:</strong> ${esc(state.user.username)}</p>
        <div class="notice notice-info">Placeholder only. Password changes, profile editing, account creation, and account deactivation are not available here yet.</div>
      </div>
    </section>`;
}

document.querySelector("#public-login-button").addEventListener("click", showLogin);
document.querySelector("#back-to-public").addEventListener("click", showPublicLanding);
const publicScanForm = document.querySelector("#public-scan-form");
const publicScanCard = document.querySelector("#public-scan-card");
function submitPublicScan() {
  if (!publicScanCard.value.trim() || state.publicScanInProgress) return;
  window.clearTimeout(state.publicScanTimer);
  publicScanForm.requestSubmit();
}
publicScanCard.addEventListener("input", () => {
  window.clearTimeout(state.publicScanTimer);
  if (publicScanCard.value.trim())
    state.publicScanTimer = window.setTimeout(submitPublicScan, 250);
});
publicScanCard.addEventListener("keydown", (event) => {
  if (event.key === "Enter") {
    event.preventDefault();
    submitPublicScan();
  }
});
document.querySelector("#public-scan-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const form = event.currentTarget;
  const message = document.querySelector("#public-scan-message");
  if (state.publicScanInProgress) return;
  const cardUid = String(new FormData(form).get("cardUid") || "").trim();
  if (!cardUid) return;
  state.publicScanInProgress = true;
  publicScanCard.disabled = true;
  message.className = "form-help";
  message.textContent = "Recording attendance…";
  try {
    const result = await api("/api/public/attendance/tap", {
      method: "POST",
      body: JSON.stringify({ cardUid })
    });
    message.className = "form-success";
    message.textContent = `TIME ${result.direction} recorded at ${result.scanTime}.`;
  } catch (error) {
    message.className = "form-error";
    message.textContent = `${error.message} No new attendance entry was made.`;
  } finally {
    form.reset();
    state.publicScanInProgress = false;
    state.publicScanTimer = null;
    publicScanCard.disabled = false;
    publicScanCard.focus();
  }
});

document.querySelector("#login-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const form = new FormData(event.currentTarget);
  const error = document.querySelector("#login-error");
  error.textContent = "";
  try {
    const result = await api("/api/auth/login", {
      method: "POST",
      body: JSON.stringify({ username: form.get("username"), password: form.get("password") })
    });
    state.csrf = result.csrf;
    showApp(result.user);
  } catch (exception) {
    error.textContent = exception.message === "Request failed (401)." ? "Username or password is incorrect." : exception.message;
  }
});

document.querySelector("#navigation").addEventListener("click", (event) => {
  const button = event.target.closest("[data-page]");
  if (!button) return;
  state.page = button.dataset.page;
  renderPage();
});
document.querySelector(".sidebar .brand").addEventListener("click", (event) => {
  event.preventDefault();
  state.page = "home";
  renderPage();
});
main.addEventListener("click", async (event) => {
  const scanDirection = event.target.closest("[data-scan-direction]");
  if (scanDirection) {
    state.scanDirection = scanDirection.dataset.scanDirection;
    await renderPage();
    return;
  }
  const pageButton = event.target.closest("[data-page]");
  if (pageButton) {
    state.page = pageButton.dataset.page;
    renderPage();
    return;
  }
  if (event.target.closest("[data-edit-attendance]")) {
    state.editingAttendance = Number(event.target.closest("[data-edit-attendance]").dataset.editAttendance);
    await renderPage();
    return;
  }
  if (event.target.closest("[data-cancel-edit]")) {
    state.editingAttendance = null;
    await renderPage();
    return;
  }
  const decision = event.target.closest("[data-decision]");
  if (decision) {
    decision.disabled = true;
    try {
      await api(`/api/leave/${decision.dataset.id}/decision`, {
        method: "POST",
        body: JSON.stringify({ status: decision.dataset.decision })
      });
      showToast(`Leave request ${decision.dataset.decision}.`);
      await renderPage();
    } catch (error) {
      showToast(error.message, true);
      decision.disabled = false;
    }
  }
});
main.addEventListener("change", (event) => {
  if (event.target.id === "attendance-month") {
    state.month = event.target.value || localToday().slice(0, 7);
    renderPage();
  }
});
main.addEventListener("submit", async (event) => {
  const form = event.target;
  if (!["attendance-form", "attendance-edit-form", "employee-form", "leave-form", "scan-form"].includes(form.id)) return;
  event.preventDefault();
  const button = form.querySelector('button[type="submit"]');
  button.disabled = true;
  try {
    const values = Object.fromEntries(new FormData(form));
    if (form.id === "attendance-form") {
      if (!values.timeOut) values.timeOut = null;
      if (!values.notes) values.notes = null;
      await api("/api/attendance", { method: "POST", body: JSON.stringify({ ...values, employeeId: Number(values.employeeId) }) });
      showToast("Attendance saved.");
    } else if (form.id === "attendance-edit-form") {
      const { id, ...correction } = values;
      if (!correction.timeOut) correction.timeOut = null;
      if (!correction.notes) correction.notes = null;
      await api(`/api/attendance/${id}`, { method: "PUT", body: JSON.stringify(correction) });
      state.editingAttendance = null;
      showToast("Attendance correction saved.");
    } else if (form.id === "employee-form") {
      if (!values.email) values.email = null;
      if (!values.cardUid) values.cardUid = null;
      await api("/api/employees", { method: "POST", body: JSON.stringify(values) });
      showToast("Employee profile and sign-in created.");
    } else if (form.id === "scan-form") {
      const result = await api("/api/attendance/scan", {
        method: "POST",
        body: JSON.stringify({ cardUid: String(values.cardUid).trim(), direction: state.scanDirection })
      });
      state.lastScan = result;
      showToast(`${result.employeeName} recorded ${result.direction}.`);
    } else {
      await api("/api/leave", { method: "POST", body: JSON.stringify(values) });
      showToast("Leave request submitted.");
    }
    await renderPage();
  } catch (error) {
    showToast(error.message, true);
    button.disabled = false;
  }
});

document.querySelector("#logout-button").addEventListener("click", async () => {
  try {
    await api("/api/auth/logout", { method: "POST" });
    showPublicLanding();
  } catch (error) {
    showToast(error.message, true);
  }
});
document.querySelector("#menu-button").addEventListener("click", () => {
  document.querySelector("#sidebar").classList.toggle("open");
});
document.addEventListener("click", (event) => {
  const sidebar = document.querySelector("#sidebar");
  if (sidebar.classList.contains("open") && !sidebar.contains(event.target) && !event.target.closest("#menu-button"))
    sidebar.classList.remove("open");
});

async function initialize() {
  try {
    const setup = await api("/api/setup-state");
    const notice = document.querySelector("#setup-notice");
    if (!setup.configured) {
      notice.hidden = false;
      notice.innerHTML = `No HR/Admin account exists yet. The local operator must configure <span class="code-chip">CAMALIG_BOOTSTRAP_ADMIN_USERNAME</span> and <span class="code-chip">CAMALIG_BOOTSTRAP_ADMIN_PASSWORD</span> before starting the server. Use a unique password of at least 14 characters.`;
      document.querySelector("#login-form button").disabled = true;
    }
    const current = await api("/api/auth/me");
    state.csrf = current.csrf;
    showApp(current);
  } catch (error) {
    showPublicLanding();
    if (error.message !== "Your session has ended. Please sign in again.")
      document.querySelector("#public-scan-message").textContent = `The service is not available right now. ${error.message}`;
  }
}

initialize();
