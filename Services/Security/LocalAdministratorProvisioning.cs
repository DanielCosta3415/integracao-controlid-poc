using System.ComponentModel.DataAnnotations;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.ViewModels.Auth;

namespace Integracao.ControlID.PoC.Services.Security;

internal static class LocalAdministratorProvisioning
{
    internal static Task RunAsync(UserRepository repository)
    {
        var password = Environment.GetEnvironmentVariable("CONTROLID_BOOTSTRAP_PASSWORD") ?? string.Empty;
        return ProvisionAsync(repository, new RegisterViewModel
        {
            Name = Environment.GetEnvironmentVariable("CONTROLID_BOOTSTRAP_NAME") ?? string.Empty,
            Username = Environment.GetEnvironmentVariable("CONTROLID_BOOTSTRAP_USERNAME") ?? string.Empty,
            Email = Environment.GetEnvironmentVariable("CONTROLID_BOOTSTRAP_EMAIL") ?? string.Empty,
            Password = password,
            ConfirmPassword = password
        });
    }

    internal static async Task ProvisionAsync(UserRepository repository, RegisterViewModel model)
    {
        if (!Validator.TryValidateObject(model, new ValidationContext(model), null, validateAllProperties: true))
            throw new InvalidOperationException("Valid local administrator provisioning inputs are required.");

        var result = await repository.RegisterLocalUserAsync(new UserLocal
        {
            Name = model.Name,
            Username = model.Username,
            Email = model.Email,
            PasswordHash = CryptoHelper.HashPassword(model.Password),
            Status = "active"
        }, allowAdditionalUsers: false, allowBootstrapAdministrator: true);

        if (!result.IsBootstrapAdministrator)
            throw new InvalidOperationException("Local administrator provisioning requires an empty user table.");
    }
}
