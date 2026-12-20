using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Data; // Contexto correto
using Integracao.ControlID.PoC.Services.Push;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Services.Database
{
    public class PushCommandRepository
    {
        private readonly IntegracaoControlIDContext _dbContext;
        private readonly ILogger<PushCommandRepository> _logger;

        public PushCommandRepository(IntegracaoControlIDContext dbContext, ILogger<PushCommandRepository> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        /// <summary>
        /// Adiciona um novo comando Push local.
        /// </summary>
        public async Task<PushCommandLocal> AddPushCommandAsync(PushCommandLocal pushCommand)
        {
            pushCommand.ReceivedAt = DateTime.UtcNow;
            _dbContext.PushCommands.Add(pushCommand);
            await _dbContext.SaveChangesAsync();
            return pushCommand;
        }

        /// <summary>
        /// Busca comando Push local pelo Id.
        /// </summary>
        public async Task<PushCommandLocal?> GetPushCommandByIdAsync(Guid id)
        {
            return await _dbContext.PushCommands.AsNoTracking().FirstOrDefaultAsync(c => c.CommandId == id);
        }

        internal async Task<bool> TryInsertOnceAsync(PushCommandLocal command)
        {
            try
            {
                await AddPushCommandAsync(command);
                _dbContext.Entry(command).State = EntityState.Detached;
                return true;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteExtendedErrorCode: 1555 })
            {
                _dbContext.Entry(command).State = EntityState.Detached;
                return false;
            }
        }

        public async Task<PushCommandLocal?> InsertIngressOnceAsync(PushCommandLocal command)
        {
            if (await TryInsertOnceAsync(command))
                return command;

            var existing = await GetPushCommandByIdAsync(command.CommandId);
            return existing != null &&
                   existing.CommandType == command.CommandType && existing.DeviceId == command.DeviceId &&
                   existing.UserId == command.UserId && existing.Status == command.Status &&
                   existing.Payload == command.Payload && existing.RawJson == command.RawJson
                ? existing
                : null;
        }

        /// <summary>
        /// Busca todos os comandos Push locais.
        /// </summary>
        public async Task<List<PushCommandLocal>> GetAllPushCommandsAsync()
        {
            return await GetRecentPushCommandsAsync();
        }

        public async Task<List<PushCommandLocal>> GetRecentPushCommandsAsync(int? limit = null)
        {
            var normalizedLimit = LocalDataQueryLimits.NormalizeLimit(limit);

            return await _dbContext.PushCommands
                .AsNoTracking()
                .OrderByDescending(c => c.ReceivedAt)
                .Take(normalizedLimit)
                .ToListAsync();
        }

        public async Task<int> CountPushCommandsAsync()
        {
            return await _dbContext.PushCommands.CountAsync();
        }

        public async Task<int> CountPendingPushCommandsAsync()
        {
            return await _dbContext.PushCommands.CountAsync(command => command.Status == PushCommandStatuses.Queued);
        }

        /// <summary>
        /// Busca o proximo comando pendente elegivel para um equipamento especifico.
        /// </summary>
        /// <param name="deviceId">Identificador vinculado a origem. Sem vinculo nao ha entrega.</param>
        /// <returns>Comando elegivel mais antigo, ou null quando nao houver trabalho.</returns>
        public async Task<PushCommandLocal?> GetNextPendingCommandAsync(string? deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return null;

            var candidates = _dbContext.PushCommands.AsNoTracking()
                .Where(command => command.Status == PushCommandStatuses.Queued &&
                    (command.DeviceId == deviceId || command.DeviceId == string.Empty))
                .OrderBy(command => command.CreatedAt)
                .ThenBy(command => command.CommandId)
                .AsAsyncEnumerable();

            await foreach (var candidate in candidates)
            {
                if (candidate.RawJson == PushCommandStatuses.QueueOrigin)
                    return candidate;
            }

            return null;
        }

        public async Task<PushCommandLocal?> ClaimNextPendingCommandForDeliveryAsync(string? deviceId)
        {
            while (true)
            {
                var candidate = await GetNextPendingCommandAsync(deviceId);
                if (candidate == null)
                    return null;

                var now = DateTime.UtcNow;
                var updatedRows = await _dbContext.PushCommands
                    .Where(command => command.CommandId == candidate.CommandId &&
                        command.Status == PushCommandStatuses.Queued && command.DeviceId == candidate.DeviceId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(command => command.Status, PushCommandStatuses.Reserved)
                        .SetProperty(command => command.DeviceId, deviceId!)
                        .SetProperty(command => command.UpdatedAt, now));

                if (updatedRows == 1)
                {
                    candidate.Status = PushCommandStatuses.Reserved;
                    candidate.DeviceId = deviceId!;
                    candidate.UpdatedAt = now;
                    return candidate;
                }
            }
        }

        public Task<int> MarkDeliveryUncertainAsync(Guid id, string deviceId) =>
            _dbContext.PushCommands
                .Where(command => command.CommandId == id && command.DeviceId == deviceId &&
                    command.Status == PushCommandStatuses.Reserved)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(command => command.Status, PushCommandStatuses.DeliveryUncertain)
                    .SetProperty(command => command.UpdatedAt, DateTime.UtcNow));

        public Task<int> ConfirmResultAsync(Guid id, string deviceId, string status, string result) =>
            _dbContext.PushCommands
                .Where(command => command.CommandId == id && command.DeviceId == deviceId &&
                    command.Status == PushCommandStatuses.DeliveryUncertain)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(command => command.Status, status)
                    .SetProperty(command => command.RawJson, result)
                    .SetProperty(command => command.UpdatedAt, DateTime.UtcNow));

        /// <summary>
        /// Atualiza dados de um comando Push local.
        /// </summary>
        public async Task<bool> UpdatePushCommandAsync(PushCommandLocal pushCommand)
        {
            _dbContext.PushCommands.Update(pushCommand);
            await _dbContext.SaveChangesAsync();
            return true;
        }

        /// <summary>
        /// Remove comando Push local pelo Id.
        /// </summary>
        public async Task<bool> DeletePushCommandAsync(Guid id)
        {
            var cmd = await _dbContext.PushCommands.FirstOrDefaultAsync(c => c.CommandId == id);
            if (cmd == null)
                return false;

            _dbContext.PushCommands.Remove(cmd);
            await _dbContext.SaveChangesAsync();
            return true;
        }

        public async Task<int> DeleteAllPushCommandsAsync()
        {
            return await _dbContext.PushCommands.ExecuteDeleteAsync();
        }

        public async Task<int> DeletePushCommandsOlderThanAsync(DateTime cutoffUtc)
        {
            return await _dbContext.PushCommands
                .Where(item => (item.UpdatedAt ?? item.ReceivedAt) < cutoffUtc &&
                    (item.Status == PushCommandStatuses.Completed || item.Status == PushCommandStatuses.Failed ||
                     item.Status == PushCommandStatuses.Received))
                .ExecuteDeleteAsync();
        }

        /// <summary>
        /// Busca comandos Push locais por tipo, status, usuario ou periodo.
        /// </summary>
        public async Task<List<PushCommandLocal>> SearchPushCommandsAsync(
            string? commandType = null,
            string? status = null,
            long? userId = null,
            DateTime? startDate = null,
            DateTime? endDate = null)
        {
            IQueryable<PushCommandLocal> query = _dbContext.PushCommands.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(commandType))
                query = query.Where(c => c.CommandType == commandType);

            if (!string.IsNullOrWhiteSpace(status))
                query = query.Where(c => c.Status == status);

            if (userId.HasValue)
                query = query.Where(c => c.UserId == userId.Value.ToString());

            if (startDate.HasValue)
                query = query.Where(c => c.ReceivedAt >= startDate.Value);

            if (endDate.HasValue)
                query = query.Where(c => c.ReceivedAt <= endDate.Value);

            return await query
                .OrderByDescending(c => c.ReceivedAt)
                .Take(LocalDataQueryLimits.DefaultListLimit)
                .ToListAsync();
        }
    }
}
