using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Server.Authorization;
using Server.Data;
using Server.Models;
using Server.Services;
using Shared.Contracts;

namespace Server.Controllers
{
    [Authorize(Roles = RoleNames.AdminOrTeacher)]
    [ServiceFilter(typeof(AdminControllerAuthorizationFilter))]
    [AutoValidateAntiforgeryToken]
    public class AdminController : PortalController
    {
        private readonly ApplicationDbContext _context;
        private readonly PasswordHasher<object> _hasher = new();
        private readonly IClassManagementService _classManagement;
        private readonly IAuthenticationService _authentication;
        private readonly LabSessionLifecycleService _sessionLifecycle;
        // Optional: resolved from DI in the running server, absent in tests
        // that construct the controller directly. When it is absent the two
        // deployment steps read as outstanding, which is the honest answer to
        // "is the installer staged" when nothing can say.
        private readonly IDeploymentService? _deployment;

        public AdminController(
            ApplicationDbContext context,
            LabSessionLifecycleService sessionLifecycle,
            IClassManagementService? classManagement = null,
            IAuthenticationService? authentication = null,
            IDeploymentService? deployment = null)
        {
            _context = context;
            _classManagement = classManagement ?? new ClassManagementService(context);
            _authentication = authentication ?? new AuthenticationService(context);
            _sessionLifecycle = sessionLifecycle;
            _deployment = deployment;
        }

        private bool CheckAccess() => HttpContext.IsAdmin() || HttpContext.IsTeacher();

        private bool IsTeacherActor => User.IsInRole(RoleNames.Teacher) || HttpContext.IsTeacher();

        private int? ActorTeacherId
        {
            get
            {
                if (int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var teacherId)) return teacherId;
                return HttpContext.Session.GetInt32("TeacherId");
            }
        }

        private bool IsTeacherSelf(int teacherId) => IsTeacherActor && ActorTeacherId == teacherId;

        private Task<int> ActiveTeacherCountAsync() => _context.Teachers.CountAsync(teacher =>
            teacher.Status == RecordStatus.Active || teacher.Status == null || teacher.Status == string.Empty);

        private static bool ValidMode(string? mode) => mode is "Block" or "Allow";
        private static bool ValidRuleType(string? type) => type is "Application" or "Website" or "BlockApplication" or "BlockWebsite";
        private static bool ValidBlacklistType(string? type) => type is "Application" or "Website" or "Domain" or "Process";
        private static string NormalizeRuleType(string type) => type switch
        {
            "BlockApplication" => "Application",
            "BlockWebsite" => "Website",
            _ => type.Trim()
        };

        /// <summary>
        /// Refuses a web address saved as an application rule, with the reason.
        /// Application rules are not enforced, so such a rule - a whitelisted
        /// "facebook.com", for one - silently did nothing.
        /// </summary>
        private bool WebsiteSavedAsApplication(string ruleType, string target)
        {
            if (ruleType != "Application" || !PolicyPatternMatcher.LooksLikeWebsite(target)) return false;
            TempData["ErrorMessage"] = $"'{target}' is a website address. Choose Website as the type - application rules are not enforced on student PCs.";
            return true;
        }

        protected override ApplicationDbContext Db => _context;

        // The admin portal is reachable by a teacher through
        // [TeacherSharedAction], so who is acting has to be worked out.
        protected override RecordActor Actor =>
            IsTeacherActor
                ? RecordActor.Teacher(ActorTeacherId)
                : RecordActor.Admin(HttpContext.Session.GetInt32("AdminId"));

        private async Task<bool> LoginIdentifierInUseAsync(string value, AccountRole? excludedRole = null, int? excludedId = null)
        {
            value = value.Trim().ToLower();
            return (excludedRole != AccountRole.Admin && await _context.Admins.AnyAsync(a => a.Username.ToLower() == value)) ||
                   (excludedRole == AccountRole.Admin && await _context.Admins.AnyAsync(a => a.Id != excludedId && a.Username.ToLower() == value)) ||
                   (excludedRole != AccountRole.Teacher && await _context.Teachers.AnyAsync(t => t.Username.ToLower() == value)) ||
                   (excludedRole == AccountRole.Teacher && await _context.Teachers.AnyAsync(t => t.TeacherId != excludedId && t.Username.ToLower() == value)) ||
                   (excludedRole != AccountRole.Student && await _context.Students.AnyAsync(s => s.Username.ToLower() == value || s.StudentNumber.ToLower() == value)) ||
                   (excludedRole == AccountRole.Student && await _context.Students.AnyAsync(s => s.Id != excludedId && (s.Username.ToLower() == value || s.StudentNumber.ToLower() == value)));
        }

        private IActionResult AccountManagementRedirect(AccountRole accountRole) => accountRole switch
        {
            AccountRole.Admin => RedirectToAction(nameof(AdminAccounts)),
            AccountRole.Teacher => RedirectToAction(nameof(Teachers)),
            AccountRole.Student => RedirectToAction(nameof(Students)),
            _ => BadRequest()
        };

        // ---------- Account settings ----------
        // The signed-in administrator's own account: their details and their
        // password. It used to be a "Change My Password" card at the foot of
        // the administrator accounts list, which is not where anyone looks for
        // their own settings; the list is now AdminAccounts, and the name and
        // avatar in the page header lead here.
        public async Task<IActionResult> Settings()
        {
            if (!CheckAccess()) return Denied();
            var settings = await BuildAccountSettingsAsync();
            return settings is null ? Denied() : View(settings);
        }

