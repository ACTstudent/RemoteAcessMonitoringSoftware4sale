using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services;
using Shared.Contracts;

namespace Server.Tests.Services;

public class DashboardChartServiceTests
{
    private static ApplicationDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task BuildAdminDashboardAsync_AggregatesFleetHealthPoliciesAndWebsites()
    {
        using var db = CreateDb();
        var now = DateTime.UtcNow;

        db.Admins.AddRange(
            new Admin { Username = "a1", FullName = "Admin One", PasswordHash = "h", IsActive = true },
            new Admin { Username = "a2", FullName = "Admin Two", PasswordHash = "h", IsActive = false, LockoutEndUtc = now.AddMinutes(10) });

        db.Teachers.AddRange(
            new Teacher { FirstName = "T", LastName = "Active", Username = "t1", PasswordHash = "h", Status = RecordStatus.Active },
            new Teacher { FirstName = "T", LastName = "Arch", Username = "t2", PasswordHash = "h", Status = RecordStatus.Archived });

        var s1 = new Student { StudentNumber = "S-1", Username = "s1", FullName = "Stu One", PasswordHash = "h", Status = RecordStatus.Active };
        var s2 = new Student { StudentNumber = "S-2", Username = "s2", FullName = "Stu Two", PasswordHash = "h", Status = RecordStatus.Inactive, LockoutEndUtc = now.AddMinutes(5) };
        var s3 = new Student { StudentNumber = "S-3", Username = "s3", FullName = "Stu Arch", PasswordHash = "h", Status = RecordStatus.Archived };
        db.Students.AddRange(s1, s2, s3);

        db.Computers.AddRange(
            new Computer { LaboratoryStation = "PC-01", Status = WorkstationStatus.Available },
            new Computer { LaboratoryStation = "PC-02", Status = WorkstationStatus.InUse },
            new Computer { LaboratoryStation = "PC-03", Status = WorkstationStatus.Maintenance });

        db.Classes.AddRange(
            new Class { ClassName = "Grade 6", IsArchived = false },
            new Class { ClassName = "Old", IsArchived = true });

        db.RestrictionRules.AddRange(
            new RestrictionRule { RuleType = "Website", Target = "games.test", Mode = "Block", IsActive = true },
            new RestrictionRule { RuleType = "Website", Target = "khanacademy.org", Mode = "Allow", IsActive = true },
            new RestrictionRule { RuleType = "Application", Target = "notepad", Mode = "Block", IsActive = true },
            new RestrictionRule { RuleType = "Website", Target = "disabled.test", Mode = "Block", IsActive = false });
        db.BlacklistItems.Add(new BlacklistItem { TargetType = "Website", Value = "bad.test", IsActive = true });

        await db.SaveChangesAsync();

        db.LabSessions.AddRange(
            new LabSession { StudentId = s1.Id, PCName = "PC-02", StartTime = now.AddMinutes(-20), Status = LabSessionStatus.Running, IsActive = true },
            new LabSession { StudentId = s2.Id, PCName = "PC-01", StartTime = now.AddDays(-10), EndTime = now.AddDays(-10).AddMinutes(30), Status = LabSessionStatus.Ended, IsActive = false });

        db.MonitoringAlerts.AddRange(
            new MonitoringAlert { StudentId = "S-1", PcName = "PC-02", Title = "Blocked", Message = "M1", GroupKey = "g1", CreatedAt = now.AddMinutes(-5), FirstSeenAt = now.AddMinutes(-5), LastSeenAt = now.AddMinutes(-5) },
            new MonitoringAlert { StudentId = "S-1", PcName = "PC-02", Title = "Blocked", Message = "M2", GroupKey = "g1", CreatedAt = now.AddMinutes(-2), FirstSeenAt = now.AddMinutes(-5), LastSeenAt = now.AddMinutes(-2) });

        db.WebsiteUsageLogs.AddRange(
            new WebsiteUsageLog { StudentId = s1.Id, Domain = "docs.microsoft.com", Browser = "edge", Timestamp = now.AddMinutes(-10) },
            new WebsiteUsageLog { StudentId = s1.Id, Domain = "docs.microsoft.com", Browser = "edge", Timestamp = now.AddMinutes(-8) },
            new WebsiteUsageLog { StudentId = s1.Id, Domain = "wikipedia.org", Browser = "chrome", Timestamp = now.AddMinutes(-6) });

        await db.SaveChangesAsync();

        var vm = await DashboardChartService.BuildAdminDashboardAsync(db, now);

        Assert.Equal(DashboardChartService.WindowDays, vm.SevenDayActivity.Count);
        Assert.Equal(1, vm.TotalSessions7Days);
        Assert.Equal(2, vm.TotalAlerts7Days);
        Assert.Equal(1, vm.ActiveClassesCount);
        Assert.Equal(1, vm.OpenAlertGroupsCount);

        var studentsRow = Assert.Single(vm.AccountHealth, r => r.RoleLabel == "Students");
        Assert.Equal(1, studentsRow.Active);
        Assert.Equal(1, studentsRow.Inactive);
        Assert.Equal(1, studentsRow.Locked);

        var teachersRow = Assert.Single(vm.AccountHealth, r => r.RoleLabel == "Teachers");
        Assert.Equal(1, teachersRow.Active);
        Assert.Equal(0, teachersRow.Inactive);

        var adminsRow = Assert.Single(vm.AccountHealth, r => r.RoleLabel == "Admins");
        Assert.Equal(1, adminsRow.Active);
        Assert.Equal(1, adminsRow.Inactive);
        Assert.Equal(1, adminsRow.Locked);

        Assert.Equal(1, Assert.Single(vm.WorkstationStatus, s => s.Label == "Available").Value);
        Assert.Equal(1, Assert.Single(vm.WorkstationStatus, s => s.Label == "In Use").Value);
        Assert.Equal(1, Assert.Single(vm.WorkstationStatus, s => s.Label == "Maintenance").Value);

        Assert.Equal(1, Assert.Single(vm.PolicyDistribution, p => p.Label == "Blocked Websites").Value);
        Assert.Equal(1, Assert.Single(vm.PolicyDistribution, p => p.Label == "Allowed Websites").Value);
        Assert.Equal(1, Assert.Single(vm.PolicyDistribution, p => p.Label == "Monitored Apps").Value);
        Assert.Equal(1, Assert.Single(vm.PolicyDistribution, p => p.Label == "Blacklist Entries").Value);

        Assert.Equal("docs.microsoft.com", vm.TopWebsites[0].Label);
        Assert.Equal(2, vm.TopWebsites[0].Value);
    }

