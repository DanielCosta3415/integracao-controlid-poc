using System.Security.Claims;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Database;

public sealed class UserRepositoryRegistrationTests
{
    [Fact]
    public async Task RegisterLocalUserAsync_AllowsExactlyOneAnonymousBootstrapAdministrator()
    {
        using var database = new FileSqliteTestDatabase();

        var firstTask = RegisterAsync(database.DatabasePath, CreateUser("first-admin", "first@example.invalid"), false);
        var secondTask = RegisterAsync(database.DatabasePath, CreateUser("second-user", "second@example.invalid"), false);

        var results = await Task.WhenAll(firstTask, secondTask);

        var created = Assert.Single(results, item => item.Status == LocalUserRegistrationStatus.Created);
        Assert.True(created.IsBootstrapAdministrator);
        Assert.Equal(AppSecurityRoles.Administrator, created.User!.Role);
        Assert.Single(results, item => item.Status == LocalUserRegistrationStatus.RegistrationClosed);

        await using var context = CreateContext(database.DatabasePath);
        Assert.Equal(1, await context.Users.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Register_RequiresExplicitBootstrapAuthorityAndDoesNotRepeatProvisioning()
    {
        using var database = new SqliteTestDatabase();
        var repository = new UserRepository(database.Context, NullLogger<UserRepository>.Instance);
        var cancellationToken = TestContext.Current.CancellationToken;

        var denied = await repository.RegisterLocalUserAsync(
            CreateUser("fixture", "fixture@example.invalid"), allowAdditionalUsers: true,
            allowBootstrapAdministrator: false, cancellationToken: cancellationToken);
        Assert.Equal(LocalUserRegistrationStatus.RegistrationClosed, denied.Status);
        Assert.False(await database.Context.Users.AnyAsync(cancellationToken));

        var provisioned = await repository.RegisterLocalUserAsync(
            CreateUser("fixture", "fixture@example.invalid"), allowAdditionalUsers: false,
            allowBootstrapAdministrator: true, cancellationToken: cancellationToken);
        Assert.True(provisioned.IsBootstrapAdministrator);
        Assert.Equal(AppSecurityRoles.Administrator, provisioned.User!.Role);

        var repeated = await repository.RegisterLocalUserAsync(
            CreateUser("second", "second@example.invalid"), allowAdditionalUsers: false,
            allowBootstrapAdministrator: true, cancellationToken: cancellationToken);
        Assert.Equal(LocalUserRegistrationStatus.RegistrationClosed, repeated.Status);
        Assert.Equal(1, await database.Context.Users.CountAsync(cancellationToken));
    }

    [Fact]
    public async Task RegisterLocalUserAsync_RejectsCaseInsensitiveDuplicateIdentity()
    {
        using var database = new FileSqliteTestDatabase();
        var first = await RegisterAsync(database.DatabasePath, CreateUser("Local.Admin", "admin@example.invalid"), false);
        Assert.Equal(LocalUserRegistrationStatus.Created, first.Status);

        var duplicate = await RegisterAsync(
            database.DatabasePath,
            CreateUser("local.admin", "other@example.invalid"),
            true);

        Assert.Equal(LocalUserRegistrationStatus.DuplicateUsername, duplicate.Status);
    }

    [Fact]
    public async Task RegisterLocalUserAsync_CreatesOperatorWhenAdministratorAuthorizesAdditionalUser()
    {
        using var database = new FileSqliteTestDatabase();
        await RegisterAsync(database.DatabasePath, CreateUser("admin", "admin@example.invalid"), false);

        var result = await RegisterAsync(
            database.DatabasePath,
            CreateUser("operator", "operator@example.invalid"),
            true);

        Assert.Equal(LocalUserRegistrationStatus.Created, result.Status);
        Assert.False(result.IsBootstrapAdministrator);
        Assert.Equal(AppSecurityRoles.Operator, result.User!.Role);
    }

    [Theory]
    [InlineData("second", "shared@example.invalid", LocalUserRegistrationStatus.DuplicateEmail)]
    [InlineData("shared@example.invalid", "second@example.invalid", LocalUserRegistrationStatus.DuplicateUsername)]
    public async Task Register_RejectsCrossColumnCollisions(string username, string email, LocalUserRegistrationStatus expected)
    {
        using var database = new FileSqliteTestDatabase();
        var firstUsername = expected == LocalUserRegistrationStatus.DuplicateEmail ? "SHARED@example.invalid" : "first";
        var firstEmail = expected == LocalUserRegistrationStatus.DuplicateUsername ? "SHARED@example.invalid" : "first@example.invalid";
        await RegisterAsync(database.DatabasePath, CreateUser(firstUsername, firstEmail), false);
        Assert.Equal(expected, (await RegisterAsync(database.DatabasePath, CreateUser(username, email), true)).Status);
    }

    [Fact]
    public async Task Login_RejectsAnAmbiguousLegacyIdentifierWithoutHidingUnambiguousAliases()
    {
        using var database = new SqliteTestDatabase();
        var first = CreateUser("first", "shared@example.invalid");
        var second = CreateUser("shared@example.invalid", "second@example.invalid");
        first.NormalizedUsername = "FIRST";
        first.NormalizedEmail = "SHARED@EXAMPLE.INVALID";
        second.NormalizedUsername = first.NormalizedEmail;
        second.NormalizedEmail = "SECOND@EXAMPLE.INVALID";
        database.Context.Users.AddRange(first, second);
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var repository = new UserRepository(database.Context, NullLogger<UserRepository>.Instance);

        Assert.Null(await repository.GetUserByUsernameOrEmailAsync("shared@example.invalid"));
        Assert.Equal(first.Id, (await repository.GetUserByUsernameOrEmailAsync("first"))!.Id);
        Assert.Equal(second.Id, (await repository.GetUserByUsernameOrEmailAsync("second@example.invalid"))!.Id);
    }

    [Fact]
    public async Task PasswordUpdate_RejectsStaleCredentialFromAnotherConnection()
    {
        using var database = new FileSqliteTestDatabase();
        var result = await RegisterAsync(database.DatabasePath, CreateUser("first", "first@example.invalid"), false);
        await using var firstContext = CreateContext(database.DatabasePath);
        await using var secondContext = CreateContext(database.DatabasePath);
        var first = new UserRepository(firstContext, NullLogger<UserRepository>.Instance);
        var second = new UserRepository(secondContext, NullLogger<UserRepository>.Instance);
        var stale = (await first.GetUserByIdAsync(result.User!.Id))!;
        var current = (await second.GetUserByIdAsync(stale.Id))!;

        Assert.True(await second.TryUpdatePasswordAsync(current, "newer-fixture-hash", TestContext.Current.CancellationToken));
        Assert.False(await first.TryUpdatePasswordAsync(stale, "rehash-fixture", TestContext.Current.CancellationToken));
        Assert.Equal("newer-fixture-hash", (await first.GetUserByIdAsync(stale.Id))!.PasswordHash);
    }

    [Fact]
    public async Task Bound_ticket_without_a_principal_is_rejected_before_expiry()
    {
        using var database = new SqliteTestDatabase();
        var repository = new UserRepository(database.Context, NullLogger<UserRepository>.Instance);
        var user = await repository.AddUserAsync(CreateUser("fixture", "fixture@example.invalid"));
        var issued = DateTimeOffset.UnixEpoch.AddDays(1);
        var properties = new AuthenticationProperties { IssuedUtc = issued };
        LocalAuthTicket.Bind(properties, user);

        Assert.False(await LocalAuthTicket.IsCurrentAsync(null, properties, repository, issued.AddMinutes(1)));
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("password", false)]
    [InlineData("role", false)]
    [InlineData("status", false)]
    [InlineData("absolute", false)]
    [InlineData("old-cookie", false)]
    [InlineData("malformed-deadline", false)]
    [InlineData("missing-version", false)]
    [InlineData("missing-identity", false)]
    [InlineData("invalid-id", false)]
    [InlineData("system-clock-expired", false)]
    public async Task CookieValidation_RequiresCurrentAccountAndOriginalDeadline(string change, bool accepted)
    {
        using var database = new SqliteTestDatabase();
        var repository = new UserRepository(database.Context, NullLogger<UserRepository>.Instance);
        var user = await repository.AddUserAsync(CreateUser("fixture", "fixture@example.invalid"));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Role, user.Role)], "Cookies"));
        var issued = DateTimeOffset.UnixEpoch.AddDays(1);
        var properties = new AuthenticationProperties { IssuedUtc = issued };
        if (change != "old-cookie")
            LocalAuthTicket.Bind(properties, user);
        if (change == "malformed-deadline")
            properties.Items["local-auth-deadline"] = "9223372036854775808";
        if (change == "missing-version")
            Assert.True(properties.Items.Remove("local-auth-version"));
        if (change == "missing-identity")
            principal = new ClaimsPrincipal();
        if (change == "invalid-id")
            principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "not-an-id"), new Claim(ClaimTypes.Role, user.Role)], "Cookies"));

        if (change == "password")
            Assert.True(await repository.TryUpdatePasswordAsync(user, "changed-fixture-hash", TestContext.Current.CancellationToken));
        if (change is "role" or "status")
        {
            if (change == "role")
                user.Role = AppSecurityRoles.Administrator;
            else
                user.Status = "disabled";
            Assert.True(await repository.UpdateUserAsync(user));
        }

        var now = issued.AddHours(change == "absolute" ? 12 : 1);
        properties.IssuedUtc = now.AddMinutes(-1); // Simulates sliding renewal.
        var services = new ServiceCollection().AddLogging().AddSingleton(repository);
        services.AddAuthentication("Cookies").AddCookie();
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        var scheme = new AuthenticationScheme("Cookies", null, typeof(CookieAuthenticationHandler));
        var validation = new CookieValidatePrincipalContext(context, scheme,
            new CookieAuthenticationOptions { TimeProvider = change == "system-clock-expired" ? null : new FixedClock(now) },
            new AuthenticationTicket(principal, properties, "Cookies"));

        await LocalAuthTicket.ValidateAsync(validation);
        Assert.Equal(accepted, validation.Principal is not null);
        if (!accepted)
            Assert.Contains(context.Response.Headers.SetCookie, value => value?.StartsWith(".AspNetCore.Cookies=;", StringComparison.Ordinal) == true);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static async Task<LocalUserRegistrationResult> RegisterAsync(
        string databasePath,
        UserLocal user,
        bool allowAdditionalUsers)
    {
        await using var context = CreateContext(databasePath);
        var repository = new UserRepository(context, NullLogger<UserRepository>.Instance);
        return await repository.RegisterLocalUserAsync(
            user,
            allowAdditionalUsers,
            allowBootstrapAdministrator: true,
            cancellationToken: TestContext.Current.CancellationToken);
    }

    private static IntegracaoControlIDContext CreateContext(string databasePath)
    {
        var options = new DbContextOptionsBuilder<IntegracaoControlIDContext>()
            .UseSqlite($"Data Source={databasePath};Default Timeout=30")
            .Options;
        return new IntegracaoControlIDContext(options, TestDataProtection.CreateSensitiveDataProtector());
    }

    private static UserLocal CreateUser(string username, string email)
    {
        return new UserLocal
        {
            Name = "Usuário de teste",
            Username = username,
            Registration = username,
            Email = email,
            PasswordHash = "test-hash",
            Status = "active"
        };
    }
}
