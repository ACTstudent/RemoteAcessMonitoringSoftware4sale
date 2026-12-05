using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using System.Security.Claims;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Moq;
using Server.Controllers;
using Server.Authorization;
using Server.Data;
using Server.Hubs;
using Server.Models;
using Server.Services;

namespace Server.Tests.Controllers;

public class AdminControllerTests
{
    [Theory]
    [InlineData(nameof(AdminController.PauseAllSessions))]
    [InlineData(nameof(AdminController.ResumeAllSessions))]
    [InlineData(nameof(AdminController.EndAllSessions))]
    public void GlobalSessionActions_ArePostOnlyAndValidateAntiforgery(string actionName)
    {
        var action = typeof(AdminController).GetMethod(actionName)!;

        Assert.NotNull(action.GetCustomAttribute<HttpPostAttribute>());
        Assert.NotNull(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
    }

    private ApplicationDbContext GetDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    private static Mock<IHubContext<RemoteMonitoringHub>> HubMock()
    {
        var hub = new Mock<IHubContext<RemoteMonitoringHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(value => value.User(It.IsAny<string>())).Returns(Mock.Of<IClientProxy>());
        clients.Setup(value => value.Users(It.IsAny<IReadOnlyList<string>>())).Returns(Mock.Of<IClientProxy>());
        clients.Setup(value => value.Client(It.IsAny<string>())).Returns(Mock.Of<ISingleClientProxy>());
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(Mock.Of<IClientProxy>());
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        return hub;
    }

    private AdminController CreateController(ApplicationDbContext context, bool isAdmin = true, int? teacherId = null, SessionManagerService? lab = null)
    {
        var hub = HubMock();
        var controller = new AdminController(context, new LabSessionLifecycleService(context, hub.Object, lab: lab));
        var httpContext = new DefaultHttpContext();
        httpContext.Session = new FakeSession();
        if (isAdmin)
        {
            httpContext.Session.SetString("Role", "Admin");
            httpContext.Session.SetInt32("AdminId", 1);
            httpContext.User = Principal("Admin", 1);
        }
        else if (teacherId.HasValue)
        {
            httpContext.Session.SetString("Role", "Teacher");
            httpContext.Session.SetInt32("TeacherId", teacherId.Value);
            httpContext.User = Principal("Teacher", teacherId.Value);
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };
        controller.TempData = new TempDataDictionary(httpContext, Mock.Of<ITempDataProvider>());
        return controller;
    }

    private static ClaimsPrincipal Principal(string role, int id) => new(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.Role, role),
        new Claim(ClaimTypes.NameIdentifier, id.ToString())
    }, "test"));

    private static AuthorizationFilterContext FilterContext(ClaimsPrincipal principal, string actionName)
    {
        var httpContext = new DefaultHttpContext { User = principal };
        var action = new ControllerActionDescriptor
        {
            MethodInfo = typeof(AdminController).GetMethod(actionName)!
        };
        var actionContext = new ActionContext(httpContext, new RouteData(), action, new ModelStateDictionary());
        return new AuthorizationFilterContext(actionContext, new List<IFilterMetadata>());
    }

    [Fact]
    public async Task AuthorizationFilter_DefaultDeniesTeachersAndVerifiesActiveAccount()
    {
        using var db = GetDbContext();
        db.Teachers.AddRange(
            new Teacher { TeacherId = 10, FirstName = "Active", LastName = "Teacher", Username = "active", PasswordHash = "hash", Status = "" },
            new Teacher { TeacherId = 11, FirstName = "Inactive", LastName = "Teacher", Username = "inactive", PasswordHash = "hash", Status = "Inactive" });
        await db.SaveChangesAsync();
        var filter = new AdminControllerAuthorizationFilter(db);

        var activeShared = FilterContext(Principal("Teacher", 10), nameof(AdminController.Teachers));
        await filter.OnAuthorizationAsync(activeShared);
        Assert.Null(activeShared.Result);

        var activeAdminOnly = FilterContext(Principal("Teacher", 10), nameof(AdminController.Settings));
        await filter.OnAuthorizationAsync(activeAdminOnly);
        Assert.IsType<ForbidResult>(activeAdminOnly.Result);

        var inactiveShared = FilterContext(Principal("Teacher", 11), nameof(AdminController.Teachers));
        await filter.OnAuthorizationAsync(inactiveShared);
        Assert.IsType<ForbidResult>(inactiveShared.Result);

        var adminOnly = FilterContext(Principal("Admin", 1), nameof(AdminController.Settings));
        await filter.OnAuthorizationAsync(adminOnly);
        Assert.Null(adminOnly.Result);
    }

    [Fact]
    public async Task ActiveTeacherFilter_RejectsInactiveTeacher()
    {
        using var db = GetDbContext();
        db.Teachers.AddRange(
            new Teacher { TeacherId = 12, FirstName = "Active", LastName = "Teacher", Username = "active-12", PasswordHash = "hash", Status = "Active" },
            new Teacher { TeacherId = 13, FirstName = "Inactive", LastName = "Teacher", Username = "inactive-13", PasswordHash = "hash", Status = "Inactive" });
        await db.SaveChangesAsync();
        var filter = new ActiveTeacherAuthorizationFilter(db);

        var active = FilterContext(Principal("Teacher", 12), nameof(AdminController.Index));
        await filter.OnAuthorizationAsync(active);
        Assert.Null(active.Result);

        var inactive = FilterContext(Principal("Teacher", 13), nameof(AdminController.Index));
        await filter.OnAuthorizationAsync(inactive);
        Assert.IsType<ForbidResult>(inactive.Result);
    }

    [Theory]
    [InlineData(nameof(AdminController.Index))]
    [InlineData(nameof(AdminController.DeleteTeacher))]
    [InlineData(nameof(AdminController.AssignStudentToClass))]
    [InlineData(nameof(AdminController.BulkCreateStudents))]
    [InlineData(nameof(AdminController.BulkPreviewCsv))]
    [InlineData(nameof(AdminController.ComputerHistory))]
    [InlineData(nameof(AdminController.UpdateWebsiteCategory))]
    [InlineData(nameof(AdminController.SessionRules))]
    public void SharedActions_AreExplicitlyMarked(string actionName)
    {
        Assert.NotNull(typeof(AdminController).GetMethod(actionName)!.GetCustomAttribute<TeacherSharedActionAttribute>());
    }

    [Theory]
    [InlineData(nameof(AdminController.Settings))]
    [InlineData(nameof(AdminController.Roles))]
    [InlineData(nameof(AdminController.LanConfig))]
    [InlineData(nameof(AdminController.Reports))]
    [InlineData(nameof(AdminController.ExportReportsCsv))]
    [InlineData(nameof(AdminController.AuditLogs))]
    [InlineData(nameof(AdminController.SystemLogs))]
    public void AdminOnlyActions_AreNotTeacherMarked(string actionName)
    {
        Assert.Null(typeof(AdminController).GetMethod(actionName)!.GetCustomAttribute<TeacherSharedActionAttribute>());
    }

    [Fact]
    public async Task Index_UnauthorizedUser_RedirectsToLogin()
    {
        using var db = GetDbContext();
        var controller = CreateController(db, isAdmin: false);
        var result = await controller.Index();
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Login", redirect.ActionName);
        Assert.Equal("Account", redirect.ControllerName);
    }

    [Fact]
    public async Task Index_AuthorizedUser_ReturnsViewWithCounts()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.Index();
        Assert.IsType<ViewResult>(result);
    }

    // The dashboard said 3 students while Student Profiles listed 1: it was
    // counting the two that had been removed. Both pages leave them out now.
    [Fact]
    public async Task Index_DoesNotCountRemovedStudents()
    {
        using var db = GetDbContext();
        db.Students.AddRange(
            new Student { StudentNumber = "S-1", Username = "active", FullName = "Still Here", PasswordHash = "h", Status = "Active" },
            new Student { StudentNumber = "S-2", Username = "inactive", FullName = "Deactivated", PasswordHash = "h", Status = "Inactive" },
            new Student { StudentNumber = "S-3", Username = "removed", FullName = "Removed", PasswordHash = "h", Status = RecordStatus.Archived });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        var view = Assert.IsType<ViewResult>(await controller.Index());

        Assert.Equal(2, view.ViewData["StudentCount"]);
    }

    // A teacher started the lab and no student had signed in yet: the Dashboard
    // counted only students' sessions, so the administrator saw "0" and no sign
    // of the lab at all.
    [Fact]
    public async Task Index_ShowsTheLabATeacherStarted_BeforeAnyStudentSignsIn()
    {
        using var db = GetDbContext();
        var teacher = new Teacher { FirstName = "Marc", LastName = "Ponce", Username = "mponce", PasswordHash = "hash", Status = "Active" };
        var rule = new SessionRule { Name = "Computer Class", MaxDurationMinutes = 60 };
        db.Teachers.Add(teacher);
        db.SessionRules.Add(rule);
        await db.SaveChangesAsync();
        var lab = new SessionManagerService(HubMock().Object);
        lab.StartLab(rule.SessionRuleId, teacher.TeacherId);

        var view = Assert.IsType<ViewResult>(await CreateController(db, lab: lab).Index());

        var summary = Assert.IsType<LabSessionSummary>(view.ViewData["Lab"]);
        Assert.True(summary.IsOpen);
        Assert.Equal("Running", summary.Status);
        Assert.Equal("Marc Ponce", summary.StartedBy);
        Assert.Equal("Computer Class", summary.Rule?.Name);
        Assert.Equal(0, summary.SignedInStudents);
    }

    [Fact]
    public async Task Index_ShowsTheLabSessionCardToTeachersOnly()
    {
        using var db = GetDbContext();

        var asAdmin = Assert.IsType<ViewResult>(await CreateController(db).Index());
        var asTeacher = Assert.IsType<ViewResult>(await CreateController(db, isAdmin: false, teacherId: 1).Index());

        Assert.Equal(false, asAdmin.ViewData["ShowLabSessionCard"]);
        Assert.Equal(true, asTeacher.ViewData["ShowLabSessionCard"]);
    }

    [Fact]
    public async Task Index_WithNoLabOpen_SaysSo()
    {
        using var db = GetDbContext();
        var lab = new SessionManagerService(HubMock().Object);
        lab.StartLab(null, teacherId: 7);
        lab.EndSession();

        var view = Assert.IsType<ViewResult>(await CreateController(db, lab: lab).Index());

        var summary = Assert.IsType<LabSessionSummary>(view.ViewData["Lab"]);
        Assert.False(summary.IsOpen);
        Assert.Null(summary.StartedBy);
        Assert.Null(summary.Rule);
    }

    [Fact]
    public async Task Admins_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        await db.Admins.AddAsync(new Admin { Username = "root", FullName = "Root Admin", PasswordHash = "hash", IsActive = true });
        await db.SaveChangesAsync();

        // 1. Create admin
        var createResult = await controller.CreateAdmin(new Admin { Username = "admin2", FullName = "Second Administrator", PasswordHash = "adminPass1234" });
        Assert.IsType<RedirectToActionResult>(createResult);
        var created = await db.Admins.FirstOrDefaultAsync(a => a.Username == "admin2");
        Assert.NotNull(created);
        Assert.True(created.IsActive);

        // 2. Update admin
        var updateResult = await controller.UpdateAdmin(new Admin { Id = created.Id, Username = "admin2", FullName = "Second Admin Updated" }, newPassword: null);
        Assert.IsType<RedirectToActionResult>(updateResult);
        var updated = await db.Admins.FindAsync(created.Id);
        Assert.Equal("Second Admin Updated", updated!.FullName);

        // 3. Delete admin (a non-current account)
        var deleteResult = await controller.DeleteAdmin(created.Id);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Null(await db.Admins.FindAsync(created.Id));
    }

    [Fact]
    public async Task GlobalSessionActions_PersistTransitionsAndAuditThem()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var student = new Student { StudentNumber = "S-GLOBAL", FullName = "Student", Username = "global", PasswordHash = "hash" };
        db.Students.Add(student);
        await db.SaveChangesAsync();
        db.LabSessions.Add(new LabSession { StudentId = student.Id, PCName = "PC-G", Status = "Running", IsActive = true });
        await db.SaveChangesAsync();

        await controller.PauseAllSessions();
        Assert.Equal("Paused", (await db.LabSessions.SingleAsync()).Status);
        await controller.ResumeAllSessions();
        Assert.Equal("Running", (await db.LabSessions.SingleAsync()).Status);
        await controller.EndAllSessions();

        Assert.Equal("Ended", (await db.LabSessions.SingleAsync()).Status);
        Assert.False((await db.LabSessions.SingleAsync()).IsActive);
        Assert.Equal(3, await db.AuditLogs.CountAsync(log => log.Action.StartsWith("Global")));
    }

    [Fact]
    public async Task Teachers_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        db.Teachers.Add(new Teacher { FirstName = "Other", LastName = "Teacher", Username = "other-teacher", PasswordHash = "hash", Status = "Active" });
        await db.SaveChangesAsync();

        // 1. Create Teacher
        var createResult = await controller.CreateTeacher(new Teacher
        {
            FirstName = "Maria",
            LastName = "Santos",
            Username = "msantos",
            PasswordHash = "pass1234",
            Email = "msantos@pardo.edu.ph",
            Status = "Active"
        });
        Assert.IsType<RedirectToActionResult>(createResult);

        var teacher = await db.Teachers.FirstOrDefaultAsync(t => t.Username == "msantos");
        Assert.NotNull(teacher);
        Assert.Equal("Maria", teacher.FirstName);

        // 2. Update Teacher (preserving password when newPassword is blank)
        var updateResult = await controller.UpdateTeacher(new Teacher
        {
            TeacherId = teacher.TeacherId,
            FirstName = "Maria Clara",
            LastName = "Santos",
            Username = "msantos_updated",
            Email = "mclara@pardo.edu.ph",
            Status = "Active"
        }, newPassword: null);
        Assert.IsType<RedirectToActionResult>(updateResult);

        var updatedTeacher = await db.Teachers.FindAsync(teacher.TeacherId);
        Assert.NotNull(updatedTeacher);
        Assert.Equal("Maria Clara", updatedTeacher.FirstName);
        Assert.Equal("msantos_updated", updatedTeacher.Username);
        Assert.NotNull(updatedTeacher.PasswordHash);
        db.RestrictionRules.Add(new RestrictionRule
        {
            TeacherId = teacher.TeacherId,
            IsGlobal = false,
            RuleType = "Website",
            Target = "teacher-rule.test"
        });
        await db.SaveChangesAsync();

        // 3. Delete Teacher
        var deleteResult = await controller.DeleteTeacher(teacher.TeacherId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Equal("Inactive", (await db.Teachers.FindAsync(teacher.TeacherId))?.Status);
        Assert.Single(await db.RestrictionRules.ToListAsync());
    }

    [Fact]
    public async Task CreateTeacher_EmptyUsername_ReturnsErrorMessage()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.CreateTeacher(new Teacher { Username = "" });
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Teachers", redirect.ActionName);
    }

    [Fact]
    public async Task DeleteTeacherWithActiveClass_IsRejected()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var teacher = new Teacher { FirstName = "Maria", LastName = "Santos", Username = "msantos", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var cls = new Class { ClassName = "Grade 6 - Rose", TeacherId = teacher.TeacherId };
        db.Classes.Add(cls);
        await db.SaveChangesAsync();

        var result = await controller.DeleteTeacher(teacher.TeacherId);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.NotNull(await db.Teachers.FindAsync(teacher.TeacherId));
        Assert.Equal(teacher.TeacherId, (await db.Classes.FindAsync(cls.ClassId))?.TeacherId);
    }

    [Fact]
    public async Task Students_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Student
        var createResult = await controller.CreateStudent(new Student
        {
            StudentNumber = "STU-2026-001",
            FullName = "Juan Dela Cruz",
            Username = "jdelacruz",
            PasswordHash = "student123"
        });
        Assert.IsType<RedirectToActionResult>(createResult);

        var student = await db.Students.FirstOrDefaultAsync(s => s.Username == "jdelacruz");
        Assert.NotNull(student);
        Assert.Equal("Juan", student.FirstName);
        Assert.Equal("Dela Cruz", student.LastName);

        // 2. Update Student
        var updateResult = await controller.UpdateStudent(new Student
        {
            Id = student.Id,
            StudentNumber = "STU-2026-001",
            FullName = "Juanito Dela Cruz",
            Username = "jdelacruz"
        }, newPassword: "newpassword123");
        Assert.IsType<RedirectToActionResult>(updateResult);

        var updatedStudent = await db.Students.FindAsync(student.Id);
        Assert.NotNull(updatedStudent);
        Assert.Equal("Juanito Dela Cruz", updatedStudent.FullName);

        // 3. Assign Computer
        var comp = new Computer { LaboratoryStation = "PC-01", Status = "Available" };
        db.Computers.Add(comp);
        await db.SaveChangesAsync();

        var assignResult = await controller.AssignComputer(student.Id, comp.ComputerId);
        Assert.IsType<RedirectToActionResult>(assignResult);

        var assignedComp = await db.Computers.FindAsync(comp.ComputerId);
        Assert.Equal(student.Id.ToString(), assignedComp?.AssignedTo);
        Assert.Equal("Assigned", assignedComp?.Status);

        // 4. Delete Student: removed (archived), with the account and history kept
        var deleteResult = await controller.DeleteStudent(student.Id);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Equal("Archived", (await db.Students.FindAsync(student.Id))?.Status);

        var unassignedComp = await db.Computers.FindAsync(comp.ComputerId);
        Assert.Null(unassignedComp?.AssignedTo);
        Assert.Equal("Available", unassignedComp?.Status);
    }

    [Fact]
    public async Task CreateStudent_EmptyUsername_ReturnsErrorMessage()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.CreateStudent(new Student { Username = "" });
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Students", redirect.ActionName);
    }

    // The admin form follows the Student Profiles rules now: username and ID
    // are generated when blank, and the password must be at least 8 characters.
    [Fact]
    public async Task CreateStudent_GeneratesTheUsernameAndIdWhenLeftBlank()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        await controller.CreateStudent(new Student { FirstName = "Andres", LastName = "Bonifacio", PasswordHash = "katipunan1" });

        var created = await db.Students.SingleAsync();
        Assert.Equal("Andres Bonifacio", created.FullName);
        Assert.False(string.IsNullOrWhiteSpace(created.Username));
        Assert.False(string.IsNullOrWhiteSpace(created.StudentNumber));
        Assert.Equal("Active", created.Status);
    }

    [Fact]
    public async Task CreateStudent_RefusesAPasswordShorterThanEight()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        await controller.CreateStudent(new Student { FirstName = "Short", LastName = "Pass", Username = "short", PasswordHash = "1" });

        Assert.Empty(await db.Students.ToListAsync());
        Assert.Contains("8 characters", controller.TempData["ErrorMessage"] as string);
    }

    [Fact]
    public async Task CreateStudent_CanPlaceTheStudentInAClass()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var teacher = new Teacher { FirstName = "T", LastName = "One", Username = "t-one", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var cls = new Class { ClassName = "Grade 6 - Rizal", TeacherId = teacher.TeacherId };
        db.Classes.Add(cls);
        await db.SaveChangesAsync();

        await controller.CreateStudent(new Student { FirstName = "Gabriela", LastName = "Silang", PasswordHash = "ilocos1763" }, cls.ClassId);

        var created = await db.Students.SingleAsync();
        Assert.Equal(cls.ClassId, created.ClassId);
        Assert.Single(await db.ClassStudents.Where(cs => cs.ClassId == cls.ClassId && cs.StudentId == created.Id).ToListAsync());
    }

    [Fact]
    public async Task Classes_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var teacher = new Teacher
        {
            FirstName = "Maria",
            LastName = "Santos",
            Username = "msantos",
            PasswordHash = "hash",
            Status = "Active"
        };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();

        // 1. Create Class
        var createResult = await controller.CreateClass(new Class
        {
            ClassName = "Grade 6 - Sampaguita",
            Section = "Section A",
            Subject = "Computer Education",
            GradeLevel = "Grade 6",
            Schedule = "M/W 8:00 AM",
            TeacherId = teacher.TeacherId
        });
        Assert.IsType<RedirectToActionResult>(createResult);

        var cls = await db.Classes.FirstOrDefaultAsync(c => c.ClassName == "Grade 6 - Sampaguita");
        Assert.NotNull(cls);

        // 2. Add Student to Class
        var addStudentResult = await controller.AddStudentToClass(cls.ClassId, "Pedro", "Penduko", "ppenduko", "pass1234");
        Assert.IsType<RedirectToActionResult>(addStudentResult);

        var student = await db.Students.FirstOrDefaultAsync(s => s.Username == "ppenduko");
        Assert.NotNull(student);
        Assert.Equal(cls.ClassId, student.ClassId);

        // 3. Archive Class
        var archiveResult = await controller.ArchiveClass(cls.ClassId);
        Assert.IsType<RedirectToActionResult>(archiveResult);
        var archivedClass = await db.Classes.FindAsync(cls.ClassId);
        Assert.True(archivedClass?.IsArchived);

        // 4. Delete Class
        var deleteResult = await controller.DeleteClass(cls.ClassId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Null(await db.Classes.FindAsync(cls.ClassId));
    }

    [Fact]
    public async Task CreateClass_EmptyClassName_ReturnsErrorMessage()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.CreateClass(new Class { ClassName = "" });
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Classes", redirect.ActionName);
    }

    [Fact]
    public async Task BulkCreateStudents_CreatesProfilesWithoutClassAssignment()
    {
        using var db = GetDbContext();
        var controller = CreateController(db, isAdmin: false, teacherId: 7);

        var result = await controller.BulkCreateStudents(
            new List<string> { "Ana", "Ben" },
            new List<string> { "Reyes", "Cruz" },
            new List<string> { "ana.reyes", "" },
            new List<string> { "secret12", "secret23" });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Students", redirect.ActionName);
        var students = await db.Students.ToListAsync();
        Assert.Equal(2, students.Count);
        Assert.All(students, student => Assert.Null(student.ClassId));
        Assert.Empty(await db.ClassStudents.ToListAsync());
    }

    [Fact]
    public async Task Computers_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Computer
        var createResult = await controller.CreateComputer(new Computer
        {
            LaboratoryStation = "PC-Lab-10",
            Status = "Available"
        });
        Assert.IsType<RedirectToActionResult>(createResult);

        var computer = await db.Computers.FirstOrDefaultAsync(c => c.LaboratoryStation == "PC-Lab-10");
        Assert.NotNull(computer);

        // 2. Update Computer
        var updateResult = await controller.UpdateComputer(new Computer
        {
            ComputerId = computer.ComputerId,
            LaboratoryStation = "PC-Lab-10",
            Status = "Maintenance"
        });
        Assert.IsType<RedirectToActionResult>(updateResult);

        var updatedComp = await db.Computers.FindAsync(computer.ComputerId);
        Assert.Equal("Maintenance", updatedComp?.Status);

        // 3. Delete Computer
        var deleteResult = await controller.DeleteComputer(computer.ComputerId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Equal("Archived", (await db.Computers.FindAsync(computer.ComputerId))?.Status);
    }

    [Fact]
    public async Task CreateComputer_EmptyStation_ReturnsErrorMessage()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.CreateComputer(new Computer { LaboratoryStation = "" });
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Computers", redirect.ActionName);
    }

    [Fact]
    public async Task Roles_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Role
        var createResult = await controller.CreateRole(new Role { Name = "Lab Assistant", Description = "Assistant role" });
        Assert.IsType<RedirectToActionResult>(createResult);

        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == "Lab Assistant");
        Assert.NotNull(role);

        // 2. Delete Role
        var deleteResult = await controller.DeleteRole(role.RoleId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Null(await db.Roles.FindAsync(role.RoleId));
    }

    [Fact]
    public async Task CreateRole_EmptyName_ReturnsErrorMessage()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var result = await controller.CreateRole(new Role { Name = "" });
        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Roles", redirect.ActionName);
    }

    [Fact]
    public async Task Restrictions_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Restriction
        var createResult = await controller.CreateRestriction(new RestrictionRule { RuleType = "BlockWebsite", Target = "facebook.com" });
        Assert.IsType<RedirectToActionResult>(createResult);

        var rule = await db.RestrictionRules.FirstOrDefaultAsync(r => r.Target == "facebook.com");
        Assert.NotNull(rule);

        // 2. Delete Restriction
        var deleteResult = await controller.DeleteRestriction(rule.RestrictionRuleId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Null(await db.RestrictionRules.FindAsync(rule.RestrictionRuleId));
    }

    // ---------- Workstation assignment by student ----------

    // A workstation's assignment is the student's record number, which the page
    // used to print as "Student #3". It shows the username now, and the form
    // picks from the students instead of taking a number typed by hand.
    [Fact]
    public async Task Computers_ShowsTheAssignedStudentByUsername()
    {
        using var db = GetDbContext();
        var student = new Student { StudentNumber = "S-100", Username = "areyes", FirstName = "Andrea", LastName = "Reyes", PasswordHash = "h" };
        var removed = new Student { StudentNumber = "S-101", Username = "gone", FirstName = "Gone", LastName = "Away", PasswordHash = "h", Status = RecordStatus.Archived };
        db.Students.AddRange(student, removed);
        await db.SaveChangesAsync();
        db.Computers.Add(new Computer { LaboratoryStation = "Lab3-Pc4", AssignedTo = student.Id.ToString() });
        await db.SaveChangesAsync();

        var view = Assert.IsType<ViewResult>(await CreateController(db).Computers());

        var assigned = Assert.IsAssignableFrom<IDictionary<string, (string Username, string FullName)>>(view.ViewData["AssignedStudents"]);
        Assert.Equal(("areyes", "Andrea Reyes"), assigned[student.Id.ToString()]);
        var assignable = Assert.IsAssignableFrom<IReadOnlyList<(string Id, string Username, string FullName)>>(view.ViewData["AssignableStudents"]);
        Assert.Contains(assignable, s => s.Username == "areyes");
        Assert.DoesNotContain(assignable, s => s.Username == "gone");
    }

    [Fact]
    public async Task UpdateComputer_AssignsTheStudentAndReleasesTheirOtherWorkstation()
    {
        using var db = GetDbContext();
        var student = new Student { StudentNumber = "S-102", Username = "cmendoza", FirstName = "Carlo", LastName = "Mendoza", PasswordHash = "h" };
        db.Students.Add(student);
        await db.SaveChangesAsync();
        var key = student.Id.ToString();
        var previous = new Computer { LaboratoryStation = "Lab3-Pc1", AssignedTo = key, Status = "Available" };
        var target = new Computer { LaboratoryStation = "Lab3-Pc4", Status = "Available" };
        db.Computers.AddRange(previous, target);
        await db.SaveChangesAsync();

        await CreateController(db).UpdateComputer(new Computer { ComputerId = target.ComputerId, LaboratoryStation = "Lab3-Pc4", Status = "Available", AssignedTo = key });

        Assert.Equal(key, (await db.Computers.FindAsync(target.ComputerId))!.AssignedTo);
        Assert.Null((await db.Computers.FindAsync(previous.ComputerId))!.AssignedTo);
    }

    [Theory]
    [InlineData("S-99")]      // a student number typed by hand, not a student
    [InlineData("424242")]    // no such student
    public async Task UpdateComputer_RefusesAnAssignmentThatIsNotAStudent(string assignedTo)
    {
        using var db = GetDbContext();
        var computer = new Computer { LaboratoryStation = "Lab3-Pc4", Status = "Available" };
        db.Computers.Add(computer);
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        await controller.UpdateComputer(new Computer { ComputerId = computer.ComputerId, LaboratoryStation = "Lab3-Pc4", Status = "Maintenance", AssignedTo = assignedTo });

        var saved = (await db.Computers.FindAsync(computer.ComputerId))!;
        Assert.Null(saved.AssignedTo);
        Assert.Equal("Available", saved.Status);
        Assert.Equal("Choose the assigned student from the list.", controller.TempData["ErrorMessage"]);
    }

    [Fact]
    public async Task CreateComputer_RefusesARemovedStudent()
    {
        using var db = GetDbContext();
        var removed = new Student { StudentNumber = "S-103", Username = "gone", FirstName = "Gone", LastName = "Away", PasswordHash = "h", Status = RecordStatus.Archived };
        db.Students.Add(removed);
        await db.SaveChangesAsync();

        await CreateController(db).CreateComputer(new Computer { LaboratoryStation = "Lab3-Pc9", AssignedTo = removed.Id.ToString() });

        Assert.Empty(db.Computers);
    }

    // "facebook.com" whitelisted as an Application was saved, and did nothing -
    // application rules are not enforced - so the whitelist looked broken.
    [Fact]
    public async Task CreateWhitelist_RefusesAWebsiteSavedAsAnApplication()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        var result = await controller.CreateWhitelist(new RestrictionRule { RuleType = "Application", Target = "facebook.com", IsActive = true });

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Empty(db.RestrictionRules);
        Assert.Contains("is a website address", controller.TempData["ErrorMessage"]?.ToString());
    }

    [Theory]
    [InlineData("Website", "facebook.com")]
    [InlineData("Application", "chrome.exe")]
    [InlineData("Application", "Microsoft.Photos")]
    public async Task CreateWhitelist_KeepsSensibleTypeAndTargetPairs(string ruleType, string target)
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        await controller.CreateWhitelist(new RestrictionRule { RuleType = ruleType, Target = target, IsActive = true });

        var rule = await db.RestrictionRules.SingleAsync();
        Assert.Equal(ruleType, rule.RuleType);
        Assert.Equal("Allow", rule.Mode);
    }

    [Fact]
    public async Task UpdateWhitelist_RefusesTurningAWebsiteIntoAnApplication()
    {
        using var db = GetDbContext();
        var existing = new RestrictionRule { RuleType = "Website", Target = "facebook.com", Mode = "Allow", IsGlobal = true, IsActive = true };
        db.RestrictionRules.Add(existing);
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        await controller.UpdateWhitelist(new RestrictionRule { RestrictionRuleId = existing.RestrictionRuleId, RuleType = "Application", Target = "facebook.com", IsGlobal = true, IsActive = true });

        Assert.Equal("Website", (await db.RestrictionRules.SingleAsync()).RuleType);
        Assert.Contains("is a website address", controller.TempData["ErrorMessage"]?.ToString());
    }

    [Fact]
    public async Task TeacherCreatedRestriction_IsForcedGlobalAndOwnerless()
    {
        using var db = GetDbContext();
        var actor = new Teacher { TeacherId = 60, FirstName = "Policy", LastName = "Teacher", Username = "policy-teacher", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(actor);
        await db.SaveChangesAsync();
        var controller = CreateController(db, isAdmin: false, teacherId: actor.TeacherId);

        await controller.CreateRestriction(new RestrictionRule
        {
            RuleType = "Website",
            Target = "example.test",
            Mode = "Block",
            IsGlobal = false,
            TeacherId = actor.TeacherId,
            IsActive = true
        });

        var rule = await db.RestrictionRules.SingleAsync();
        Assert.True(rule.IsGlobal);
        Assert.Null(rule.TeacherId);
    }

    [Fact]
    public async Task Blacklists_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Blacklist
        var createResult = await controller.CreateBlacklist(new BlacklistItem { TargetType = "Process", Value = "game.exe" });
        Assert.IsType<RedirectToActionResult>(createResult);

        var item = await db.BlacklistItems.FirstOrDefaultAsync(b => b.Value == "game.exe");
        Assert.NotNull(item);

        // 2. Delete Blacklist
        var deleteResult = await controller.DeleteBlacklist(item.BlacklistItemId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.Null(await db.BlacklistItems.FindAsync(item.BlacklistItemId));
    }

    [Fact]
    public async Task SessionRules_CRUD_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        // 1. Create Session Rule
        var createResult = await controller.CreateSessionRule(new SessionRule { Name = "Exam Rule", MaxDurationMinutes = 60, IsDefault = true });
        Assert.IsType<RedirectToActionResult>(createResult);

        var rule = await db.SessionRules.FirstOrDefaultAsync(r => r.Name == "Exam Rule");
        Assert.NotNull(rule);
        Assert.True(rule.IsDefault);

        // 2. Delete Session Rule
        var deleteResult = await controller.DeleteSessionRule(rule.SessionRuleId);
        Assert.IsType<RedirectToActionResult>(deleteResult);
        Assert.False((await db.SessionRules.FindAsync(rule.SessionRuleId))?.IsActive);
    }

    [Fact]
    public async Task UpdateSessionRule_UpdatesAndDeactivatesWithoutChangingIdentity()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var rule = new SessionRule { Name = "Old", MaxDurationMinutes = 30, IsActive = true };
        db.SessionRules.Add(rule);
        await db.SaveChangesAsync();

        await controller.UpdateSessionRule(new SessionRule
        {
            SessionRuleId = rule.SessionRuleId,
            Name = "Updated",
            MaxDurationMinutes = 90,
            AllowPause = false,
            AllowRemoteControl = false,
            IsActive = false
        });

        var updated = await db.SessionRules.FindAsync(rule.SessionRuleId);
        Assert.Equal("Updated", updated?.Name);
        Assert.Equal(90, updated?.MaxDurationMinutes);
        Assert.False(updated?.IsActive);
    }

    [Fact]
    public void LanConfig_IsDetectedReadOnlyStatus()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        controller.HttpContext.Request.Scheme = "https";
        controller.HttpContext.Request.Host = new HostString("cams.test", 5000);

        Assert.IsType<ViewResult>(controller.LanConfig());
        Assert.Equal("https://cams.test:5000", controller.ViewBag.DetectedEndpoint);
        Assert.Empty(db.LanConfigurations);
    }

    [Fact]
    public async Task ExportAuditCsv_ReturnsFileResult()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        db.AuditLogs.Add(new AuditLog { Action = "Test", Details = "Testing audit", Timestamp = DateTime.Now });
        await db.SaveChangesAsync();

        var result = await controller.ExportAuditCsv();
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/csv; charset=utf-8", fileResult.ContentType);
    }

    [Fact]
    public async Task ExportReportsCsv_ReturnsFileResult()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        db.LabSessions.Add(new LabSession { StartTime = DateTime.Now, Status = "Ended" });
        await db.SaveChangesAsync();

        var result = await controller.ExportReportsCsv();
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/csv; charset=utf-8", fileResult.ContentType);
    }

    [Fact]
    public async Task ExportUsageCsv_ReturnsFileResult()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        db.UsageLogs.Add(new UsageLog { AppName = "chrome.exe", Timestamp = DateTime.Now });
        await db.SaveChangesAsync();

        var result = await controller.ExportUsageCsv(null, null);
        var fileResult = Assert.IsType<FileContentResult>(result);
        Assert.Equal("text/csv; charset=utf-8", fileResult.ContentType);
    }

    [Fact]
    public async Task ClassDetails_ReturnsViewResult()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var cls = new Class { ClassName = "Grade 8 - Daisy" };
        db.Classes.Add(cls);
        await db.SaveChangesAsync();

        var result = await controller.ClassDetails(cls.ClassId);
        Assert.IsType<ViewResult>(result);
    }

    [Fact]
    public async Task EnrollAndRemoveStudent_WorksFlawlessly()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        var teacher = new Teacher { FirstName = "Maria", LastName = "Santos", Username = "msantos", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var cls = new Class { ClassName = "Grade 9 - Lily", TeacherId = teacher.TeacherId };
        var student = new Student { FullName = "Maria Clara", Username = "mclara", PasswordHash = "hash" };
        db.Classes.Add(cls);
        db.Students.Add(student);
        await db.SaveChangesAsync();

        // 1. Enroll
        var enrollResult = await controller.EnrollStudent(cls.ClassId, student.Id);
        Assert.IsType<RedirectToActionResult>(enrollResult);

        var enrolled = await db.Students.FindAsync(student.Id);
        Assert.Equal(cls.ClassId, enrolled?.ClassId);

        // 2. Remove
        var removeResult = await controller.RemoveStudent(cls.ClassId, student.Id);
        Assert.IsType<RedirectToActionResult>(removeResult);

        var removed = await db.Students.FindAsync(student.Id);
        Assert.Null(removed?.ClassId);
    }

    // ---------- Bulk delete ----------

    [Fact]
    public async Task BulkDeleteStudents_RemovesEveryTickedStudentAndNoOneElse()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var first = new Student { StudentNumber = "B-1", FullName = "First Pick", Username = "first", PasswordHash = "hash", Status = "Active" };
        var second = new Student { StudentNumber = "B-2", FullName = "Second Pick", Username = "second", PasswordHash = "hash", Status = "Active" };
        var stays = new Student { StudentNumber = "B-3", FullName = "Not Ticked", Username = "stays", PasswordHash = "hash", Status = "Active" };
        db.Students.AddRange(first, second, stays);
        await db.SaveChangesAsync();
        db.Computers.Add(new Computer { LaboratoryStation = "PC-21", Status = "Assigned", AssignedTo = first.Id.ToString() });
        await db.SaveChangesAsync();

        // A double-posted id counts once.
        var result = await controller.BulkDeleteStudents(new List<int> { first.Id, second.Id, first.Id });

        Assert.Equal("Students", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("Archived", (await db.Students.FindAsync(first.Id))?.Status);
        Assert.Equal("Archived", (await db.Students.FindAsync(second.Id))?.Status);
        Assert.Equal("Active", (await db.Students.FindAsync(stays.Id))?.Status);
        Assert.Null((await db.Computers.SingleAsync()).AssignedTo);
        Assert.StartsWith("2 students removed.", controller.TempData["Message"] as string);
        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "ArchiveStudents");
        Assert.Contains("First Pick", audit.Details);
        Assert.Contains("Second Pick", audit.Details);
    }

    [Fact]
    public async Task BulkDeleteStudents_FromAClassRoster_ReturnsToThatClass()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var cls = new Class { ClassName = "Grade 6 - Sampaguita" };
        db.Classes.Add(cls);
        await db.SaveChangesAsync();
        var student = new Student { StudentNumber = "B-4", FullName = "In Class", Username = "inclass", PasswordHash = "hash", Status = "Active", ClassId = cls.ClassId };
        db.Students.Add(student);
        await db.SaveChangesAsync();
        await controller.EnrollStudent(cls.ClassId, student.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(await controller.BulkDeleteStudents(new List<int> { student.Id }, cls.ClassId));

        Assert.Equal("ClassDetails", redirect.ActionName);
        Assert.Equal(cls.ClassId, redirect.RouteValues?["id"]);
        var archived = await db.Students.FindAsync(student.Id);
        Assert.Equal("Archived", archived?.Status);
        Assert.Null(archived?.ClassId);
        Assert.False(await db.ClassStudents.AnyAsync(cs => cs.StudentId == student.Id));
    }

    [Fact]
    public async Task BulkDeleteStudents_WithNothingTicked_ChangesNothing()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        db.Students.Add(new Student { StudentNumber = "B-5", FullName = "Untouched", Username = "untouched", PasswordHash = "hash", Status = "Active" });
        await db.SaveChangesAsync();

        await controller.BulkDeleteStudents(null);

        Assert.Equal("Select at least one student first.", controller.TempData["ErrorMessage"]);
        Assert.Equal("Active", (await db.Students.SingleAsync()).Status);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "ArchiveStudents"));
    }

    [Fact]
    public async Task BulkRemoveStudents_TakesTheTickedStudentsOutOfTheClassAndKeepsTheirAccounts()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var teacher = new Teacher { FirstName = "Marc", LastName = "Ponce", Username = "mponce", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var cls = new Class { ClassName = "Grade 5 - Opal", TeacherId = teacher.TeacherId };
        db.Classes.Add(cls);
        var leaving = new Student { StudentNumber = "R-1", FullName = "Leaving One", Username = "leaving1", PasswordHash = "hash", Status = "Active" };
        var alsoLeaving = new Student { StudentNumber = "R-2", FullName = "Leaving Two", Username = "leaving2", PasswordHash = "hash", Status = "Active" };
        var staying = new Student { StudentNumber = "R-3", FullName = "Staying", Username = "staying", PasswordHash = "hash", Status = "Active" };
        db.Students.AddRange(leaving, alsoLeaving, staying);
        await db.SaveChangesAsync();
        foreach (var student in new[] { leaving, alsoLeaving, staying })
            await controller.EnrollStudent(cls.ClassId, student.Id);

        var redirect = Assert.IsType<RedirectToActionResult>(
            await controller.BulkRemoveStudents(cls.ClassId, new List<int> { leaving.Id, alsoLeaving.Id }));

        Assert.Equal("ClassDetails", redirect.ActionName);
        Assert.Null((await db.Students.FindAsync(leaving.Id))?.ClassId);
        Assert.Null((await db.Students.FindAsync(alsoLeaving.Id))?.ClassId);
        Assert.Equal(cls.ClassId, (await db.Students.FindAsync(staying.Id))?.ClassId);
        Assert.All(await db.Students.ToListAsync(), s => Assert.Equal("Active", s.Status));
        Assert.Equal("2 students removed from the class. Their accounts are kept.", controller.TempData["Message"]);
    }

    [Fact]
    public async Task UnlockAccount_ClearsLockoutForEveryAccountRole()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var lockout = DateTime.UtcNow.AddMinutes(10);
        var admin = new Admin { Id = 1, Username = "admin", FullName = "Admin", PasswordHash = "hash", FailedLoginAttempts = 3, LockoutEndUtc = lockout };
        var teacher = new Teacher { TeacherId = 2, FirstName = "Locked", LastName = "Teacher", Username = "teacher", PasswordHash = "hash", FailedLoginAttempts = 4, LockoutEndUtc = lockout };
        var student = new Student { Id = 3, StudentNumber = "S-LOCK", FullName = "Locked Student", Username = "student", PasswordHash = "hash", FailedLoginAttempts = 2, LockoutEndUtc = lockout };
        db.AddRange(admin, teacher, student);
        await db.SaveChangesAsync();

        Assert.IsType<RedirectToActionResult>(await controller.UnlockAccount(AccountRole.Admin, admin.Id));
        Assert.IsType<RedirectToActionResult>(await controller.UnlockAccount(AccountRole.Teacher, teacher.TeacherId));
        Assert.IsType<RedirectToActionResult>(await controller.UnlockAccount(AccountRole.Student, student.Id));

        Assert.Equal(0, admin.FailedLoginAttempts);
        Assert.Null(admin.LockoutEndUtc);
        Assert.Equal(0, teacher.FailedLoginAttempts);
        Assert.Null(teacher.LockoutEndUtc);
        Assert.Equal(0, student.FailedLoginAttempts);
        Assert.Null(student.LockoutEndUtc);
        Assert.Equal(3, await db.AuditLogs.CountAsync(log => log.Action == "UnlockAccount"));
    }

    [Fact]
    public async Task SetAccountActive_RejectsDeactivatingLastActiveAdmin()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var admin = new Admin { Id = 1, Username = "only-admin", FullName = "Only Admin", PasswordHash = "hash", IsActive = true };
        db.Admins.Add(admin);
        await db.SaveChangesAsync();

        var result = await controller.SetAccountActive(AccountRole.Admin, admin.Id, false);

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AdminController.AdminAccounts), redirect.ActionName);
        Assert.True((await db.Admins.FindAsync(admin.Id))?.IsActive);
        Assert.Empty(await db.AuditLogs.Where(log => log.Action == "DeactivateAccount").ToListAsync());
    }

    [Fact]
    public async Task SetAccountActive_UpdatesAdminTeacherAndStudentSafely()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var currentAdmin = new Admin { Id = 1, Username = "current", FullName = "Current", PasswordHash = "hash", IsActive = true };
        var otherAdmin = new Admin { Id = 2, Username = "other", FullName = "Other", PasswordHash = "hash", IsActive = false };
        var teacher = new Teacher { TeacherId = 3, FirstName = "A", LastName = "Teacher", Username = "teacher", PasswordHash = "hash", Status = "Active" };
        var otherTeacher = new Teacher { TeacherId = 5, FirstName = "Other", LastName = "Teacher", Username = "other-teacher", PasswordHash = "hash", Status = "Active" };
        var student = new Student { Id = 4, StudentNumber = "S-STATE", FullName = "A Student", Username = "student", PasswordHash = "hash", Status = "Active" };
        db.AddRange(currentAdmin, otherAdmin, teacher, otherTeacher, student);
        await db.SaveChangesAsync();

        await controller.SetAccountActive(AccountRole.Admin, otherAdmin.Id, true);
        await controller.SetAccountActive(AccountRole.Teacher, teacher.TeacherId, false);
        await controller.SetAccountActive(AccountRole.Student, student.Id, false);

        Assert.True(otherAdmin.IsActive);
        Assert.Equal("Inactive", teacher.Status);
        Assert.Equal("Inactive", student.Status);
        Assert.Equal(3, await db.AuditLogs.CountAsync(log => log.Action == "ActivateAccount" || log.Action == "DeactivateAccount"));
    }

    [Fact]
    public async Task SetAccountActive_RejectsTeacherWithActiveClass()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var teacher = new Teacher { TeacherId = 5, FirstName = "Busy", LastName = "Teacher", Username = "busy", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        db.Classes.Add(new Class { ClassName = "Active Class", TeacherId = teacher.TeacherId });
        await db.SaveChangesAsync();

        var result = await controller.SetAccountActive(AccountRole.Teacher, teacher.TeacherId, false);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal("Active", teacher.Status);
    }

    [Fact]
    public async Task TeacherActor_CannotManageSelfOrTargetAdminThroughGenericActions()
    {
        using var db = GetDbContext();
        var actor = new Teacher
        {
            TeacherId = 20,
            FirstName = "Actor",
            LastName = "Teacher",
            Username = "actor",
            PasswordHash = "hash",
            Status = "Active",
            FailedLoginAttempts = 3,
            LockoutEndUtc = DateTime.UtcNow.AddMinutes(10)
        };
        var peer = new Teacher { TeacherId = 21, FirstName = "Peer", LastName = "Teacher", Username = "peer", PasswordHash = "hash", Status = "Active" };
        var admin = new Admin { Id = 30, Username = "admin-target", FullName = "Admin", PasswordHash = "hash", IsActive = true };
        db.AddRange(actor, peer, admin);
        await db.SaveChangesAsync();
        var controller = CreateController(db, isAdmin: false, teacherId: actor.TeacherId);

        await controller.UpdateTeacher(new Teacher { TeacherId = actor.TeacherId, Username = "changed", Status = "Inactive" }, "new-password");
        await controller.UnlockAccount(AccountRole.Teacher, actor.TeacherId);
        await controller.SetAccountActive(AccountRole.Teacher, actor.TeacherId, false);
        await controller.DeleteTeacher(actor.TeacherId);

        Assert.Equal("actor", actor.Username);
        Assert.Equal("Active", actor.Status);
        Assert.Equal(3, actor.FailedLoginAttempts);
        Assert.NotNull(actor.LockoutEndUtc);
        Assert.IsType<ForbidResult>(await controller.UnlockAccount(AccountRole.Admin, admin.Id));
        Assert.IsType<ForbidResult>(await controller.SetAccountActive(AccountRole.Admin, admin.Id, false));
        Assert.True(admin.IsActive);
    }

    [Fact]
    public async Task LastActiveTeacher_CannotBeDeactivatedOrDeleted()
    {
        using var db = GetDbContext();
        var teacher = new Teacher { TeacherId = 40, FirstName = "Last", LastName = "Teacher", Username = "last", PasswordHash = "hash", Status = "" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var controller = CreateController(db, isAdmin: false, teacherId: teacher.TeacherId);

        await controller.SetAccountActive(AccountRole.Teacher, teacher.TeacherId, false);
        Assert.Equal("", teacher.Status);

        await controller.UpdateTeacher(new Teacher { TeacherId = teacher.TeacherId, Username = teacher.Username, Status = "Inactive" }, null);
        Assert.Equal("", teacher.Status);

        await controller.DeleteTeacher(teacher.TeacherId);
        Assert.Equal("", teacher.Status);
    }

    [Fact]
    public async Task TeacherActor_AuditAndComputerHistoryUseTeacherIdentity()
    {
        using var db = GetDbContext();
        var actor = new Teacher { TeacherId = 50, FirstName = "Audit", LastName = "Teacher", Username = "audit-teacher", PasswordHash = "hash", Status = "Active" };
        var computer = new Computer { LaboratoryStation = "PC-AUDIT", Status = "Available" };
        db.AddRange(actor, computer);
        await db.SaveChangesAsync();
        var controller = CreateController(db, isAdmin: false, teacherId: actor.TeacherId);

        await controller.UpdateComputer(new Computer { ComputerId = computer.ComputerId, LaboratoryStation = computer.LaboratoryStation, Status = "Maintenance" });

        var audit = await db.AuditLogs.SingleAsync(log => log.Action == "UpdateComputer");
        Assert.Equal("Teacher", audit.UserType);
        Assert.Equal(actor.TeacherId, audit.UserId);
        var history = await db.ComputerStatusHistories.SingleAsync();
        Assert.Equal("Teacher", history.ChangedByType);
        Assert.Equal(actor.TeacherId, history.ChangedById);
    }

    [Fact]
    public async Task ChangePassword_VerifiesCurrentPasswordAndCreatesAudit()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);
        var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<object>();
        var admin = new Admin
        {
            Id = 1,
            Username = "admin",
            FullName = "Admin",
            PasswordHash = hasher.HashPassword(new object(), "old-password")
        };
        db.Admins.Add(admin);
        await db.SaveChangesAsync();

        var result = await controller.ChangePassword(new PasswordChangeInput
        {
            CurrentPassword = "old-password",
            NewPassword = "new-password",
            ConfirmPassword = "new-password"
        });

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(
            Microsoft.AspNetCore.Identity.PasswordVerificationResult.Success,
            hasher.VerifyHashedPassword(new object(), admin.PasswordHash, "new-password"));
        Assert.NotNull(await db.AuditLogs.FirstOrDefaultAsync(log => log.Action == "PasswordChanged" && log.UserType == "Admin"));
    }


    // ---------- Account settings: the signed-in administrator's own account ----------

    [Fact]
    public async Task Settings_ShowsTheSignedInAdministratorsOwnAccount()
    {
        using var db = GetDbContext();
        db.Admins.AddRange(
            new Admin { Id = 1, Username = "admin", FullName = "The Admin", PasswordHash = "hash" },
            new Admin { Id = 2, Username = "other", FullName = "Another Admin", PasswordHash = "hash" });
        await db.SaveChangesAsync();

        var view = Assert.IsType<ViewResult>(await CreateController(db).Settings());

        var settings = Assert.IsType<AccountSettingsViewModel>(view.Model);
        Assert.False(settings.IsTeacher);
        Assert.Equal("Admin", settings.Controller);
        Assert.Equal("The Admin", settings.Profile.FullName);
        Assert.Equal("admin", settings.Profile.Username);
    }

    [Fact]
    public async Task AdminAccounts_ListsEveryAdministrator()
    {
        using var db = GetDbContext();
        db.Admins.AddRange(
            new Admin { Id = 1, Username = "admin", FullName = "The Admin", PasswordHash = "hash" },
            new Admin { Id = 2, Username = "other", FullName = "Another Admin", PasswordHash = "hash" });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        Assert.IsType<ViewResult>(await controller.AdminAccounts());

        var admins = Assert.IsAssignableFrom<IEnumerable<Admin>>((object)controller.ViewBag.Admins);
        Assert.Equal(2, admins.Count());
    }

    [Theory]
    [InlineData(nameof(AdminController.AdminAccounts))]
    [InlineData(nameof(AdminController.UpdateProfile))]
    [InlineData(nameof(AdminController.ChangePassword))]
    public void TheAdministratorsOwnPages_AreNotSharedWithATeacher(string actionName)
    {
        Assert.Null(typeof(AdminController).GetMethod(actionName)!.GetCustomAttribute<TeacherSharedActionAttribute>());
    }

    [Fact]
    public async Task UpdateProfile_SavesTheAdministratorsOwnDetails()
    {
        using var db = GetDbContext();
        db.Admins.Add(new Admin { Id = 1, Username = "admin", FullName = "Old Name", PasswordHash = "hash" });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        var result = await controller.UpdateProfile(new AccountProfileInput { FullName = "  New Name ", Username = " head-admin " });

        var redirect = Assert.IsType<RedirectToActionResult>(result);
        Assert.Equal(nameof(AdminController.Settings), redirect.ActionName);
        var admin = await db.Admins.SingleAsync();
        Assert.Equal("New Name", admin.FullName);
        Assert.Equal("head-admin", admin.Username);
        // The page header shows the session's name, so it follows the change.
        Assert.Equal("New Name", controller.HttpContext.Session.GetString("AdminName"));
        Assert.NotNull(await db.AuditLogs.SingleOrDefaultAsync(log => log.Action == "UpdateOwnProfile" && log.UserType == "Admin"));
    }

    [Theory]
    [InlineData("", "admin")]
    [InlineData("A Name", "")]
    [InlineData("A Name", "taken")]
    public async Task UpdateProfile_RefusesAnEmptyOrTakenValue(string fullName, string username)
    {
        using var db = GetDbContext();
        db.Admins.Add(new Admin { Id = 1, Username = "admin", FullName = "Old Name", PasswordHash = "hash" });
        db.Teachers.Add(new Teacher { FirstName = "T", LastName = "One", Username = "taken", PasswordHash = "hash" });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        await controller.UpdateProfile(new AccountProfileInput { FullName = fullName, Username = username });

        var admin = await db.Admins.SingleAsync();
        Assert.Equal("Old Name", admin.FullName);
        Assert.Equal("admin", admin.Username);
        Assert.NotNull(controller.TempData["ErrorMessage"]);
        Assert.Empty(await db.AuditLogs.ToListAsync());
    }

    // ---------- Active or inactive is the Deactivate / Activate button's alone ----------

    [Theory]
    [InlineData(nameof(AdminController.CreateTeacher))]
    [InlineData(nameof(AdminController.UpdateTeacher))]
    [InlineData(nameof(AdminController.UpdateStudent))]
    public void SavingAnAccountForm_DoesNotBindItsStatus(string actionName)
    {
        var bound = typeof(AdminController).GetMethod(actionName)!.GetParameters()[0].GetCustomAttribute<BindAttribute>();

        Assert.NotNull(bound);
        Assert.DoesNotContain("Status", bound!.Include);
    }

    [Fact]
    public async Task UpdateTeacher_LeavesTheAccountStatusAlone()
    {
        using var db = GetDbContext();
        var teacher = new Teacher { FirstName = "Was", LastName = "Inactive", Username = "inactive-teacher", PasswordHash = "hash", Status = "Inactive" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();

        await CreateController(db).UpdateTeacher(
            new Teacher { TeacherId = teacher.TeacherId, FirstName = "Renamed", LastName = "Inactive", Username = "inactive-teacher", Status = "Active" }, null);

        Assert.Equal("Renamed", teacher.FirstName);
        Assert.Equal("Inactive", teacher.Status);
    }

    [Fact]
    public async Task CreateTeacher_AlwaysStartsActive()
    {
        using var db = GetDbContext();

        await CreateController(db).CreateTeacher(
            new Teacher { FirstName = "New", LastName = "Teacher", Username = "new-teacher", PasswordHash = "password1", Status = "Inactive" });

        Assert.Equal("Active", (await db.Teachers.SingleAsync()).Status);
    }

    [Fact]
    public async Task UpdateStudent_KeepsTheStatusTheClassAndTheAdviser()
    {
        using var db = GetDbContext();
        var teacher = new Teacher { FirstName = "Class", LastName = "Teacher", Username = "class-teacher", PasswordHash = "hash", Status = "Active" };
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();
        var cls = new Class { ClassName = "Grade 5 - Sampaguita", TeacherId = teacher.TeacherId };
        db.Classes.Add(cls);
        await db.SaveChangesAsync();
        var student = new Student
        {
            StudentNumber = "K-1", FullName = "Old Name", Username = "kept", PasswordHash = "hash",
            Status = "Inactive", ClassId = cls.ClassId, AdviserId = teacher.TeacherId, GradeSection = "Grade 5 - Sampaguita"
        };
        db.Students.Add(student);
        await db.SaveChangesAsync();

        // What the Edit Student form posts: the number, the name and the username.
        await CreateController(db).UpdateStudent(
            new Student { Id = student.Id, StudentNumber = "K-1", FullName = "New Name", Username = "kept" }, null);

        Assert.Equal("New Name", student.FullName);
        // Saving a corrected name used to set the account Active again and
        // take the student out of their class.
        Assert.Equal("Inactive", student.Status);
        Assert.Equal(cls.ClassId, student.ClassId);
        Assert.Equal(teacher.TeacherId, student.AdviserId);
        Assert.Equal("Grade 5 - Sampaguita", student.GradeSection);
    }

    // ---------- Usage is the websites students opened ----------

    [Fact]
    public async Task ExportUsageCsv_ListsWebsiteVisitsAndNoApplications()
    {
        using var db = GetDbContext();
        var student = new Student { StudentNumber = "U-1", FullName = "Usage Student", Username = "usage", PasswordHash = "hash" };
        db.Students.Add(student);
        await db.SaveChangesAsync();
        db.UsageLogs.Add(new UsageLog { StudentId = student.Id, AppName = "game.exe", PcName = "PC-1", Timestamp = DateTime.UtcNow });
        db.WebsiteUsageLogs.Add(new WebsiteUsageLog { StudentId = student.Id, Domain = "example.org", Browser = "chrome", Timestamp = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var file = Assert.IsType<FileContentResult>(await CreateController(db).ExportUsageCsv(null, null));
        var csv = System.Text.Encoding.UTF8.GetString(file.FileContents);

        Assert.StartsWith("Timestamp,Student Number,Student Name,Website,Browser", csv);
        Assert.Contains("\"U-1\",\"Usage Student\",\"example.org\",\"chrome\"", csv);
        Assert.DoesNotContain("game.exe", csv);
    }

    [Fact]
    public async Task Reports_CountsWebsitesNotApplications()
    {
        using var db = GetDbContext();
        db.UsageLogs.Add(new UsageLog { AppName = "game.exe", PcName = "PC-1", Timestamp = DateTime.UtcNow });
        db.WebsiteUsageLogs.AddRange(
            new WebsiteUsageLog { Domain = "example.org", Browser = "chrome", Timestamp = DateTime.UtcNow },
            new WebsiteUsageLog { Domain = "school.edu", Browser = "edge", Timestamp = DateTime.UtcNow },
            new WebsiteUsageLog { Domain = "example.org", Browser = "edge", Timestamp = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        Assert.IsType<ViewResult>(await controller.Reports(null, null));

        var top = Assert.IsAssignableFrom<IReadOnlyList<TopWebsite>>((object)controller.ViewBag.TopWebsites);
        Assert.Equal(new[] { new TopWebsite("example.org", 2), new TopWebsite("school.edu", 1) }, top);
        Assert.Null((object?)controller.ViewBag.TopApps);
    }

    [Fact]
    public async Task CreateAndUpdateAdmin_RejectPasswordsUnder12Characters()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        await controller.CreateAdmin(new Admin
        {
            Username = "adminshort",
            FullName = "Short Password Admin",
            PasswordHash = "only11chars"
        });
        Assert.Null(await db.Admins.FirstOrDefaultAsync(a => a.Username == "adminshort"));
        Assert.Contains("12", controller.TempData["ErrorMessage"]?.ToString());

        var existing = new Admin { Username = "adminok", FullName = "Valid Admin", PasswordHash = "hash", IsActive = true };
        db.Admins.Add(existing);
        await db.SaveChangesAsync();

        await controller.UpdateAdmin(new Admin { Id = existing.Id, Username = "adminok", FullName = "Valid Admin" }, "shortpass11");
        Assert.Contains("12", controller.TempData["ErrorMessage"]?.ToString());
        Assert.Equal("hash", (await db.Admins.FindAsync(existing.Id))!.PasswordHash);
    }

    [Fact]
    public async Task CrudValidation_RejectsBadTeacherSessionRuleComputerAndRestrictionInputs()
    {
        using var db = GetDbContext();
        var controller = CreateController(db);

        await controller.CreateTeacher(new Teacher
        {
            FirstName = "Bad",
            LastName = "Teacher",
            Username = "bad username",
            PasswordHash = "validpass1"
        });
        Assert.Empty(db.Teachers);

        await controller.CreateTeacher(new Teacher
        {
            FirstName = "Short",
            LastName = "Pass",
            Username = "validuser",
            PasswordHash = "short7"
        });
        Assert.Empty(db.Teachers);

        await controller.CreateSessionRule(new SessionRule
        {
            Name = "Too Long",
            MaxDurationMinutes = 2000
        });
        Assert.Empty(db.SessionRules);

        await controller.CreateComputer(new Computer
        {
            LaboratoryStation = "-BadStation!"
        });
        Assert.Empty(db.Computers);

        await controller.CreateRestriction(new RestrictionRule
        {
            RuleType = "Website",
            Mode = "Block",
            Target = "invalid domain with spaces"
        });
        Assert.Empty(db.RestrictionRules);
    }
}