    [Fact]
    public async Task BuildTeacherDashboardAsync_ComputesLiveStatesAlertsAndCommands()
    {
        using var db = CreateDb();
        var now = DateTime.UtcNow;

        var student = new Student { StudentNumber = "S-10", Username = "s10", FullName = "Stu Ten", PasswordHash = "h" };
        var archivedStudent = new Student { StudentNumber = "S-11", Username = "s11", FullName = "Archived", PasswordHash = "h", Status = RecordStatus.Archived };
        db.Students.AddRange(student, archivedStudent);
        db.Classes.AddRange(
            new Class { ClassName = "Grade 6-A", IsArchived = false },
            new Class { ClassName = "Old Class", IsArchived = true });
        db.Computers.AddRange(
            new Computer { LaboratoryStation = "PC-01", Status = WorkstationStatus.InUse },
            new Computer { LaboratoryStation = "PC-02", Status = WorkstationStatus.InUse },
            new Computer { LaboratoryStation = "PC-03", Status = WorkstationStatus.Available });
        await db.SaveChangesAsync();

        db.LabSessions.Add(new LabSession
        {
            StudentId = student.Id,
            PCName = "PC-01",
            StartTime = now.AddMinutes(-30),
            Status = LabSessionStatus.Running,
            IsActive = true
        });
        db.IdleIntervals.Add(new IdleInterval
        {
            ConnectionId = "c1",
            StudentId = "S-10",
            PcName = "PC-01",
            StartedAt = now.AddMinutes(-10),
            EndedAt = now
        });

        db.MonitoringAlerts.AddRange(
            new MonitoringAlert { StudentId = "S-10", PcName = "PC-01", Title = "Open", Message = "M", GroupKey = "open-1", LastSeenAt = now.AddMinutes(-5) },
            new MonitoringAlert { StudentId = "S-10", PcName = "PC-01", Title = "Ack", Message = "M", GroupKey = "ack-1", IsAcknowledged = true, LastSeenAt = now.AddMinutes(-4) },
            new MonitoringAlert { StudentId = "S-10", PcName = "PC-01", Title = "Dis", Message = "M", GroupKey = "dis-1", DismissedAt = now.AddMinutes(-3), LastSeenAt = now.AddMinutes(-3) });

        db.RemoteCommandLogs.AddRange(
            new RemoteCommandLog { TeacherId = 1, StudentId = "S-10", PcName = "PC-01", Command = "LockStudent", Timestamp = now.AddMinutes(-2) },
            new RemoteCommandLog { TeacherId = 1, StudentId = "S-10", PcName = "PC-01", Command = "LockStudent", Timestamp = now.AddMinutes(-1) });

        await db.SaveChangesAsync();

        var monitoring = new MonitoringService();
        monitoring.RegisterStudent("conn-1", "S-10", "PC-01");
        monitoring.RegisterStudent("conn-2", "S-11", "PC-02");
        monitoring.ReportIdleStatus(new IdleStatusMessage("conn-2", "S-11", "PC-02", true, now));

        var lab = new LabSessionSummary(LabSessionStatus.Running, 1800, now.AddMinutes(-30), null, "Teacher", 1, 0);

        var vm = await DashboardChartService.BuildTeacherDashboardAsync(db, lab, monitoring, now);

        Assert.Equal(DashboardChartService.WindowDays, vm.SevenDayLabMinutes.Count);
        Assert.Equal(1, vm.TotalSessions7Days);
        Assert.Equal(10, vm.TotalIdleMinutes7Days);
        Assert.Equal(20, vm.TotalActiveMinutes7Days);

        Assert.Equal(1, Assert.Single(vm.LiveWorkstationState, s => s.Label == "Active").Value);
        Assert.Equal(1, Assert.Single(vm.LiveWorkstationState, s => s.Label == "Idle").Value);
        Assert.Equal(1, Assert.Single(vm.LiveWorkstationState, s => s.Label == "Offline").Value);

        Assert.Equal(1, vm.OpenAlertGroupsCount);
        Assert.Equal(1, Assert.Single(vm.AlertStatusBreakdown, s => s.Label == "Open").Value);
        Assert.Equal(1, Assert.Single(vm.AlertStatusBreakdown, s => s.Label == "Acknowledged").Value);
        Assert.Equal(1, Assert.Single(vm.AlertStatusBreakdown, s => s.Label == "Dismissed").Value);

        Assert.Equal(2, vm.TotalCommands7Days);
        Assert.Equal("Lock PC", vm.CommandBreakdown[0].Label);
        Assert.Equal(2, vm.CommandBreakdown[0].Value);
        Assert.Equal(1, vm.ActiveClassesCount);
        Assert.Equal(1, vm.TotalStudentsCount);
    }
}