        private async Task<AccountSettingsViewModel?> BuildAccountSettingsAsync(PasswordChangeInput? password = null)
        {
            var adminId = HttpContext.Session.GetInt32("AdminId");
            if (!adminId.HasValue) return null;
            var admin = await _context.Admins.AsNoTracking().FirstOrDefaultAsync(a => a.Id == adminId.Value);
            if (admin is null) return null;
            return new AccountSettingsViewModel
            {
                IsTeacher = false,
                Profile = new AccountProfileInput { FullName = admin.FullName, Username = admin.Username },
                Password = password ?? new PasswordChangeInput()
            };
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateProfile([Bind("FullName,Username")] AccountProfileInput input)
        {
            if (!CheckAccess()) return Denied();
            var adminId = HttpContext.Session.GetInt32("AdminId");
            var admin = adminId.HasValue ? await _context.Admins.FindAsync(adminId.Value) : null;
            if (admin is null) return Denied();

            if (!InputValidation.TryValidateRequiredText(input.FullName, "Full name", InputValidation.NameMaxLength, out var fullName, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(Settings));
            }
            if (!InputValidation.TryValidateUsername(input.Username, out var username, out var usernameError))
            {
                TempData["ErrorMessage"] = usernameError;
                return RedirectToAction(nameof(Settings));
            }
            if (await LoginIdentifierInUseAsync(username, AccountRole.Admin, admin.Id))
            {
                TempData["ErrorMessage"] = $"The username '{username}' is already in use.";
                return RedirectToAction(nameof(Settings));
            }

            admin.FullName = fullName;
            admin.Username = username;
            await _context.SaveChangesAsync();
            // The page header shows the name the session holds.
            HttpContext.Session.SetString("AdminName", admin.FullName);
            await AuditAsync("UpdateOwnProfile", $"Administrator {admin.Username} updated their own account details");
            TempData["Message"] = "Your account details were saved.";
            return RedirectToAction(nameof(Settings));
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword([Bind("CurrentPassword,NewPassword,ConfirmPassword")] PasswordChangeInput input)
        {
            if (!CheckAccess()) return Denied();
            var adminId = HttpContext.Session.GetInt32("AdminId");
            if (!adminId.HasValue) return Denied();

            if (!InputValidation.TryValidatePassword(input.NewPassword, InputValidation.AdminPasswordMinLength, "an administrator", out var validNewPassword, out var passwordError))
            {
                ModelState.AddModelError(nameof(input.NewPassword), passwordError);
                var invalidLength = await BuildAccountSettingsAsync(input);
                return invalidLength is null ? Denied() : View("Settings", invalidLength);
            }

            if (!ModelState.IsValid)
            {
                var invalid = await BuildAccountSettingsAsync(input);
                return invalid is null ? Denied() : View("Settings", invalid);
            }

            var changed = await _authentication.ChangeAdminPasswordAsync(
                adminId.Value,
                input.CurrentPassword,
                validNewPassword,
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty);
            if (!changed)
            {
                ModelState.AddModelError(nameof(input.CurrentPassword), "The current password is incorrect.");
                var refused = await BuildAccountSettingsAsync(input);
                return refused is null ? Denied() : View("Settings", refused);
            }

            TempData["Message"] = "Your password was changed successfully.";
            return RedirectToAction(nameof(Settings));
        }

        // ---------- Administrator accounts and lockout management ----------
        private async Task LoadAdminAccountsAsync()
        {
            ViewBag.Admins = await _context.Admins
                .AsNoTracking()
                .OrderBy(admin => admin.Username)
                .ToListAsync();
        }

        public async Task<IActionResult> AdminAccounts()
        {
            if (!CheckAccess()) return Denied();
            await LoadAdminAccountsAsync();
            return View();
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> UnlockAccount(AccountRole accountRole, int id)
        {
            if (!CheckAccess()) return Denied();
            if (IsTeacherActor && accountRole == AccountRole.Admin) return Forbid();
            if (accountRole == AccountRole.Teacher && IsTeacherSelf(id))
            {
                TempData["ErrorMessage"] = "You cannot unlock your own teacher account from global teacher management.";
                return RedirectToAction(nameof(Teachers));
            }

            string accountName;
            switch (accountRole)
            {
                case AccountRole.Admin:
                {
                    var account = await _context.Admins.FindAsync(id);
                    if (account == null) return NotFound();
                    account.FailedLoginAttempts = 0;
                    account.LockoutEndUtc = null;
                    accountName = account.Username;
                    break;
                }
                case AccountRole.Teacher:
                {
                    var account = await _context.Teachers.FindAsync(id);
                    if (account == null) return NotFound();
                    account.FailedLoginAttempts = 0;
                    account.LockoutEndUtc = null;
                    accountName = account.Username;
                    break;
                }
                case AccountRole.Student:
                {
                    var account = await _context.Students.FindAsync(id);
                    if (account == null) return NotFound();
                    account.FailedLoginAttempts = 0;
                    account.LockoutEndUtc = null;
                    accountName = account.Username;
                    break;
                }
                default:
                    return BadRequest();
            }

            await _context.SaveChangesAsync();
            await AuditAsync("UnlockAccount", $"Unlocked {accountRole} account {id} ({accountName})");
            TempData["Message"] = $"The {accountRole.ToString().ToLowerInvariant()} account was unlocked.";
            return AccountManagementRedirect(accountRole);
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> SetAccountActive(AccountRole accountRole, int id, bool isActive)
        {
            if (!CheckAccess()) return Denied();
            if (IsTeacherActor && accountRole == AccountRole.Admin) return Forbid();
            if (!isActive && accountRole == AccountRole.Teacher && IsTeacherSelf(id))
            {
                TempData["ErrorMessage"] = "You cannot deactivate your own teacher account from global teacher management.";
                return RedirectToAction(nameof(Teachers));
            }

            string accountName;
            switch (accountRole)
            {
                case AccountRole.Admin:
                {
                    var account = await _context.Admins.FindAsync(id);
                    if (account == null) return NotFound();
                    if (!isActive && account.IsActive && await _context.Admins.CountAsync(admin => admin.IsActive) <= 1)
                    {
                        TempData["ErrorMessage"] = "The last active administrator cannot be deactivated.";
                        return RedirectToAction(nameof(AdminAccounts));
                    }

                    account.IsActive = isActive;
                    accountName = account.Username;
                    break;
                }
                case AccountRole.Teacher:
                {
                    var account = await _context.Teachers.FindAsync(id);
                    if (account == null) return NotFound();
                    if (!isActive && await _context.Classes.AnyAsync(cls => cls.TeacherId == id && !cls.IsArchived))
                    {
                        TempData["ErrorMessage"] = "Reassign or archive this teacher's active classes before deactivating the account.";
                        return RedirectToAction(nameof(Teachers));
                    }

                    var accountIsActive = account.Status == RecordStatus.Active || string.IsNullOrEmpty(account.Status);
                    if (IsTeacherActor && !isActive && accountIsActive && await ActiveTeacherCountAsync() <= 1)
                    {
                        TempData["ErrorMessage"] = "The last active teacher cannot be deactivated.";
                        return RedirectToAction(nameof(Teachers));
                    }

                    account.Status = isActive ? "Active" : "Inactive";
                    accountName = account.Username;
                    break;
                }
                case AccountRole.Student:
                {
                    var account = await _context.Students.FindAsync(id);
                    if (account == null) return NotFound();
                    account.Status = isActive ? "Active" : "Inactive";
                    accountName = account.Username;
                    break;
                }
                default:
                    return BadRequest();
            }

            await _context.SaveChangesAsync();
            await AuditAsync(
                isActive ? "ActivateAccount" : "DeactivateAccount",
                $"Set {accountRole} account {id} ({accountName}) to {(isActive ? "active" : "inactive")}");
            TempData["Message"] = $"The {accountRole.ToString().ToLowerInvariant()} account is now {(isActive ? "active" : "inactive")}.";
            return AccountManagementRedirect(accountRole);
        }

        // ---------- Administrator account management ----------
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> CreateAdmin([Bind("Username,PasswordHash,FullName")] Admin admin)
        {
            if (!CheckAccess()) return Denied();

            if (!InputValidation.TryValidateUsername(admin.Username, out var validUsername, out var usernameError))
            {
                TempData["ErrorMessage"] = usernameError;
                return RedirectToAction(nameof(AdminAccounts));
            }
            if (!InputValidation.TryValidatePassword(admin.PasswordHash, InputValidation.AdminPasswordMinLength, "a new administrator", out var validPassword, out var passwordError))
            {
                TempData["ErrorMessage"] = passwordError;
                return RedirectToAction(nameof(AdminAccounts));
            }
            if (!InputValidation.TryValidateOptionalText(admin.FullName, "Full name", InputValidation.NameMaxLength, out var validFullName, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(AdminAccounts));
            }

            admin.Username = validUsername;
            if (await LoginIdentifierInUseAsync(admin.Username))
            {
                TempData["ErrorMessage"] = $"The username '{admin.Username}' is already in use.";
                return RedirectToAction(nameof(AdminAccounts));
            }

            admin.FullName = string.IsNullOrEmpty(validFullName) ? "System Administrator" : validFullName;
            admin.PasswordHash = _hasher.HashPassword(new object(), validPassword);
            admin.IsActive = true;
            admin.FailedLoginAttempts = 0;
            admin.LockoutEndUtc = null;

            _context.Admins.Add(admin);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateAdmin", $"Created administrator {admin.Username}");
            TempData["Message"] = $"Administrator '{admin.Username}' created successfully.";
            return RedirectToAction(nameof(AdminAccounts));
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> UpdateAdmin([Bind("Id,Username,FullName")] Admin admin, string? newPassword)
        {
            if (!CheckAccess()) return Denied();
            var existing = await _context.Admins.FindAsync(admin.Id);
            if (existing == null) return RedirectToAction(nameof(AdminAccounts));

            var requestedUsername = string.IsNullOrWhiteSpace(admin.Username) ? existing.Username : admin.Username.Trim();
            if (!InputValidation.TryValidateUsername(requestedUsername, out requestedUsername, out var usernameError))
            {
                TempData["ErrorMessage"] = usernameError;
                return RedirectToAction(nameof(AdminAccounts));
            }
            if (await LoginIdentifierInUseAsync(requestedUsername, AccountRole.Admin, existing.Id))
            {
                TempData["ErrorMessage"] = $"The username '{requestedUsername}' is already in use.";
                return RedirectToAction(nameof(AdminAccounts));
            }
            if (!InputValidation.TryValidateOptionalText(admin.FullName, "Full name", InputValidation.NameMaxLength, out var validFullName, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(AdminAccounts));
            }

            string? validNewPassword = null;
            if (!string.IsNullOrWhiteSpace(newPassword) &&
                !InputValidation.TryValidatePassword(newPassword, InputValidation.AdminPasswordMinLength, "an administrator", out validNewPassword, out var passwordError))
            {
                TempData["ErrorMessage"] = passwordError;
                return RedirectToAction(nameof(AdminAccounts));
            }

            existing.Username = requestedUsername;
            if (!string.IsNullOrEmpty(validFullName))
            {
                existing.FullName = validFullName;
            }

            if (validNewPassword is not null)
            {
                existing.PasswordHash = _hasher.HashPassword(new object(), validNewPassword);
            }

            await _context.SaveChangesAsync();
            // An administrator editing their own row: the page header shows
            // the name the session holds, so it follows the change.
            if (existing.Id == HttpContext.Session.GetInt32("AdminId"))
                HttpContext.Session.SetString("AdminName", existing.FullName);
            await AuditAsync("UpdateAdmin", $"Updated administrator {existing.Username}");
            TempData["Message"] = $"Administrator '{existing.Username}' updated successfully.";
            return RedirectToAction(nameof(AdminAccounts));
        }

        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteAdmin(int id)
        {
            if (!CheckAccess()) return Denied();

            var currentAdminId = HttpContext.Session.GetInt32("AdminId");
            if (currentAdminId == id)
            {
                TempData["ErrorMessage"] = "You cannot delete the administrator account you are signed in as.";
                return RedirectToAction(nameof(AdminAccounts));
            }

            var admin = await _context.Admins.FindAsync(id);
            if (admin == null)
            {
                return RedirectToAction(nameof(AdminAccounts));
            }

            if (admin.IsActive && await _context.Admins.CountAsync(a => a.IsActive) <= 1)
            {
                TempData["ErrorMessage"] = "The last active administrator cannot be deleted.";
                return RedirectToAction(nameof(AdminAccounts));
            }

            _context.Admins.Remove(admin);
            await _context.SaveChangesAsync();
            await AuditAsync("DeleteAdmin", $"Deleted administrator {admin.Username}");
            TempData["Message"] = $"Administrator '{admin.Username}' deleted successfully.";
            return RedirectToAction(nameof(AdminAccounts));
        }

        // ---------- Dashboard ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Index()
        {
            if (!CheckAccess()) return Denied();

            // Removed students keep their history but are not counted - the same
            // rule Student Profiles uses, so the two pages agree.
            ViewBag.StudentCount = await _context.Students.CountAsync(s => s.Status != RecordStatus.Archived);
            ViewBag.TeacherCount = await _context.Teachers.CountAsync();
            ViewBag.ComputerCount = await _context.Computers.CountAsync();
            // The lab a teacher has open, not only the students signed in to it:
            // counting those alone showed "0" for a lab running with an empty room.
            ViewBag.Lab = await _sessionLifecycle.DescribeLabAsync();
            // The Lab Session card is the teacher's; an administrator reads the
            // lab from the banner above the cards.
            ViewBag.ShowLabSessionCard = IsTeacherActor;
            ViewBag.Charts = await DashboardChartService.BuildAdminDashboardAsync(_context);

            // FLOW-01. Only for an administrator: a teacher cannot act on any of
            // these steps, so showing them the list would be noise on a page
            // they visit every day.
            if (!IsTeacherActor)
            {
                ViewBag.SetupSteps = await BuildSetupChecklistAsync();
            }

            return View();
        }

        /// <summary>
        /// What still stands between this install and a working classroom.
        /// Derived on each request rather than stored, so deleting the last
        /// class puts the step back rather than leaving a checklist that
        /// remembers being complete.
        /// </summary>
        private async Task<IReadOnlyList<SetupStep>> BuildSetupChecklistAsync()
        {
            var deployment = _deployment is null ? null : await _deployment.GetStatusAsync();

            return SetupChecklist.Build(
                teacherCount: await _context.Teachers.CountAsync(t =>
                    t.Status == RecordStatus.Active || string.IsNullOrEmpty(t.Status)),
                classCount: await _context.Classes.CountAsync(c => !c.IsArchived),
                workstationCount: await _context.Computers.CountAsync(c =>
                    c.Status != WorkstationStatus.Archived),
                installerReady: deployment?.AssetsReady ?? false,
                rootCertificateAvailable: deployment?.RootCertificateAvailable ?? false,
                // A lab session has only ever existed if an agent signed in, so
                // this asks the question without needing a separate flag.
                everConnected: await _context.LabSessions.AnyAsync());
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> PauseAllSessions()
        {
            if (!CheckAccess()) return Denied();
            var changed = await _sessionLifecycle.PauseAllSessionsAsync();
            await AuditAsync("GlobalPauseSession", $"Paused {changed} active lab session(s)");
            TempData["Message"] = $"Paused {changed} lab session(s). Connected student PCs now show the full-screen pause screen.";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> ResumeAllSessions()
        {
            if (!CheckAccess()) return Denied();
            var changed = await _sessionLifecycle.ResumeAllSessionsAsync();
            await AuditAsync("GlobalResumeSession", $"Resumed {changed} paused lab session(s)");
            TempData["Message"] = $"Resumed {changed} lab session(s). Student PCs can be used again.";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> EndAllSessions()
        {
            if (!CheckAccess()) return Denied();
            var changed = await _sessionLifecycle.EndAllSessionsAsync();
            await AuditAsync("GlobalEndSession", $"Ended {changed} active lab session(s) and requested restart of connected student PCs");
            TempData["Message"] = $"Ended {changed} lab session(s). Restart commands were sent to connected student PCs.";
            return RedirectToAction(nameof(Index));
        }

        // ---------- Teacher accounts ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Teachers()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.Teachers.OrderBy(t => t.LastName).ThenBy(t => t.FirstName).ToListAsync());
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateTeacher([Bind("FirstName,LastName,Email,Username,PasswordHash,ContactNumber")] Teacher teacher)
        {
            if (!CheckAccess()) return Denied();

            if (!InputValidation.TryValidateUsername(teacher.Username, out var validUsername, out var usernameError))
            {
                TempData["ErrorMessage"] = usernameError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidatePassword(teacher.PasswordHash, InputValidation.AccountPasswordMinLength, "a new teacher", out var validPassword, out var passwordError))
            {
                TempData["ErrorMessage"] = passwordError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateOptionalText(teacher.FirstName, "First name", InputValidation.NameMaxLength, out var validFirst, out var firstError))
            {
                TempData["ErrorMessage"] = firstError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateOptionalText(teacher.LastName, "Last name", InputValidation.NameMaxLength, out var validLast, out var lastError))
            {
                TempData["ErrorMessage"] = lastError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateEmail(teacher.Email, out var validEmail, out var emailError))
            {
                TempData["ErrorMessage"] = emailError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateContactNumber(teacher.ContactNumber, out var validContact, out var contactError))
            {
                TempData["ErrorMessage"] = contactError;
                return RedirectToAction("Teachers");
            }

            teacher.Username = validUsername;
            if (await LoginIdentifierInUseAsync(teacher.Username))
            {
                TempData["ErrorMessage"] = $"The username '{teacher.Username}' is already in use.";
                return RedirectToAction("Teachers");
            }

            teacher.FirstName = string.IsNullOrEmpty(validFirst) ? teacher.Username : validFirst;
            teacher.LastName = string.IsNullOrEmpty(validLast) ? "Teacher" : validLast;
            teacher.Email = validEmail;
            teacher.ContactNumber = validContact;
            // A new account starts active. Whether it stays that way is the
            // Deactivate / Activate button's business (SetAccountActive), not
            // a field on this form.
            teacher.Status = RecordStatus.Active;
            teacher.PasswordHash = _hasher.HashPassword(new object(), validPassword);
            
            (teacher.CreatedByType, teacher.CreatedById) = Actor;
            _context.Teachers.Add(teacher);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateTeacher", $"Created teacher {teacher.Username}");
            TempData["Message"] = $"Teacher '{teacher.FirstName} {teacher.LastName}' registered successfully!";
            return RedirectToAction("Teachers");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateTeacher([Bind("TeacherId,FirstName,LastName,Email,Username,ContactNumber")] Teacher teacher, string? newPassword)
        {
            if (!CheckAccess()) return Denied();
            if (IsTeacherSelf(teacher.TeacherId))
            {
                TempData["ErrorMessage"] = "You cannot edit your own teacher account from global teacher management.";
                return RedirectToAction(nameof(Teachers));
            }
            var existing = await _context.Teachers.FindAsync(teacher.TeacherId);
            if (existing == null) return RedirectToAction("Teachers");

            var requestedUsername = string.IsNullOrWhiteSpace(teacher.Username) ? existing.Username : teacher.Username.Trim();
            if (!InputValidation.TryValidateUsername(requestedUsername, out requestedUsername, out var usernameError))
            {
                TempData["ErrorMessage"] = usernameError;
                return RedirectToAction("Teachers");
            }
            if (await LoginIdentifierInUseAsync(requestedUsername, AccountRole.Teacher, existing.TeacherId))
            {
                TempData["ErrorMessage"] = $"The username '{requestedUsername}' is already in use.";
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateOptionalText(teacher.FirstName, "First name", InputValidation.NameMaxLength, out var validFirst, out var firstError))
            {
                TempData["ErrorMessage"] = firstError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateOptionalText(teacher.LastName, "Last name", InputValidation.NameMaxLength, out var validLast, out var lastError))
            {
                TempData["ErrorMessage"] = lastError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateEmail(teacher.Email, out var validEmail, out var emailError))
            {
                TempData["ErrorMessage"] = emailError;
                return RedirectToAction("Teachers");
            }
            if (!InputValidation.TryValidateContactNumber(teacher.ContactNumber, out var validContact, out var contactError))
            {
                TempData["ErrorMessage"] = contactError;
                return RedirectToAction("Teachers");
            }

            string? validNewPassword = null;
            if (!string.IsNullOrWhiteSpace(newPassword) &&
                !InputValidation.TryValidatePassword(newPassword, InputValidation.AccountPasswordMinLength, "a teacher", out validNewPassword, out var passwordError))
            {
                TempData["ErrorMessage"] = passwordError;
                return RedirectToAction("Teachers");
            }

            // The account's status is left alone: editing changes who the
            // teacher is, and the Deactivate / Activate button
            // (SetAccountActive) is the one place that changes whether they
            // can log in, with its own checks on active classes and the last
            // active teacher.
            existing.FirstName = string.IsNullOrEmpty(validFirst) ? existing.FirstName : validFirst;
            existing.LastName = string.IsNullOrEmpty(validLast) ? existing.LastName : validLast;
            existing.Username = requestedUsername;
            existing.Email = string.IsNullOrEmpty(validEmail) ? existing.Email : validEmail;
            existing.ContactNumber = string.IsNullOrEmpty(validContact) ? existing.ContactNumber : validContact;

            if (validNewPassword is not null)
            {
                existing.PasswordHash = _hasher.HashPassword(new object(), validNewPassword);
            }

            await _context.SaveChangesAsync();
            await AuditAsync("UpdateTeacher", $"Updated teacher {existing.Username}");
            TempData["Message"] = $"Teacher '{existing.FirstName} {existing.LastName}' updated successfully!";
            return RedirectToAction("Teachers");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteTeacher(int id)
        {
            if (!CheckAccess()) return Denied();
            if (IsTeacherSelf(id))
            {
                TempData["ErrorMessage"] = "You cannot delete your own teacher account from global teacher management.";
                return RedirectToAction(nameof(Teachers));
            }
            var teacher = await _context.Teachers.FindAsync(id);
            if (teacher != null)
            {
                var classes = await _context.Classes.Where(c => c.TeacherId == id).ToListAsync();
                if (classes.Any(c => !c.IsArchived))
                {
                    TempData["ErrorMessage"] = "Reassign or archive this teacher's active classes before deleting the account.";
                    return RedirectToAction("Teachers");
                }

                var teacherIsActive = teacher.Status == RecordStatus.Active || string.IsNullOrEmpty(teacher.Status);
                if (IsTeacherActor && teacherIsActive && await ActiveTeacherCountAsync() <= 1)
                {
                    TempData["ErrorMessage"] = "The last active teacher cannot be deleted.";
                    return RedirectToAction(nameof(Teachers));
                }

                teacher.Status = RecordStatus.Inactive;
                await _context.SaveChangesAsync();
                await AuditAsync("DeactivateTeacher", $"Deactivated teacher {teacher.Username}; historical records retained");
                TempData["Message"] = $"Teacher '{teacher.Username}' deactivated. Historical records were retained.";
            }
            return RedirectToAction("Teachers");
        }

        // ---------- Student accounts ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Students()
        {
            if (!CheckAccess()) return Denied();
            ViewBag.Computers = await _context.Computers.Where(c => c.Status != WorkstationStatus.Archived).ToListAsync();
            ViewBag.Classes = await _context.Classes
                .Where(c => !c.IsArchived && c.TeacherId.HasValue &&
                            (c.Teacher!.Status == RecordStatus.Active || string.IsNullOrEmpty(c.Teacher.Status)))
                .Include(c => c.Teacher)
                .OrderBy(c => c.ClassName)
                .ToListAsync();
            return View(await _context.Students
                .Include(s => s.Class)
                .OrderBy(s => s.LastName)
                .ThenBy(s => s.FirstName)
                .ToListAsync());
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateStudent(
            [Bind("StudentNumber,FirstName,LastName,FullName,Username,PasswordHash")] Student student,
            int? classId = null)
        {
            if (!CheckAccess()) return Denied();

            // The same rules as Student Profiles, through the same service: a first
            // and last name, a password of at least 8 characters, a generated
            // student ID and username when left blank, and an optional class. This
            // used to have its own copy, which demanded a username and allowed a
            // one-character password.
            var input = new NewStudentInput(student.StudentNumber, student.FirstName, student.LastName, student.FullName, student.Username, student.PasswordHash);
            var result = classId.HasValue
                ? await _classManagement.CreateStudentInClassAsync(classId.Value, input, Actor)
                : await _classManagement.CreateStudentAsync(input, Actor);
            await RecordAsync(result, "CreateStudent",
                classId.HasValue ? $"Created student {result.Name} in class {classId}" : $"Created student {result.Name} with no class",
                $"Student '{result.Name}' created successfully!");
            return RedirectToAction("Students");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateStudent([Bind("Id,StudentNumber,FirstName,LastName,FullName,Username")] Student student, string? newPassword)
        {
            if (!CheckAccess()) return Denied();
            var existing = await _context.Students.FindAsync(student.Id);
            if (existing == null) return RedirectToAction("Students");

            var requestedStudentNumber = string.IsNullOrWhiteSpace(student.StudentNumber) ? existing.StudentNumber : student.StudentNumber.Trim();
            var requestedUsername = string.IsNullOrWhiteSpace(student.Username) ? existing.Username : student.Username.Trim();
            if (!InputValidation.TryValidateStudentNumber(requestedStudentNumber, out requestedStudentNumber, out var numError))
            {
                TempData["ErrorMessage"] = numError;
                return RedirectToAction("Students");
            }
            if (!InputValidation.TryValidateUsername(requestedUsername, out requestedUsername, out var userError))
            {
                TempData["ErrorMessage"] = userError;
                return RedirectToAction("Students");
            }
            if (await LoginIdentifierInUseAsync(requestedStudentNumber, AccountRole.Student, existing.Id) ||
                await LoginIdentifierInUseAsync(requestedUsername, AccountRole.Student, existing.Id))
            {
                TempData["ErrorMessage"] = "The student number or username is already in use.";
                return RedirectToAction("Students");
            }

            string? validNewPassword = null;
            if (!string.IsNullOrWhiteSpace(newPassword) &&
                !InputValidation.TryValidatePassword(newPassword, InputValidation.AccountPasswordMinLength, "a student", out validNewPassword, out var passwordError))
            {
                TempData["ErrorMessage"] = passwordError;
                return RedirectToAction("Students");
            }

            // Only what the Edit form holds. This used to bind Status, ClassId,
            // AdviserId and GradeSection as well, none of which the form
            // posts, so they arrived as their defaults: saving a corrected
            // name set the account back to Active, took the student out of
            // their class and cleared their adviser. The status belongs to
            // the Deactivate / Activate button and the class to the Class
            // Assignment control beside it.
            if (!string.IsNullOrWhiteSpace(student.FullName))
            {
                if (!InputValidation.TryValidateRequiredText(student.FullName, "Full name", InputValidation.NameMaxLength, out var validFullName, out var fullError))
                {
                    TempData["ErrorMessage"] = fullError;
                    return RedirectToAction("Students");
                }
                existing.FullName = validFullName;
                var parts = validFullName.Split(' ', 2);
                existing.FirstName = parts.Length > 0 ? parts[0] : "";
                existing.LastName = parts.Length > 1 ? parts[1] : "";
            }
            else
            {
                if (!InputValidation.TryValidateOptionalText(student.FirstName, "First name", InputValidation.NameMaxLength, out var validFirst, out var firstError))
                {
                    TempData["ErrorMessage"] = firstError;
                    return RedirectToAction("Students");
                }
                if (!InputValidation.TryValidateOptionalText(student.LastName, "Last name", InputValidation.NameMaxLength, out var validLast, out var lastError))
                {
                    TempData["ErrorMessage"] = lastError;
                    return RedirectToAction("Students");
                }
                existing.FirstName = string.IsNullOrEmpty(validFirst) ? existing.FirstName : validFirst;
                existing.LastName = string.IsNullOrEmpty(validLast) ? existing.LastName : validLast;
                existing.FullName = $"{existing.FirstName} {existing.LastName}".Trim();
            }

            existing.StudentNumber = requestedStudentNumber;
            existing.Username = requestedUsername;

            if (validNewPassword is not null)
            {
                existing.PasswordHash = _hasher.HashPassword(new object(), validNewPassword);
            }

            await _context.SaveChangesAsync();
            await AuditAsync("UpdateStudent", $"Updated student {existing.Username}");
            TempData["Message"] = $"Student '{existing.FullName}' updated successfully!";
            return RedirectToAction("Students");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteStudent(int id)
        {
            if (!CheckAccess()) return Denied();
            var student = await _context.Students.FindAsync(id);
            if (student != null)
            {
                // Removal, the same as on Student Profiles. It used to set the
                // account Inactive - exactly what the Deactivate button beside it
                // already did - so the row stayed and the button looked broken.
                // Archived students leave the list (the Removed filter still shows
                // them), cannot sign in, and keep their history; Restore undoes it.
                await _sessionLifecycle.EndStudentSessionsAndNotifyAsync(student.Id);
                var result = await _classManagement.ArchiveStudentAsync(student.Id);
                await RecordAsync(result, "ArchiveStudent",
                    $"Removed student {student.Username}; historical records retained",
                    $"Student '{student.FullName}' removed. Their history was kept; choose Removed in the status filter to restore them.");
            }
            return RedirectToAction("Students");
        }

        // The checkboxes on Students, and "Delete from CAMS" on a class roster:
        // each selected student is removed exactly as the row's own Remove does.
        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> BulkDeleteStudents(List<int>? studentIds, int? classId = null)
        {
            if (!CheckAccess()) return Denied();
            await RecordForEachStudentAsync(studentIds, RemoveFromCamsAsync, "ArchiveStudents",
                "Removed students; historical records retained",
                count => $"{StudentCount(count)} removed. Their history was kept; choose Removed in the status filter on Students to restore them.");
            return classId.HasValue ? RedirectToAction("ClassDetails", new { id = classId.Value }) : RedirectToAction("Students");
        }

        private async Task<ClassOperationResult> RemoveFromCamsAsync(int studentId)
        {
            var student = await _context.Students.AsNoTracking().FirstOrDefaultAsync(s => s.Id == studentId);
            if (student == null) return ClassOperationResult.Fail("A selected student was not found.");
            if (string.Equals(student.Status, RecordStatus.Archived, StringComparison.OrdinalIgnoreCase))
                return ClassOperationResult.Fail($"{student.FullName} was already removed.");
            await _sessionLifecycle.EndStudentSessionsAndNotifyAsync(studentId);
            return await _classManagement.ArchiveStudentAsync(studentId);
        }

        // ---------- Roles & Permissions ----------
        public async Task<IActionResult> Roles()
        {
            if (!CheckAccess()) return Denied();
            var roles = await _context.Roles
                .Include(r => r.Permissions)
                .ToListAsync();
            ViewBag.Permissions = await _context.Permissions.ToListAsync();
            return View(roles);
        }

        [HttpPost]
        public async Task<IActionResult> CreateRole(Role role)
        {
            if (!CheckAccess()) return Denied();
            if (!InputValidation.TryValidateRequiredText(role.Name, "Role name", InputValidation.RoleNameMaxLength, out var name, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction("Roles");
            }
            if (!InputValidation.TryValidateOptionalText(role.Description, "Role description", InputValidation.RoleDescriptionMaxLength, out var description, out var descError))
            {
                TempData["ErrorMessage"] = descError;
                return RedirectToAction("Roles");
            }
            role.Name = name;
            role.Description = description;
            _context.Roles.Add(role);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateRole", $"Created role {role.Name}");
            TempData["Message"] = $"Role '{role.Name}' created successfully!";
            return RedirectToAction("Roles");
        }

        [HttpPost]
        public async Task<IActionResult> DeleteRole(int id)
        {
            if (!CheckAccess()) return Denied();
            var role = await _context.Roles.FindAsync(id);
            if (role != null)
            {
                _context.Roles.Remove(role);
                await _context.SaveChangesAsync();
                await AuditAsync("DeleteRole", $"Deleted role {role.Name}");
                TempData["Message"] = $"Role '{role.Name}' deleted successfully!";
            }
            return RedirectToAction("Roles");
        }

        // ---------- Restriction rules ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Restrictions()
        {
            if (!CheckAccess()) return Denied();
            return View(new PolicyManagementViewModel
            {
                Restrictions = await _context.RestrictionRules.OrderByDescending(r => r.CreatedAt).ToListAsync(),
                Blacklist = await _context.BlacklistItems.OrderByDescending(b => b.CreatedAt).ToListAsync(),
                ApplicationCategories = await _context.ApplicationCategories.OrderBy(c => c.Name).ToListAsync(),
                WebsiteCategories = await _context.WebsiteCategories.OrderBy(c => c.Name).ToListAsync()
            });
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateRestriction(RestrictionRule rule)
        {
            if (!CheckAccess()) return Denied();
            if (!ValidRuleType(rule.RuleType) || !ValidMode(rule.Mode))
            {
                TempData["ErrorMessage"] = "Choose a valid rule type and mode.";
                return RedirectToAction("Restrictions");
            }
            var normalizedType = NormalizeRuleType(rule.RuleType);
            if (!InputValidation.TryValidatePolicyTarget(normalizedType, rule.Target, "Target", InputValidation.RuleTargetMaxLength, out var target, out var targetError))
            {
                TempData["ErrorMessage"] = targetError;
                return RedirectToAction("Restrictions");
            }
            if (!InputValidation.TryValidateOptionalText(rule.Description, "Description", InputValidation.DescriptionMaxLength, out var description, out var descError))
            {
                TempData["ErrorMessage"] = descError;
                return RedirectToAction("Restrictions");
            }
            rule.RuleType = normalizedType;
            rule.Target = target;
            if (WebsiteSavedAsApplication(rule.RuleType, rule.Target)) return RedirectToAction("Restrictions");
            rule.Description = description;
            if (IsTeacherActor)
            {
                rule.IsGlobal = true;
                rule.TeacherId = null;
            }
            rule.CreatedAt = DateTime.UtcNow;
            _context.RestrictionRules.Add(rule);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateRestriction", $"Added restriction on {rule.Target}");
            TempData["Message"] = $"Restriction rule on '{rule.Target}' saved!";
            return RedirectToAction("Restrictions");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateRestriction(RestrictionRule input)
        {
            if (!CheckAccess()) return Denied();
            var rule = await _context.RestrictionRules.FindAsync(input.RestrictionRuleId);
            if (rule == null) return RedirectToAction("Restrictions");
            if (!ValidRuleType(input.RuleType) || !ValidMode(input.Mode))
            {
                TempData["ErrorMessage"] = "Choose a valid rule type and mode.";
                return RedirectToAction("Restrictions");
            }
            var normalizedType = NormalizeRuleType(input.RuleType);
            if (!InputValidation.TryValidatePolicyTarget(normalizedType, input.Target, "Target", InputValidation.RuleTargetMaxLength, out var target, out var targetError))
            {
                TempData["ErrorMessage"] = targetError;
                return RedirectToAction("Restrictions");
            }
            if (!InputValidation.TryValidateOptionalText(input.Description, "Description", InputValidation.DescriptionMaxLength, out var description, out var descError))
            {
                TempData["ErrorMessage"] = descError;
                return RedirectToAction("Restrictions");
            }
            if (WebsiteSavedAsApplication(normalizedType, target)) return RedirectToAction("Restrictions");

            rule.RuleType = normalizedType;
            rule.Target = target;
            rule.Description = description;
            rule.Mode = input.Mode;
            rule.IsGlobal = IsTeacherActor || input.IsGlobal;
            if (IsTeacherActor) rule.TeacherId = null;
            rule.IsActive = input.IsActive;
            await _context.SaveChangesAsync();
            await AuditAsync("UpdateRestriction", $"Updated restriction {rule.RestrictionRuleId}");
            return RedirectToAction("Restrictions");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteRestriction(int id)
        {
            if (!CheckAccess()) return Denied();
            var rule = await _context.RestrictionRules.FindAsync(id);
            if (rule != null)
            {
                _context.RestrictionRules.Remove(rule);
                await _context.SaveChangesAsync();
                await AuditAsync("DeleteRestriction", $"Removed restriction on {rule.Target}");
                TempData["Message"] = $"Restriction rule removed.";
            }
            return RedirectToAction("Restrictions");
        }

        // ---------- Blacklists ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Blacklists()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.BlacklistItems.OrderByDescending(b => b.CreatedAt).ToListAsync());
        }

        [TeacherSharedAction]
        public async Task<IActionResult> Whitelists()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.RestrictionRules.Where(r => r.IsActive && r.Mode == "Allow").OrderByDescending(r => r.CreatedAt).ToListAsync());
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateWhitelist([Bind("RuleType,Target,Description,IsGlobal,IsActive")] RestrictionRule rule)
        {
            rule.Mode = "Allow";
            return await CreateRestriction(rule);
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateWhitelist([Bind("RestrictionRuleId,RuleType,Target,Description,IsGlobal,IsActive")] RestrictionRule rule)
        {
            rule.Mode = "Allow";
            return await UpdateRestriction(rule);
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateBlacklist([Bind("TargetType,Value,Reason,IsActive")] BlacklistItem item)
        {
            if (!CheckAccess()) return Denied();
            if (!ValidBlacklistType(item.TargetType))
            {
                TempData["ErrorMessage"] = "Choose a valid target type.";
                return RedirectToAction(nameof(Blacklists));
            }
            var targetType = item.TargetType.Trim();
            if (!InputValidation.TryValidatePolicyTarget(targetType, item.Value, "Blacklist value", InputValidation.BlacklistValueMaxLength, out var value, out var valueError))
            {
                TempData["ErrorMessage"] = valueError;
                return RedirectToAction(nameof(Blacklists));
            }
            if (!InputValidation.TryValidateOptionalText(item.Reason, "Reason", InputValidation.DescriptionMaxLength, out var reason, out var reasonError))
            {
                TempData["ErrorMessage"] = reasonError;
                return RedirectToAction(nameof(Blacklists));
            }
            item.TargetType = targetType;
            item.Value = value;
            item.Reason = reason;
            item.CreatedAt = DateTime.UtcNow;
            _context.BlacklistItems.Add(item);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateBlacklist", $"Blacklisted {item.TargetType}: {item.Value}");
            TempData["Message"] = $"Blacklist entry '{item.Value}' created!";
            return RedirectToAction(nameof(Blacklists));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateBlacklist([Bind("BlacklistItemId,TargetType,Value,Reason,IsActive")] BlacklistItem input)
        {
            if (!CheckAccess()) return Denied();
            var item = await _context.BlacklistItems.FindAsync(input.BlacklistItemId);
            if (item == null) return RedirectToAction(nameof(Blacklists));
            if (!ValidBlacklistType(input.TargetType))
            {
                TempData["ErrorMessage"] = "Choose a valid target type.";
                return RedirectToAction(nameof(Blacklists));
            }
            var targetType = input.TargetType.Trim();
            if (!InputValidation.TryValidatePolicyTarget(targetType, input.Value, "Blacklist value", InputValidation.BlacklistValueMaxLength, out var value, out var valueError))
            {
                TempData["ErrorMessage"] = valueError;
                return RedirectToAction(nameof(Blacklists));
            }
            if (!InputValidation.TryValidateOptionalText(input.Reason, "Reason", InputValidation.DescriptionMaxLength, out var reason, out var reasonError))
            {
                TempData["ErrorMessage"] = reasonError;
                return RedirectToAction(nameof(Blacklists));
            }

            item.TargetType = targetType;
            item.Value = value;
            item.Reason = reason;
            item.IsActive = input.IsActive;
            await _context.SaveChangesAsync();
            await AuditAsync("UpdateBlacklist", $"Updated blacklist {item.BlacklistItemId}");
            return RedirectToAction(nameof(Blacklists));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteBlacklist(int id)
        {
            if (!CheckAccess()) return Denied();
            var item = await _context.BlacklistItems.FindAsync(id);
            if (item != null)
            {
                _context.BlacklistItems.Remove(item);
                await _context.SaveChangesAsync();
                await AuditAsync("DeleteBlacklist", $"Removed blacklist {item.TargetType}: {item.Value}");
                TempData["Message"] = "Blacklist entry deleted.";
            }
            return RedirectToAction(nameof(Blacklists));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateApplicationCategory(ApplicationCategory category)
            => await SaveApplicationCategory(category, null);

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateApplicationCategory(ApplicationCategory input)
            => await SaveApplicationCategory(input, input.ApplicationCategoryId);

        private async Task<IActionResult> SaveApplicationCategory(ApplicationCategory input, int? id)
        {
            if (!CheckAccess()) return Denied();
            var category = id.HasValue ? await _context.ApplicationCategories.FindAsync(id.Value) : new ApplicationCategory();
            if (category == null) return RedirectToAction(nameof(Restrictions));
            if (!ValidMode(input.Mode))
            {
                TempData["ErrorMessage"] = "Choose a valid mode.";
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidateRequiredText(input.Name, "Category name", InputValidation.CategoryNameMaxLength, out var name, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidatePolicyTarget("Application", input.Pattern, "Application pattern", InputValidation.CategoryPatternMaxLength, out var pattern, out var patternError))
            {
                TempData["ErrorMessage"] = patternError;
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidateOptionalText(input.Description, "Description", InputValidation.DescriptionMaxLength, out var description, out var descError))
            {
                TempData["ErrorMessage"] = descError;
                return RedirectToAction(nameof(Restrictions));
            }
            category.Name = name;
            category.Pattern = pattern;
            category.Description = description;
            category.Mode = input.Mode;
            category.IsActive = input.IsActive;
            if (!id.HasValue) _context.ApplicationCategories.Add(category);
            await _context.SaveChangesAsync();
            await AuditAsync(id.HasValue ? "UpdateApplicationCategory" : "CreateApplicationCategory", $"Policy category {category.Name}");
            return RedirectToAction(nameof(Restrictions));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteApplicationCategory(int id)
        {
            if (!CheckAccess()) return Denied();
            var category = await _context.ApplicationCategories.FindAsync(id);
            if (category != null)
            {
                _context.ApplicationCategories.Remove(category);
                await _context.SaveChangesAsync();
                await AuditAsync("DeleteApplicationCategory", $"Removed category {id}");
            }
            return RedirectToAction(nameof(Restrictions));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateWebsiteCategory(WebsiteCategory category)
            => await SaveWebsiteCategory(category, null);

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateWebsiteCategory(WebsiteCategory input)
            => await SaveWebsiteCategory(input, input.WebsiteCategoryId);

        private async Task<IActionResult> SaveWebsiteCategory(WebsiteCategory input, int? id)
        {
            if (!CheckAccess()) return Denied();
            var category = id.HasValue ? await _context.WebsiteCategories.FindAsync(id.Value) : new WebsiteCategory();
            if (category == null) return RedirectToAction(nameof(Restrictions));
            if (!ValidMode(input.Mode))
            {
                TempData["ErrorMessage"] = "Choose a valid mode.";
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidateRequiredText(input.Name, "Category name", InputValidation.CategoryNameMaxLength, out var name, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidatePolicyTarget("Website", input.DomainPattern, "Domain pattern", InputValidation.CategoryPatternMaxLength, out var domainPattern, out var domainError))
            {
                TempData["ErrorMessage"] = domainError;
                return RedirectToAction(nameof(Restrictions));
            }
            if (!InputValidation.TryValidateOptionalText(input.Description, "Description", InputValidation.DescriptionMaxLength, out var description, out var descError))
            {
                TempData["ErrorMessage"] = descError;
                return RedirectToAction(nameof(Restrictions));
            }
            category.Name = name;
            category.DomainPattern = domainPattern;
            category.Description = description;
            category.Mode = input.Mode;
            category.IsActive = input.IsActive;
            if (!id.HasValue) _context.WebsiteCategories.Add(category);
            await _context.SaveChangesAsync();
            await AuditAsync(id.HasValue ? "UpdateWebsiteCategory" : "CreateWebsiteCategory", $"Policy category {category.Name}");
            return RedirectToAction(nameof(Restrictions));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteWebsiteCategory(int id)
        {
            if (!CheckAccess()) return Denied();
            var category = await _context.WebsiteCategories.FindAsync(id);
            if (category != null)
            {
                _context.WebsiteCategories.Remove(category);
                await _context.SaveChangesAsync();
                await AuditAsync("DeleteWebsiteCategory", $"Removed category {id}");
            }
            return RedirectToAction(nameof(Restrictions));
        }

        // ---------- Session rules ----------
        [TeacherSharedAction]
        public async Task<IActionResult> SessionRules()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.SessionRules.OrderByDescending(s => s.CreatedAt).ToListAsync());
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateSessionRule([Bind("Name,MaxDurationMinutes,AllowPause,AllowRemoteControl,IsDefault,IsActive")] SessionRule rule)
        {
            if (!CheckAccess()) return Denied();
            if (!InputValidation.TryValidateRequiredText(rule.Name, "Session rule name", InputValidation.SessionRuleNameMaxLength, out var name, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction("SessionRules");
            }
            if (rule.MaxDurationMinutes < InputValidation.SessionDurationMinMinutes || rule.MaxDurationMinutes > InputValidation.SessionDurationMaxMinutes)
            {
                TempData["ErrorMessage"] = $"Max duration must be between {InputValidation.SessionDurationMinMinutes} and {InputValidation.SessionDurationMaxMinutes} minutes.";
                return RedirectToAction("SessionRules");
            }
            rule.Name = name;
            if (rule.IsDefault)
            {
                var defaults = _context.SessionRules.Where(s => s.IsDefault);
                foreach (var d in defaults) d.IsDefault = false;
            }
            rule.CreatedAt = DateTime.UtcNow;
            _context.SessionRules.Add(rule);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateSessionRule", $"Created session rule {rule.Name}");
            TempData["Message"] = $"Session rule '{rule.Name}' created!";
            return RedirectToAction("SessionRules");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateSessionRule([Bind("SessionRuleId,Name,MaxDurationMinutes,AllowPause,AllowRemoteControl,IsDefault,IsActive")] SessionRule input)
        {
            if (!CheckAccess()) return Denied();
            var rule = await _context.SessionRules.FindAsync(input.SessionRuleId);
            if (rule == null) return RedirectToAction(nameof(SessionRules));
            if (!InputValidation.TryValidateRequiredText(input.Name, "Session rule name", InputValidation.SessionRuleNameMaxLength, out var name, out var nameError))
            {
                TempData["ErrorMessage"] = nameError;
                return RedirectToAction(nameof(SessionRules));
            }
            if (input.MaxDurationMinutes < InputValidation.SessionDurationMinMinutes || input.MaxDurationMinutes > InputValidation.SessionDurationMaxMinutes)
            {
                TempData["ErrorMessage"] = $"Max duration must be between {InputValidation.SessionDurationMinMinutes} and {InputValidation.SessionDurationMaxMinutes} minutes.";
                return RedirectToAction(nameof(SessionRules));
            }
            if (input.IsDefault && input.IsActive)
                await _context.SessionRules.Where(r => r.SessionRuleId != rule.SessionRuleId && r.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDefault, false));
            var closesRemoteControl = rule.AllowRemoteControl && (!input.AllowRemoteControl || !input.IsActive);
            rule.Name = name; rule.MaxDurationMinutes = input.MaxDurationMinutes; rule.AllowPause = input.AllowPause;
            // An inactive rule cannot be offered, so it cannot stay the default either.
            rule.AllowRemoteControl = input.AllowRemoteControl; rule.IsDefault = input.IsDefault && input.IsActive; rule.IsActive = input.IsActive;
            if (closesRemoteControl)
                await _sessionLifecycle.CloseRemoteSessionsForRuleAsync(rule.SessionRuleId);
            await _context.SaveChangesAsync();
            await AuditAsync("UpdateSessionRule", $"Updated session rule {rule.Name}");
            return RedirectToAction(nameof(SessionRules));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteSessionRule(int id)
        {
            if (!CheckAccess()) return Denied();
            var rule = await _context.SessionRules.FindAsync(id);
            if (rule != null)
            {
                var closesRemoteControl = rule.AllowRemoteControl && rule.IsActive;
                rule.IsActive = false;
                rule.IsDefault = false;
                if (closesRemoteControl)
                    await _sessionLifecycle.CloseRemoteSessionsForRuleAsync(rule.SessionRuleId);
                await _context.SaveChangesAsync();
                await AuditAsync("DeactivateSessionRule", $"Deactivated session rule {rule.Name}; historical sessions retained");
                TempData["Message"] = "Session rule deactivated. Historical sessions were retained.";
            }
            return RedirectToAction("SessionRules");
        }

        // ---------- LAN configuration ----------
        public IActionResult LanConfig()
        {
            if (!CheckAccess()) return Denied();
            ViewBag.DetectedEndpoint = $"{Request.Scheme}://{Request.Host}";
            ViewBag.RemoteMonitoringEndpoint = $"{Request.Scheme}://{Request.Host}/remoteMonitoringHub";
            return View();
        }

        // ---------- Computers ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Computers()
        {
            if (!CheckAccess()) return Denied();
            // A workstation's assignment is the student's record number, which
            // nobody knows by sight; the page shows and picks students by username.
            var students = await _context.Students.AsNoTracking()
                .OrderBy(s => s.Username)
                .Select(s => new { s.Id, s.Username, s.FirstName, s.LastName, s.Status })
                .ToListAsync();
            ViewBag.AssignedStudents = students.ToDictionary(
                s => s.Id.ToString(), s => (Username: s.Username, FullName: $"{s.FirstName} {s.LastName}".Trim()));
            ViewBag.AssignableStudents = students
                .Where(s => s.Status != RecordStatus.Archived)
                .Select(s => (Id: s.Id.ToString(), Username: s.Username, FullName: $"{s.FirstName} {s.LastName}".Trim()))
                .ToList();
            return View(await _context.Computers.OrderBy(c => c.LaboratoryStation).ToListAsync());
        }

        /// <summary>
        /// The assignment a workstation form asked for: nothing, or a student who
        /// exists and has not been removed. A student sits at one workstation at a
        /// time, as signing in already ensures, so any other workstation they
        /// held is released. Returns false, with the reason set, when the choice
        /// is not a student.
        /// </summary>
        private async Task<(bool Ok, string? AssignedTo)> ResolveAssignmentAsync(string? requested, int? computerId)
        {
            if (string.IsNullOrWhiteSpace(requested)) return (true, null);
            var key = requested.Trim();
            if (!int.TryParse(key, out var studentId) ||
                !await _context.Students.AnyAsync(s => s.Id == studentId && s.Status != RecordStatus.Archived))
            {
                TempData["ErrorMessage"] = "Choose the assigned student from the list.";
                return (false, null);
            }
            foreach (var other in await _context.Computers
                         .Where(c => c.AssignedTo == key && (!computerId.HasValue || c.ComputerId != computerId.Value))
                         .ToListAsync())
                other.AssignedTo = null;
            return (true, key);
        }

        [TeacherSharedAction]
        public async Task<IActionResult> ComputerHistory(int id)
        {
            if (!CheckAccess()) return Denied();
            var computer = await _context.Computers.AsNoTracking().FirstOrDefaultAsync(c => c.ComputerId == id);
            if (computer == null) return NotFound();
            ViewBag.Computer = computer;
            return View(await _context.ComputerStatusHistories.AsNoTracking().Where(h => h.ComputerId == id).OrderByDescending(h => h.ChangedAt).ToListAsync());
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateComputer(Computer computer)
        {
            if (!CheckAccess()) return Denied();
            if (!InputValidation.TryValidateStationName(computer.LaboratoryStation, out var station, out var stationError))
            {
                TempData["ErrorMessage"] = stationError;
                return RedirectToAction("Computers");
            }
            if (await _context.Computers.AnyAsync(c => c.LaboratoryStation.ToLower() == station.ToLower()))
            {
                TempData["ErrorMessage"] = "A computer with that station name already exists.";
                return RedirectToAction(nameof(Computers));
            }
            var status = "Available";
            if (!string.IsNullOrWhiteSpace(computer.Status) &&
                !InputValidation.TryValidateRequiredText(computer.Status, "Workstation status", InputValidation.StationMaxLength, out status, out var statusError))
            {
                TempData["ErrorMessage"] = statusError;
                return RedirectToAction(nameof(Computers));
            }
            var assignment = await ResolveAssignmentAsync(computer.AssignedTo, null);
            if (!assignment.Ok) return RedirectToAction(nameof(Computers));
            computer.LaboratoryStation = station;
            computer.Status = status;
            computer.AssignedTo = assignment.AssignedTo;
            _context.Computers.Add(computer);
            await _context.SaveChangesAsync();
            await AuditAsync("CreateComputer", $"Added {computer.LaboratoryStation}");
            TempData["Message"] = $"Computer '{computer.LaboratoryStation}' added!";
            return RedirectToAction("Computers");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateComputer(Computer computer)
        {
            if (!CheckAccess()) return Denied();
            var existing = await _context.Computers.FindAsync(computer.ComputerId);
            if (existing != null)
            {
                var previousStatus = existing.Status;
                string station;
                if (string.IsNullOrWhiteSpace(computer.LaboratoryStation))
                {
                    station = existing.LaboratoryStation;
                }
                else if (!InputValidation.TryValidateStationName(computer.LaboratoryStation, out station, out var stationError))
                {
                    TempData["ErrorMessage"] = stationError;
                    return RedirectToAction(nameof(Computers));
                }
                if (await _context.Computers.AnyAsync(c => c.ComputerId != existing.ComputerId && c.LaboratoryStation.ToLower() == station.ToLower()))
                {
                    TempData["ErrorMessage"] = "A computer with that station name already exists.";
                    return RedirectToAction(nameof(Computers));
                }
                var status = existing.Status;
                if (!string.IsNullOrWhiteSpace(computer.Status) &&
                    !InputValidation.TryValidateRequiredText(computer.Status, "Workstation status", InputValidation.StationMaxLength, out status, out var statusError))
                {
                    TempData["ErrorMessage"] = statusError;
                    return RedirectToAction(nameof(Computers));
                }
                var assignment = await ResolveAssignmentAsync(computer.AssignedTo, existing.ComputerId);
                if (!assignment.Ok) return RedirectToAction(nameof(Computers));
                existing.LaboratoryStation = station;
                existing.Status = status;
                existing.AssignedTo = assignment.AssignedTo;
                if (!string.Equals(previousStatus, existing.Status, StringComparison.OrdinalIgnoreCase))
                    _context.ComputerStatusHistories.Add(new ComputerStatusHistory
                    {
                        ComputerId = existing.ComputerId,
                        Status = existing.Status,
                        ChangedByType = Actor.Type,
                        ChangedById = Actor.Id
                    });
                await _context.SaveChangesAsync();
                await AuditAsync("UpdateComputer", $"Updated computer {existing.LaboratoryStation}");
                TempData["Message"] = $"Computer '{existing.LaboratoryStation}' updated successfully!";
            }
            return RedirectToAction("Computers");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteComputer(int id)
        {
            if (!CheckAccess()) return Denied();
            var computer = await _context.Computers.FindAsync(id);
            if (computer != null)
            {
                if (await _context.LabSessions.AnyAsync(s => s.ComputerId == id && s.IsActive))
                {
                    TempData["ErrorMessage"] = "End the active lab session before archiving this computer.";
                    return RedirectToAction(nameof(Computers));
                }
                computer.Status = WorkstationStatus.Archived;
                computer.AssignedTo = null;
                await _context.SaveChangesAsync();
                await AuditAsync("ArchiveComputer", $"Archived {computer.LaboratoryStation}; historical records retained");
                TempData["Message"] = $"Computer '{computer.LaboratoryStation}' archived. Historical records were retained.";
            }
            return RedirectToAction(nameof(Computers));
        }

        // ---------- Workstation-to-Student mapping ----------
        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> PermanentlyDeleteComputer(int id)
        {
            if (!CheckAccess()) return Denied();

            await using var transaction = await _context.Database.BeginTransactionAsync();
            var computer = await _context.Computers.FindAsync(id);
            if (computer == null)
            {
                TempData["ErrorMessage"] = "This computer no longer exists.";
                return RedirectToAction(nameof(Computers));
            }

            var sessions = await _context.LabSessions.Where(s => s.ComputerId == id).ToListAsync();
            if (sessions.Any(s => s.IsActive))
            {
                TempData["ErrorMessage"] = "End the active lab session before deleting this computer.";
                return RedirectToAction(nameof(Computers));
            }

            // Keep session dates, student references and the recorded PC name.
            // Only the link to the station being removed needs to be cleared.
            foreach (var session in sessions) session.ComputerId = null;
            var history = await _context.ComputerStatusHistories.Where(h => h.ComputerId == id).ToListAsync();
            _context.ComputerStatusHistories.RemoveRange(history);
            _context.Computers.Remove(computer);
            await _context.SaveChangesAsync();
            await AuditAsync("DeleteComputer", $"Permanently deleted workstation {id}: {computer.LaboratoryStation}; removed {history.Count} status records; retained {sessions.Count} lab sessions");
            await transaction.CommitAsync();

            TempData["Message"] = $"Computer '{computer.LaboratoryStation}' deleted. Past lab sessions were retained.";
            return RedirectToAction(nameof(Computers));
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> AssignComputer(int studentId, int? computerId)
        {
            if (!CheckAccess()) return Denied();

            if (!await _context.Students.AnyAsync(student => student.Id == studentId)) return NotFound();
            Computer? selected = null;
            if (computerId.HasValue)
            {
                selected = await _context.Computers.FindAsync(computerId.Value);
                if (selected is null) return NotFound();
                if (selected.Status == WorkstationStatus.Archived)
                {
                    TempData["ErrorMessage"] = "Archived computers cannot be assigned.";
                    return RedirectToAction(nameof(Students));
                }
                if (!string.IsNullOrWhiteSpace(selected.AssignedTo) && selected.AssignedTo != studentId.ToString())
                {
                    TempData["ErrorMessage"] = "That computer is already assigned to another student.";
                    return RedirectToAction(nameof(Students));
                }
                if (await _context.LabSessions.AnyAsync(session => session.ComputerId == selected.ComputerId && session.IsActive && session.Status != LabSessionStatus.Ended))
                {
                    TempData["ErrorMessage"] = "That computer is currently in use.";
                    return RedirectToAction(nameof(Students));
                }
            }
            var previousAssignments = await _context.Computers
                .Where(c => c.AssignedTo == studentId.ToString() && (!computerId.HasValue || c.ComputerId != computerId.Value))
                .ToListAsync();
            foreach (var previous in previousAssignments)
            {
                previous.AssignedTo = null;
                if (previous.Status == WorkstationStatus.Assigned) previous.Status = WorkstationStatus.Available;
            }
            if (selected is not null)
            {
                selected.AssignedTo = studentId.ToString();
                selected.Status = WorkstationStatus.Assigned;
            }

            await _context.SaveChangesAsync();
            await AuditAsync("AssignComputer",
                computerId.HasValue ? $"Assigned student {studentId} to workstation {computerId}" : $"Unassigned student {studentId}");
            TempData["Message"] = "Computer assignment updated successfully!";
            return RedirectToAction("Students");
        }

        [HttpPost]
        [TeacherSharedAction]
        public async Task<IActionResult> AssignStudentToClass(int studentId, int? classId, bool moveStudent = false)
        {
            if (!CheckAccess()) return Denied();

            var student = await _context.Students.FindAsync(studentId);
            if (student == null)
            {
                TempData["ErrorMessage"] = "The student was not found.";
                return RedirectToAction("Students");
            }

            ClassOperationResult result;
            if (classId.HasValue)
            {
                result = await _classManagement.EnrollExistingStudentAsync(studentId: studentId, classId: classId.Value, moveStudent: moveStudent);
            }
            else if (student.ClassId.HasValue)
            {
                result = await _classManagement.RemoveStudentAsync(student.ClassId.Value, studentId);
            }
            else
            {
                TempData["Message"] = "Student is already unassigned.";
                return RedirectToAction("Students");
            }

            await RecordAsync(result, "AssignStudentToClass", classId.HasValue
                ? $"Assigned student {studentId} to class {classId}"
                : $"Unassigned student {studentId} from class",
                classId.HasValue
                ? $"Student '{result.Name}' assigned successfully."
                : $"Student '{result.Name}' unassigned. The account was preserved.");

            return RedirectToAction("Students");
        }

        // ---------- Class Management ----------
        [TeacherSharedAction]
        public async Task<IActionResult> Classes()
        {
            if (!CheckAccess()) return Denied();
            var classes = await _classManagement.GetClassesAsync();

            ViewBag.TeacherList = await _context.Teachers
                .Where(t => t.Status == RecordStatus.Active || string.IsNullOrEmpty(t.Status))
                .OrderBy(t => t.FirstName)
                .ToListAsync();

            return View(classes);
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> CreateClass(Class cls)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.CreateClassAsync(
                new ClassInput(cls.ClassName, cls.Section, cls.Subject, cls.GradeLevel, cls.Schedule, cls.AcademicYear, cls.TeacherId),
                actorTeacherId: null,
                isAdmin: true,
                actor: Actor);

            if (!await RecordAsync(result, "ClassCreated", $"Created class '{result.Name}'",
                $"Class '{result.Name}' created successfully!"))
            {
                return RedirectToAction("Classes");
            }

            return RedirectToAction("Classes");
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> UpdateClass(Class cls)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.UpdateClassAsync(
                cls.ClassId,
                new ClassInput(cls.ClassName, cls.Section, cls.Subject, cls.GradeLevel, cls.Schedule, cls.AcademicYear, cls.TeacherId),
                actorTeacherId: null,
                isAdmin: true);

            if (!await RecordAsync(result, "ClassUpdated", $"Updated class '{result.Name}'",
                $"Class '{result.Name}' updated successfully!"))
            {
                return RedirectToAction("Classes");
            }

            return RedirectToAction("Classes");
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> AssignTeacher(int classId, int? teacherId)
        {
            if (!CheckAccess()) return Denied();
            var result = teacherId.HasValue
                ? await _classManagement.AssignTeacherAsync(classId, teacherId.Value)
                : ClassOperationResult.Fail("Select an active teacher before assigning the class.");

            await RecordAsync(result, "AssignTeacher", $"Assigned teacher {teacherId} to class '{result.Name}'",
                $"Teacher assigned successfully to '{result.Name}'.");
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> ArchiveClass(int id)
        {
            if (!CheckAccess()) return Denied();
            var existing = await _classManagement.GetClassAsync(id);
            if (existing == null)
            {
                TempData["ErrorMessage"] = "The class was not found.";
                return RedirectToAction("Classes");
            }

            var archived = !existing.IsArchived;
            var result = await _classManagement.SetArchiveStateAsync(id, archived);
            var state = archived ? "archived" : "restored";
            await RecordAsync(result, archived ? "ClassArchived" : "ClassRestored",
                $"{state} class '{result.Name}'",
                $"Class '{result.Name}' {state} successfully.");
            return RedirectToAction("Classes");
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> DeleteClass(int classId)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.DeleteClassAsync(classId);
            await RecordAsync(result, "ClassDeleted", $"Deleted class '{result.Name}'",
                $"Class '{result.Name}' deleted successfully.");
            return RedirectToAction("Classes");
        }

        [TeacherSharedAction]
        public async Task<IActionResult> ClassDetails(int id)
        {
            if (!CheckAccess()) return Denied();
            await _classManagement.EnsureMembershipLinksAsync(id);
            var cls = await _classManagement.GetClassAsync(id);
            if (cls == null) return RedirectToAction("Classes");

            var roster = await _classManagement.GetRosterAsync(id);
            cls.ClassStudents = roster.ToList();
            ViewBag.EnrolledStudents = roster;
            ViewBag.AvailableTeachers = await _context.Teachers
                .Where(t => t.Status == RecordStatus.Active || string.IsNullOrEmpty(t.Status))
                .OrderBy(t => t.LastName)
                .ThenBy(t => t.FirstName)
                .ToListAsync();
            ViewBag.AllStudents = await _context.Students
                .Where(s => s.Status != RecordStatus.Archived)
                .Include(s => s.Class)
                .OrderBy(s => s.LastName)
                .ThenBy(s => s.FirstName)
                .ToListAsync();
            return View(cls);
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> AddStudentToClass(int classId, string firstName, string lastName, string? username, string? password)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.CreateStudentInClassAsync(
                classId,
                new NewStudentInput(null, firstName, lastName, null, username, password),
                Actor);
            if (!await RecordAsync(result, "AddStudentToClass", $"Added student {result.Name} to class {classId}",
                $"Student '{result.Name}' added successfully!"))
            {
                return RedirectToAction("ClassDetails", new { id = classId });
            }

            return RedirectToAction("ClassDetails", new { id = classId });
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> BulkCreateStudents(List<string>? bulkFirstNames, List<string>? bulkLastNames, List<string>? bulkUserNames, List<string>? bulkPasswords)
        {
            if (!CheckAccess()) return Denied();
            var rowCount = new[]
            {
                bulkFirstNames?.Count ?? 0,
                bulkLastNames?.Count ?? 0,
                bulkUserNames?.Count ?? 0,
                bulkPasswords?.Count ?? 0
            }.Max();

            var rows = Enumerable.Range(0, rowCount)
                .Select(i => new NewStudentInput(
                    null,
                    i < (bulkFirstNames?.Count ?? 0) ? bulkFirstNames![i] : null,
                    i < (bulkLastNames?.Count ?? 0) ? bulkLastNames![i] : null,
                    null,
                    i < (bulkUserNames?.Count ?? 0) ? bulkUserNames![i] : null,
                    i < (bulkPasswords?.Count ?? 0) ? bulkPasswords![i] : null))
                .ToList();

            var result = await _classManagement.BulkCreateStudentsAsync(rows, Actor);
            if (!await RecordAsync(result, "BulkCreateStudents", $"Bulk created {result.Count} unassigned student profiles",
                $"Successfully created {result.Count} student profile(s)."))
            {
                return RedirectToAction("Students");
            }

            return RedirectToAction("Students");
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> BulkAddStudents(int classId, List<string>? bulkFirstNames, List<string>? bulkLastNames, List<string>? bulkUserNames, List<string>? bulkPasswords)
        {
            if (!CheckAccess()) return Denied();
            var rowCount = new[]
            {
                bulkFirstNames?.Count ?? 0,
                bulkLastNames?.Count ?? 0,
                bulkUserNames?.Count ?? 0,
                bulkPasswords?.Count ?? 0
            }.Max();

            var rows = Enumerable.Range(0, rowCount)
                .Select(i => new NewStudentInput(
                    null,
                    i < (bulkFirstNames?.Count ?? 0) ? bulkFirstNames![i] : null,
                    i < (bulkLastNames?.Count ?? 0) ? bulkLastNames![i] : null,
                    null,
                    i < (bulkUserNames?.Count ?? 0) ? bulkUserNames![i] : null,
                    i < (bulkPasswords?.Count ?? 0) ? bulkPasswords![i] : null))
                .ToList();

            var result = await _classManagement.BulkCreateStudentsInClassAsync(classId, rows, Actor);
            if (!await RecordAsync(result, "BulkAddStudents", $"Bulk added {result.Count} students to class {classId}",
                $"Successfully added {result.Count} student(s) to the class."))
            {
                return RedirectToAction("ClassDetails", new { id = classId });
            }

            return RedirectToAction("ClassDetails", new { id = classId });
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> BulkPreviewCsv(int classId, IFormFile? file)
        {
            if (!CheckAccess()) return Denied();
            if (file == null || file.Length == 0) return RedirectToAction("ClassDetails", new { id = classId });
            using var reader = new StreamReader(file.OpenReadStream());
            var parsed = _classManagement.ParseBulkStudentsCsv(await reader.ReadToEndAsync());
            var import = await _classManagement.ValidateBulkStudentsAsync(classId, parsed.Rows);
            if (import.Errors.Count > 0) return CsvExport.Result("Student-Import-Errors", BulkErrorCsv(import.Errors));
            var result = await _classManagement.BulkCreateStudentsInClassAsync(classId, import.Rows, Actor);
            TempData[result.Success ? "Message" : "ErrorMessage"] = result.Success ? $"Successfully added {result.Count} student(s) to the class." : result.Error;
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        private static byte[] BulkErrorCsv(IEnumerable<BulkStudentRow> errors)
        {
            var csv = new System.Text.StringBuilder("Row,Student Number,First Name,Last Name,Full Name,Username,Error\n");
            foreach (var row in errors) csv.AppendLine($"{row.RowNumber},{Csv(row.Input.StudentNumber)},{Csv(row.Input.FirstName)},{Csv(row.Input.LastName)},{Csv(row.Input.FullName)},{Csv(row.Input.Username)},{Csv(row.Error)}");
            return System.Text.Encoding.UTF8.GetBytes(csv.ToString());
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> EnrollStudent(int classId, int studentId, bool moveStudent = false)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.EnrollExistingStudentAsync(classId, studentId, moveStudent);
            await RecordAsync(result, "EnrollStudent", $"Enrolled student {studentId} in class {classId}",
                $"Student '{result.Name}' enrolled successfully.");
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> EnrollStudents(int classId, List<int>? studentIds, bool moveStudent = false)
        {
            if (!CheckAccess()) return Denied();
            var ids = studentIds?.Where(id => id > 0).Distinct().ToList() ?? new List<int>();
            if (ids.Count == 0)
            {
                TempData["ErrorMessage"] = "Select at least one student to enroll.";
                return RedirectToAction("ClassDetails", new { id = classId });
            }

            var enrolled = 0;
            var failures = new List<string>();
            foreach (var studentId in ids)
            {
                var result = await _classManagement.EnrollExistingStudentAsync(classId, studentId, moveStudent);
                if (result.Success) enrolled++;
                else failures.Add(result.Error ?? $"Student {studentId} could not be enrolled.");
            }

            if (enrolled > 0)
            {
                await AuditAsync("EnrollStudents", $"Enrolled {enrolled} student(s) in class {classId}");
                TempData["Message"] = $"Enrolled {enrolled} student(s) successfully.";
            }
            if (failures.Count > 0)
            {
                TempData["ErrorMessage"] = string.Join(" ", failures.Take(3));
            }
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> RemoveStudent(int classId, int studentId)
        {
            if (!CheckAccess()) return Denied();
            var result = await _classManagement.RemoveStudentAsync(classId, studentId);
            await RecordAsync(result, "RemoveStudent", $"Removed student {studentId} from class {classId}",
                "Student removed from class.");
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        // The roster's checkboxes: the selected students leave this class and
        // keep their accounts, as with each row's Remove.
        [HttpPost, ValidateAntiForgeryToken]
        [TeacherSharedAction]
        public async Task<IActionResult> BulkRemoveStudents(int classId, List<int>? studentIds)
        {
            if (!CheckAccess()) return Denied();
            await RecordForEachStudentAsync(studentIds, studentId => _classManagement.RemoveStudentAsync(classId, studentId),
                "RemoveStudents", $"Removed students from class {classId}",
                count => $"{StudentCount(count)} removed from the class. Their accounts are kept.");
            return RedirectToAction("ClassDetails", new { id = classId });
        }

        // ---------- Reports ----------
        public async Task<IActionResult> Reports(DateTime? from, DateTime? to, int? classId = null, string? station = null, int page = 1, int pageSize = 15)
        {
            if (!CheckAccess()) return Denied();

            var fromDate = (from ?? DateTime.Today.AddDays(-30)).Date;
            var toDate = (to ?? DateTime.Today).Date.AddDays(1);
            if (toDate <= fromDate) toDate = fromDate.AddDays(1);
            page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200);

            var sessionQuery = _context.LabSessions
                .Include(s => s.Student).ThenInclude(s => s!.Class)
                .Include(s => s.Teacher)
                .Include(s => s.Computer)
                .Where(s => s.StartTime < toDate && (s.EndTime ?? DateTime.UtcNow) > fromDate);
            if (classId.HasValue) sessionQuery = sessionQuery.Where(s => s.Student != null && s.Student.ClassId == classId.Value);
            if (!string.IsNullOrWhiteSpace(station)) sessionQuery = sessionQuery.Where(s => (s.Computer != null && s.Computer.LaboratoryStation == station) || s.PCName == station);
            var totalSessions = await sessionQuery.CountAsync();
            var sessions = await sessionQuery.OrderByDescending(s => s.StartTime).ThenByDescending(s => s.Id)
                .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
            var summarySessions = await sessionQuery.AsNoTracking().ToListAsync();

            // Usage is the websites students opened. The application in front of
            // a student is no longer recorded, so the report counts websites.
            var websiteVisits = await _context.WebsiteUsageLogs
                .AsNoTracking()
                .Where(u => u.Timestamp >= fromDate && u.Timestamp < toDate)
                .OrderByDescending(u => u.Timestamp)
                .Take(5000)
                .Select(u => u.Domain)
                .ToListAsync();

            ViewBag.FromDate = fromDate.ToString("yyyy-MM-dd");
            ViewBag.ToDate = toDate.ToString("yyyy-MM-dd");
            var now = DateTime.UtcNow;
            ViewBag.TotalSessions = totalSessions;
            ViewBag.TotalMinutes = summarySessions.Sum(s => SessionDuration(s, fromDate, toDate, now).TotalMinutes);
            ViewBag.Paging = new PagedResult<LabSession>(sessions, page, pageSize, totalSessions);
            ViewBag.ReportSummary = new ReportSummary(totalSessions,
                TimeSpan.FromMinutes(summarySessions.Sum(s => SessionDuration(s, fromDate, toDate, now).TotalMinutes)),
                summarySessions.GroupBy(s => s.Student?.Class?.ClassName ?? "Unassigned").ToDictionary(g => g.Key, g => g.Count()),
                summarySessions.GroupBy(s => s.Teacher?.Username ?? "Unknown").ToDictionary(g => g.Key, g => g.Count()),
                summarySessions.GroupBy(s => s.Computer?.LaboratoryStation ?? s.PCName ?? "Unknown").ToDictionary(g => g.Key, g => g.Count()));
            ViewBag.Classes = await _context.Classes.Where(c => !c.IsArchived).OrderBy(c => c.ClassName).ToListAsync();
            ViewBag.Stations = await _context.Computers.AsNoTracking().OrderBy(c => c.LaboratoryStation).ToListAsync();
            ViewBag.SelectedStation = station;
            ViewBag.TopWebsites = websiteVisits
                .GroupBy(domain => domain, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .Select(g => new TopWebsite(g.Key, g.Count()))
                .ToList();
            ViewBag.SessionsByStation = summarySessions
                .GroupBy(s => s.Computer?.LaboratoryStation ?? s.PCName ?? "Unknown")
                .ToDictionary(g => g.Key, g => g.Count());

            return View(sessions);
        }

        private static TimeSpan SessionDuration(LabSession session, DateTime from, DateTime to, DateTime now)
        {
            var end = session.EndTime ?? (session.Status == LabSessionStatus.Paused && session.PauseTime.HasValue ? session.PauseTime.Value : now);
            var start = session.StartTime > from ? session.StartTime : from;
            var clippedEnd = end < to ? end : to;
            return clippedEnd > start ? clippedEnd - start : TimeSpan.Zero;
        }

        // ---------- Audit trail ----------
        public async Task<IActionResult> AuditLogs()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.AuditLogs.OrderByDescending(a => a.Timestamp).Take(500).ToListAsync());
        }

        public async Task<IActionResult> SystemLogs()
        {
            if (!CheckAccess()) return Denied();
            return View(await _context.SystemLogs.AsNoTracking()
                .OrderByDescending(log => log.Timestamp)
                .Take(500)
                .ToListAsync());
        }

        public async Task<IActionResult> ExportSystemLogsCsv()
        {
            if (!CheckAccess()) return Denied();
            var logs = await _context.SystemLogs.AsNoTracking()
                .OrderByDescending(log => log.Timestamp)
                .ToListAsync();
            var csv = new System.Text.StringBuilder("Timestamp,Level,Message,Stack Trace\n");
            foreach (var log in logs)
                csv.AppendLine($"{log.Timestamp:O},{Csv(log.Level)},{Csv(log.Message)},{Csv(log.StackTrace)}");
            return CsvExport.Result("SystemLogs", csv.ToString());
        }

        // ---------- Export audit trail as CSV ----------
        public async Task<IActionResult> ExportAuditCsv()
        {
            if (!CheckAccess()) return Denied();
            var logs = await _context.AuditLogs.OrderByDescending(a => a.Timestamp).Take(2000).ToListAsync();

            var csv = new System.Text.StringBuilder();
            csv.AppendLine("Timestamp,User Type,User ID,Action,Details,IP Address");
            foreach (var l in logs)
            {
                csv.AppendLine($"{l.Timestamp:yyyy-MM-dd HH:mm:ss},{Csv(l.UserType)},{l.UserId},{Csv(l.Action)},{Csv(l.Details)},{Csv(l.IpAddress)}");
            }

            return CsvExport.Result("AuditLog", csv.ToString());
        }

        // ---------- Export usage report as CSV ----------
        public async Task<IActionResult> ExportReportsCsv(DateTime? from = null, DateTime? to = null, int? classId = null, string? station = null)
        {
            if (!CheckAccess()) return Denied();
            var fromDate = (from ?? DateTime.Today.AddDays(-30)).Date;
            var toDate = (to ?? DateTime.Today).Date.AddDays(1);
            var query = _context.LabSessions
                .Include(s => s.Student)
                .ThenInclude(s => s!.Class)
                .Include(s => s.Teacher)
                .Include(s => s.Computer)
                .Where(s => s.StartTime < toDate && (s.EndTime ?? DateTime.UtcNow) > fromDate)
                .AsQueryable();
            if (classId.HasValue) query = query.Where(s => s.Student != null && s.Student.ClassId == classId.Value);
            if (!string.IsNullOrWhiteSpace(station)) query = query.Where(s => (s.Computer != null && s.Computer.LaboratoryStation == station) || s.PCName == station);
            var sessions = await query.OrderByDescending(s => s.StartTime).Take(2000).ToListAsync();

            var csv = new System.Text.StringBuilder();
            csv.AppendLine("Student,Class,Teacher,Station,Start Time,End Time,Duration (min),Attendance,Status");
            foreach (var s in sessions)
            {
                var duration = Math.Round(SessionDuration(s, fromDate, toDate, DateTime.UtcNow).TotalMinutes, 1);
                csv.AppendLine($"{Csv(s.Student?.FullName)},{Csv(s.Student?.Class?.ClassName ?? "Unassigned")},{Csv(s.Teacher?.Username ?? "System")},{Csv(s.Computer?.LaboratoryStation ?? s.PCName)},{s.StartTime:yyyy-MM-dd HH:mm},{s.EndTime?.ToString("yyyy-MM-dd HH:mm")},{duration},{(s.StartTime < toDate && (s.EndTime ?? DateTime.UtcNow) > fromDate ? "Present" : "Absent")},{s.Status}");
            }

            return CsvExport.Result("UsageReport", csv.ToString());
        }

        [HttpGet]
        public async Task<IActionResult> ExportAttendanceCsv(DateTime? from = null, DateTime? to = null, int? classId = null)
        {
            if (!CheckAccess()) return Denied();
            var fromDate = (from ?? DateTime.Today.AddDays(-30)).Date;
            var toDate = (to ?? DateTime.Today).Date.AddDays(1);
            var query = _context.LabSessions.AsNoTracking().Include(s => s.Student).ThenInclude(s => s!.Class)
                .Where(s => s.StartTime < toDate && (s.EndTime ?? DateTime.UtcNow) > fromDate);
            if (classId.HasValue) query = query.Where(s => s.Student != null && s.Student.ClassId == classId.Value);
            var rows = await query.OrderByDescending(s => s.StartTime).Take(5000).ToListAsync();
            var csv = new System.Text.StringBuilder("Student Number,Student Name,Class,Station,Date,Attendance\n");
            foreach (var s in rows) csv.AppendLine($"{Csv(s.Student?.StudentNumber)},{Csv(s.Student?.FullName)},{Csv(s.Student?.Class?.ClassName ?? "Unassigned")},{Csv(s.Computer?.LaboratoryStation ?? s.PCName)},{s.StartTime:yyyy-MM-dd},Present");
            return CsvExport.Result("Attendance", csv.ToString());
        }

        [HttpGet]
        public async Task<IActionResult> ExportRemoteCommandsCsv(DateTime? from = null, DateTime? to = null, int? teacherId = null)
        {
            if (!CheckAccess()) return Denied();
            var fromDate = (from ?? DateTime.Today.AddDays(-30)).Date;
            var toDate = (to ?? DateTime.Today).Date.AddDays(1);
            var query = _context.RemoteCommandLogs.AsNoTracking().Where(l => l.Timestamp >= fromDate && l.Timestamp < toDate);
            if (teacherId.HasValue) query = query.Where(l => l.TeacherId == teacherId.Value);
            var rows = await query.OrderByDescending(l => l.Timestamp).Take(5000).ToListAsync();
            var csv = new System.Text.StringBuilder("Timestamp,Teacher ID,Command,Details,Session ID\n");
            foreach (var l in rows) csv.AppendLine($"{l.Timestamp:O},{l.TeacherId},{Csv(l.Command)},{Csv(l.Details)},{l.RemoteControlSessionId}");
            return CsvExport.Result("RemoteCommands", csv.ToString());
        }

        // The usage export is the websites students opened, one row per visit.
        // It used to list the application in front of each student every few
        // seconds, which is no longer recorded.
        [HttpGet]
        public async Task<IActionResult> ExportUsageCsv(DateTime? from, DateTime? to)
        {
            if (!CheckAccess()) return Denied();
            var fromDate = from ?? DateTime.UtcNow.AddDays(-30);
            var toDate = to ?? DateTime.UtcNow.AddDays(1);
            var logs = await _context.WebsiteUsageLogs
                .AsNoTracking()
                .Include(u => u.Student)
                .Where(u => u.Timestamp >= fromDate && u.Timestamp < toDate)
                .OrderByDescending(u => u.Timestamp)
                .Take(5000)
                .ToListAsync();

            var csv = new System.Text.StringBuilder();
            csv.AppendLine("Timestamp,Student Number,Student Name,Website,Browser");
            foreach (var l in logs)
                csv.AppendLine($"{l.Timestamp:yyyy-MM-dd HH:mm:ss},{Csv(l.Student?.StudentNumber)},{Csv(l.Student?.FullName)},{Csv(l.Domain)},{Csv(l.Browser)}");

            // UTC, like the other three exports. This one used DateTime.Now, so
            // files downloaded seconds apart carried timestamps hours apart and
            // no longer sorted together.
            return CsvExport.Result("UsageLog", csv.ToString());
        }

    }
}