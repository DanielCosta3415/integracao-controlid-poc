using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Models.Security;
using Integracao.ControlID.PoC.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Services.Database
{
    public class UserRepository
    {
        private readonly IntegracaoControlIDContext _dbContext;
        private readonly ILogger<UserRepository> _logger;

        public UserRepository(IntegracaoControlIDContext dbContext, ILogger<UserRepository> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        /// <summary>
        /// Adiciona um novo usuario local.
        /// </summary>
        public async Task<UserLocal> AddUserAsync(UserLocal user)
        {
            NormalizeIdentity(user);
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            if (await HasIdentityCollisionAsync(user))
                throw new InvalidOperationException("Local identity already exists.");

            user.CreatedAt = DateTime.UtcNow;
            _dbContext.Users.Add(user);
            await _dbContext.SaveChangesAsync();
            await transaction.CommitAsync();
            return user;
        }

        /// <summary>
        /// Busca usuario local pelo Id.
        /// </summary>
        public async Task<UserLocal?> GetUserByIdAsync(long id)
        {
            return await _dbContext.Users.AsNoTracking().SingleOrDefaultAsync(user => user.Id == id);
        }

        public async Task<int> CountUsersAsync()
        {
            return await _dbContext.Users.CountAsync();
        }

        public async Task<UserLocal?> GetUserByUsernameOrEmailAsync(string usernameOrEmail)
        {
            var normalized = LocalIdentityPolicy.NormalizeIdentifier(usernameOrEmail);
            var matches = await _dbContext.Users
                .AsNoTracking()
                .Where(u =>
                    u.NormalizedUsername == normalized ||
                    u.NormalizedEmail == normalized)
                .Take(2)
                .ToListAsync();
            return matches.Count == 1 ? matches[0] : null;
        }

        public async Task<LocalUserRegistrationResult> RegisterLocalUserAsync(
            UserLocal user,
            bool allowAdditionalUsers,
            bool allowBootstrapAdministrator,
            CancellationToken cancellationToken = default)
        {
            NormalizeIdentity(user);

            if (_dbContext.Database.GetDbConnection() is not SqliteConnection connection)
                throw new InvalidOperationException("Atomic local user registration requires SQLite.");

            var openedHere = connection.State != ConnectionState.Open;
            if (openedHere)
                await connection.OpenAsync(cancellationToken);

            await using var transaction = connection.BeginTransaction(deferred: false);
            await _dbContext.Database.UseTransactionAsync(transaction, cancellationToken);

            try
            {
                var hasUsers = await _dbContext.Users.AnyAsync(cancellationToken);
                if (hasUsers ? !allowAdditionalUsers : !allowBootstrapAdministrator)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return LocalUserRegistrationResult.RegistrationClosed();
                }

                if (await _dbContext.Users.AnyAsync(
                        item => item.NormalizedUsername == user.NormalizedUsername ||
                                item.NormalizedEmail == user.NormalizedUsername,
                        cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return LocalUserRegistrationResult.DuplicateUsername();
                }

                if (await _dbContext.Users.AnyAsync(
                        item => item.NormalizedEmail == user.NormalizedEmail ||
                                item.NormalizedUsername == user.NormalizedEmail,
                        cancellationToken))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return LocalUserRegistrationResult.DuplicateEmail();
                }

                user.Role = hasUsers ? AppSecurityRoles.Operator : AppSecurityRoles.Administrator;
                user.CreatedAt = DateTime.UtcNow;
                _dbContext.Users.Add(user);
                await _dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                return LocalUserRegistrationResult.Created(user, isBootstrapAdministrator: !hasUsers);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 })
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _dbContext.ChangeTracker.Clear();
                _logger.LogWarning("Conflito de unicidade ao registrar identidade local.");
                return LocalUserRegistrationResult.DuplicateIdentity();
            }
            finally
            {
                await _dbContext.Database.UseTransactionAsync(null, CancellationToken.None);
                if (openedHere)
                    await connection.CloseAsync();
            }
        }

        /// <summary>
        /// Busca todos os usuarios locais.
        /// </summary>
        public async Task<List<UserLocal>> GetAllUsersAsync()
        {
            return await _dbContext.Users
                .AsNoTracking()
                .OrderBy(u => u.Id)
                .Take(LocalDataQueryLimits.DefaultListLimit)
                .ToListAsync();
        }

        /// <summary>
        /// Atualiza dados de um usuario local.
        /// </summary>
        public async Task<bool> UpdateUserAsync(UserLocal user)
        {
            NormalizeIdentity(user);
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            if (await HasIdentityCollisionAsync(user))
                return false;

            user.UpdatedAt = DateTime.UtcNow;
            _dbContext.Users.Update(user);
            await _dbContext.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }

        public async Task<bool> TryUpdatePasswordAsync(UserLocal user, string newHash, CancellationToken cancellationToken = default)
        {
            var updatedAt = DateTime.UtcNow;
            var updated = await _dbContext.Users
                .Where(item => item.Id == user.Id && item.PasswordHash == user.PasswordHash &&
                    item.Salt == user.Salt && item.UpdatedAt == user.UpdatedAt && item.CreatedAt == user.CreatedAt &&
                    item.Status == user.Status && item.Role == user.Role)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.PasswordHash, newHash)
                    .SetProperty(item => item.Salt, string.Empty)
                    .SetProperty(item => item.UpdatedAt, updatedAt),
                    cancellationToken);
            if (updated != 1)
                return false;

            user.PasswordHash = newHash;
            user.Salt = string.Empty;
            user.UpdatedAt = updatedAt;
            return true;
        }

        private Task<bool> HasIdentityCollisionAsync(UserLocal user)
        {
            return _dbContext.Users.AnyAsync(item => item.Id != user.Id &&
                (item.NormalizedUsername == user.NormalizedUsername || item.NormalizedEmail == user.NormalizedUsername ||
                 item.NormalizedUsername == user.NormalizedEmail || item.NormalizedEmail == user.NormalizedEmail));
        }

        /// <summary>
        /// Remove usuario local pelo Id.
        /// </summary>
        public async Task<bool> DeleteUserAsync(long id)
        {
            var user = await _dbContext.Users.FindAsync(id);
            if (user == null)
                return false;

            _dbContext.Users.Remove(user);
            await _dbContext.SaveChangesAsync();
            return true;
        }

        /// <summary>
        /// Busca usuarios locais por nome ou matricula.
        /// </summary>
        public async Task<List<UserLocal>> SearchUsersAsync(string? name = null, string? registration = null)
        {
            IQueryable<UserLocal> query = _dbContext.Users.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(name))
                query = query.Where(u => u.Name.Contains(name));

            if (!string.IsNullOrWhiteSpace(registration))
                query = query.Where(u => u.Registration == registration);

            return await query
                .OrderBy(u => u.Id)
                .Take(LocalDataQueryLimits.DefaultListLimit)
                .ToListAsync();
        }

        private static void NormalizeIdentity(UserLocal user)
        {
            user.Name = user.Name.Trim();
            user.Username = user.Username.Trim();
            user.Registration = string.IsNullOrWhiteSpace(user.Registration)
                ? user.Username
                : user.Registration.Trim();
            user.Email = user.Email.Trim();
            user.Phone = user.Phone.Trim();
            user.NormalizedUsername = LocalIdentityPolicy.NormalizeIdentifier(user.Username);
            user.NormalizedEmail = LocalIdentityPolicy.NormalizeIdentifier(user.Email);
        }
    }
}
