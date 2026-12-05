using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Models;
using Server.Services;

namespace Server.Tests.Services;

public class InputValidationTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("eleven12345")]
    [InlineData("   twelve12345")]
    public void TryValidatePassword_RejectsAdminPasswordsUnder12Chars(string password)
    {
        var ok = InputValidation.TryValidatePassword(
            password,
            InputValidation.AdminPasswordMinLength,
            "administrators",
            out _,
            out var error);

        Assert.False(ok);
        Assert.Contains("12", error);
    }

    [Fact]
    public void TryValidatePassword_Accepts12CharAdminPasswordAnd8CharAccountPassword()
    {
        Assert.True(InputValidation.TryValidatePassword(
            "AdminPass123",
            InputValidation.AdminPasswordMinLength,
            "administrators",
            out var normalizedAdmin,
            out _));
        Assert.Equal("AdminPass123", normalizedAdmin);

        Assert.True(InputValidation.TryValidatePassword(
            "Pass1234",
            InputValidation.AccountPasswordMinLength,
            "teachers",
            out var normalizedTeacher,
            out _));
        Assert.Equal("Pass1234", normalizedTeacher);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("bad user")]
    [InlineData(".startsWithDot")]
    [InlineData("user!name")]
    public void TryValidateUsername_RejectsInvalidFormats(string username)
    {
        Assert.False(InputValidation.TryValidateUsername(username, out _, out _));
    }

    [Theory]
    [InlineData("t1")]
    [InlineData("teacher.one")]
    [InlineData("admin_01-lab@school")]
    public void TryValidateUsername_AcceptsValidFormats(string username)
    {
        Assert.True(InputValidation.TryValidateUsername(username, out var normalized, out _));
        Assert.Equal(username, normalized);
    }

    [Theory]
    [InlineData("-123")]
    [InlineData("LRN 12345")]
    [InlineData("123456789012345678901")]
    public void TryValidateStudentNumber_RejectsInvalidFormats(string studentNumber)
    {
        Assert.False(InputValidation.TryValidateStudentNumber(studentNumber, out _, out _));
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("a b@example.com")]
    public void TryValidateEmail_RejectsInvalidNonEmptyEmails(string email)
    {
        Assert.False(InputValidation.TryValidateEmail(email, out _, out _));
    }

    [Theory]
    [InlineData("---")]
    [InlineData("abc12345")]
    public void TryValidateContactNumber_RejectsNonPhoneStrings(string contact)
    {
        Assert.False(InputValidation.TryValidateContactNumber(contact, out _, out _));
    }

    [Fact]
    public void TryValidateStationName_EnforcesValidCharacters()
    {
        Assert.True(InputValidation.TryValidateStationName("PC-01 Station A", out var normalized, out _));
        Assert.Equal("PC-01 Station A", normalized);

        Assert.False(InputValidation.TryValidateStationName("-PC01", out _, out _));
        Assert.False(InputValidation.TryValidateStationName("PC<01>", out _, out _));
    }

    [Fact]
    public void TryValidatePolicyTarget_ValidatesWebsitesAndApplications()
    {
        Assert.True(InputValidation.TryValidatePolicyTarget("Website", "*.example.com", "Target", 200, out _, out _));
        Assert.False(InputValidation.TryValidatePolicyTarget("Website", "not a valid domain", "Target", 200, out _, out _));
        Assert.True(InputValidation.TryValidatePolicyTarget("Application", "chrome.exe", "Target", 200, out _, out _));
        Assert.False(InputValidation.TryValidatePolicyTarget("Application", "bad|app.exe", "Target", 200, out _, out _));
    }

    [Fact]
    public async Task AuthenticationService_ChangePassword_Enforces12CharsForAdminAnd8ForTeacher()
    {
        await using var db = CreateContext();
        var auth = new AuthenticationService(db);
        var hasher = new PasswordHasher<object>();

        var admin = new Admin
        {
            Username = "admin-test",
            FullName = "Admin Test",
            PasswordHash = hasher.HashPassword(new object(), "CurrentAdmin12!"),
            IsActive = true
        };
        var teacher = new Teacher
        {
            FirstName = "Test",
            LastName = "Teacher",
            Username = "teacher-test",
            PasswordHash = hasher.HashPassword(new object(), "Current8!"),
            Status = RecordStatus.Active
        };
        db.Admins.Add(admin);
        db.Teachers.Add(teacher);
        await db.SaveChangesAsync();

        Assert.False(await auth.ChangeAdminPasswordAsync(admin.Id, "CurrentAdmin12!", "Eleven12345", "127.0.0.1"));
        Assert.True(await auth.ChangeAdminPasswordAsync(admin.Id, "CurrentAdmin12!", "TwelveChar12", "127.0.0.1"));

        Assert.False(await auth.ChangeTeacherPasswordAsync(teacher.TeacherId, "Current8!", "Seven12", "127.0.0.1"));
        Assert.True(await auth.ChangeTeacherPasswordAsync(teacher.TeacherId, "Current8!", "Eight123", "127.0.0.1"));
    }

    [Fact]
    public void ClientValidationScript_IsLoadedBeforeSiteJsAndPatternsEscapeCharacterClassParens()
    {
        var serverDir = FindServerProject();
        var scriptPath = Path.Combine(serverDir, "wwwroot", "js", "form-validation.js");
        Assert.True(File.Exists(scriptPath));

        var layout = File.ReadAllText(Path.Combine(serverDir, "Views", "Shared", "_AppLayout.cshtml"));
        var validationIndex = layout.IndexOf("~/js/form-validation.js", StringComparison.Ordinal);
        var siteIndex = layout.IndexOf("~/js/site.js", StringComparison.Ordinal);
        Assert.True(validationIndex > 0);
        Assert.True(siteIndex > validationIndex);

        foreach (var file in Directory.EnumerateFiles(Path.Combine(serverDir, "Views"), "*.cshtml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, "pattern=\"([^\"]*)\""))
            {
                var pattern = match.Groups[1].Value;
                var inCharClass = false;
                for (var i = 0; i < pattern.Length; i++)
                {
                    var ch = pattern[i];
                    if (ch == '\\') { i++; continue; }
                    if (ch == '[') inCharClass = true;
                    else if (ch == ']') inCharClass = false;
                    else if (inCharClass && (ch == '(' || ch == ')'))
                    {
                        Assert.Fail($"{Path.GetFileName(file)} has unescaped '{ch}' in character class pattern \"{pattern}\", which Chrome RegExp /v rejects.");
                    }
                }
            }
        }
    }

    private static string FindServerProject()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var server = Path.Combine(directory.FullName, "Server");
            if (Directory.Exists(Path.Combine(server, "Views"))) return server;
        }
        throw new DirectoryNotFoundException("The Server project was not found above the test output directory.");
    }
}
