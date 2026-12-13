using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Integracao.ControlID.PoC.Services.Security;

public static class LocalAuthTicket
{
    private const string DeadlineKey = "local-auth-deadline";
    private const string VersionKey = "local-auth-version";
    private static readonly TimeSpan AbsoluteLifetime = TimeSpan.FromHours(12);

    public static void Bind(AuthenticationProperties properties, UserLocal user)
    {
        var deadline = properties.IssuedUtc!.Value.Add(AbsoluteLifetime);
        properties.Items[DeadlineKey] = deadline.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        properties.Items[VersionKey] = ComputeVersion(user);
    }

    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var repository = context.HttpContext.RequestServices.GetRequiredService<UserRepository>();
        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
        if (await IsCurrentAsync(context.Principal, context.Properties, repository, now))
            return;

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(context.Scheme.Name);
    }

    internal static async Task<bool> IsCurrentAsync(
        ClaimsPrincipal? principal, AuthenticationProperties properties, UserRepository repository, DateTimeOffset now)
    {
        if (!properties.Items.TryGetValue(DeadlineKey, out var deadline) ||
            !long.TryParse(deadline, NumberStyles.None, CultureInfo.InvariantCulture, out var deadlineSeconds) ||
            now.ToUnixTimeSeconds() >= deadlineSeconds ||
            !properties.Items.TryGetValue(VersionKey, out var version) ||
            !long.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return false;

        var user = await repository.GetUserByIdAsync(id);
        return user is not null &&
               string.Equals(user.Status, "active", StringComparison.OrdinalIgnoreCase) &&
               principal!.FindFirstValue(ClaimTypes.Role) == AppSecurityRoles.Normalize(user.Role) &&
               version == ComputeVersion(user);
    }

    private static string ComputeVersion(UserLocal user)
    {
        // Bind to current persisted account state without storing credential material in the ticket.
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            user.Id,
            user.Username,
            user.Email,
            user.PasswordHash,
            user.Salt,
            user.Role,
            user.Status,
            CreatedAt = user.CreatedAt.Ticks,
            UpdatedAt = user.UpdatedAt?.Ticks
        })));
    }
}
