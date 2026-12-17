using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Services.Security;

public sealed class AdministratorProvisioningTests
{
    [Fact]
    public async Task MissingEnvironment_DoesNotCreateAnAdministrator()
    {
        Assert.SkipWhen(new[] { "PASSWORD", "USERNAME", "EMAIL", "NAME" }
            .Any(field => Environment.GetEnvironmentVariable("CONTROLID_BOOTSTRAP_" + field) is not null),
            "The empty-environment test must not use configured provisioning inputs.");
        using var db = new SqliteTestDatabase();
        var repository = new UserRepository(db.Context, NullLogger<UserRepository>.Instance);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalAdministratorProvisioning.RunAsync(repository));
        Assert.Contains("provisioning inputs", error.Message);
        Assert.False(await db.Context.Users.AnyAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Invalid_input_does_not_consume_bootstrap_and_a_second_account_cannot_replace_the_first()
    {
        using var db = new SqliteTestDatabase();
        var repository = new UserRepository(db.Context, NullLogger<UserRepository>.Instance);
        var ct = TestContext.Current.CancellationToken;
        var model = new RegisterViewModel
        {
            Username = "first",
            Name = "Synthetic Fixture",
            Email = "first@example.invalid",
            Password = Guid.NewGuid().ToString("N"),
            ConfirmPassword = "mismatch"
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalAdministratorProvisioning.ProvisionAsync(repository, model));
        Assert.False(await db.Context.Users.AnyAsync(ct));

        model.ConfirmPassword = model.Password;
        model.Phone = "invalid";
        await Assert.ThrowsAsync<InvalidOperationException>(() => LocalAdministratorProvisioning.ProvisionAsync(repository, model));
        Assert.False(await db.Context.Users.AnyAsync(ct));
        model = new RegisterViewModel
        {
            Username = model.Username,
            Name = model.Name,
            Email = model.Email,
            Password = model.Password,
            ConfirmPassword = model.Password
        };
        await LocalAdministratorProvisioning.ProvisionAsync(repository, model);
        model.Username = "second";
        model.Email = "second@example.invalid";
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => LocalAdministratorProvisioning.ProvisionAsync(repository, model));
        Assert.Contains("empty user table", failure.Message);
        var saved = await db.Context.Users.AsNoTracking().SingleAsync(ct);
        Assert.Equal("first", saved.Username);
        Assert.Equal("first@example.invalid", saved.Email);
        Assert.Empty(saved.Phone);
        Assert.Equal("active", saved.Status);
        Assert.Equal(AppSecurityRoles.Administrator, saved.Role);
        Assert.True(CryptoHelper.IsPbkdf2Hash(saved.PasswordHash));
        Assert.True(CryptoHelper.VerifyPassword(model.Password, saved.PasswordHash));
    }
}
