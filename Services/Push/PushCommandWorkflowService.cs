using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Integracao.ControlID.PoC.Services.Observability;
using Integracao.ControlID.PoC.ViewModels.Push;

namespace Integracao.ControlID.PoC.Services.Push;

public sealed class PushCommandWorkflowService
{
    private readonly PushCommandRepository _pushCommandRepository;
    private readonly ILogger<PushCommandWorkflowService> _logger;

    public PushCommandWorkflowService(
        PushCommandRepository pushCommandRepository,
        ILogger<PushCommandWorkflowService> logger)
    {
        _pushCommandRepository = pushCommandRepository;
        _logger = logger;
    }

    public async Task<List<PushCommandLocal>> GetAllAsync()
    {
        return await _pushCommandRepository.GetAllPushCommandsAsync();
    }

    public async Task<List<PushCommandLocal>> GetRecentAsync(int? limit = null)
    {
        return await _pushCommandRepository.GetRecentPushCommandsAsync(limit);
    }

    public async Task<int> CountAsync()
    {
        return await _pushCommandRepository.CountPushCommandsAsync();
    }

    public async Task<PushCommandLocal?> GetByIdAsync(Guid commandId)
    {
        return await _pushCommandRepository.GetPushCommandByIdAsync(commandId);
    }

    public async Task<PushQueueResult> QueueAsync(PushQueueCommandViewModel model)
        => (await QueueCoreAsync(model, null))!;

    internal Task<PushQueueResult?> QueueOnceAsync(PushQueueCommandViewModel model, Guid commandId)
        => QueueCoreAsync(model, commandId);

    private async Task<PushQueueResult?> QueueCoreAsync(PushQueueCommandViewModel model, Guid? commandId)
    {
        if (!IsValidJsonPayload(model.Payload))
        {
            OperationalMetrics.RecordPushOperation("queue", "invalid_payload");
            _logger.LogWarning(
                OperationalEventIds.PushRejected,
                "Rejected push queue request for device {DeviceRef} and type {CommandType} because the payload is not valid JSON.",
                PrivacyLogHelper.PseudonymizeIdentifier(model.DeviceId),
                PrivacyLogHelper.SanitizeForLog(model.CommandType));

            return PushQueueResult.Invalid("Informe um JSON válido antes de enfileirar o comando.");
        }

        var command = new PushCommandLocal
        {
            CommandId = commandId ?? Guid.NewGuid(),
            CommandType = model.CommandType,
            DeviceId = model.DeviceId,
            UserId = model.UserId ?? string.Empty,
            Payload = model.Payload,
            RawJson = PushCommandStatuses.QueueOrigin,
            Status = PushCommandStatuses.Queued,
            CreatedAt = DateTime.UtcNow
        };

        // O banco pode ter confirmado a gravação antes de a sessão web ser salva.
        if (!commandId.HasValue)
            await _pushCommandRepository.AddPushCommandAsync(command);
        else if (!await _pushCommandRepository.TryInsertOnceAsync(command))
            return null;
        OperationalMetrics.RecordPushOperation("queue", "queued");

        _logger.LogInformation(
            OperationalEventIds.PushQueued,
            "Push command {CommandId} queued for device {DeviceRef} with type {CommandType}.",
            command.CommandId,
            PrivacyLogHelper.PseudonymizeIdentifier(command.DeviceId),
            PrivacyLogHelper.SanitizeForLog(command.CommandType));

        return PushQueueResult.Queued(command);
    }

    public async Task<int> ClearAsync()
    {
        var removedCount = await _pushCommandRepository.DeleteAllPushCommandsAsync();
        OperationalMetrics.RecordPushOperation("clear", "completed");

        _logger.LogWarning(OperationalEventIds.PushQueueCleared, "Push queue cleared manually. Removed {Count} commands.", removedCount);
        return removedCount;
    }

    public async Task<int> PurgeOlderThanAsync(DateTime cutoffUtc)
    {
        var removedCount = await _pushCommandRepository.DeletePushCommandsOlderThanAsync(cutoffUtc);
        OperationalMetrics.RecordPushOperation("purge", "completed");

        _logger.LogWarning(
            OperationalEventIds.PushQueueCleared,
            "Push queue retention purge removed {Count} commands older than {CutoffUtc}.",
            removedCount,
            cutoffUtc);

        return removedCount;
    }

    public async Task<PushCommandLocal?> DeliverNextAsync(string? deviceId)
    {
        _logger.LogDebug("Push poll started for device {DeviceRef}.", PrivacyLogHelper.PseudonymizeIdentifier(deviceId));

        var command = await _pushCommandRepository.ClaimNextPendingCommandForDeliveryAsync(deviceId);
        if (command == null)
        {
            OperationalMetrics.RecordPushOperation("poll", "empty");
            _logger.LogDebug("Push poll found no pending command for device {DeviceRef}.", PrivacyLogHelper.PseudonymizeIdentifier(deviceId));
            return null;
        }

        if (await _pushCommandRepository.MarkDeliveryUncertainAsync(command.CommandId, command.DeviceId) != 1)
            return null;

        command.Status = PushCommandStatuses.DeliveryUncertain;
        OperationalMetrics.RecordPushOperation("poll", "delivery_uncertain");
        return command;
    }

    public async Task<PushCommandLocal?> StoreResultAsync(
        Guid? commandId,
        string body,
        string deviceId,
        string userId,
        string? status,
        Guid? eventId = null)
    {
        var resolvedStatus = NormalizeResultStatus(status);
        if (resolvedStatus == null)
            return null;

        if (!commandId.HasValue)
        {
            return await _pushCommandRepository.InsertIngressOnceAsync(new PushCommandLocal
            {
                CommandId = eventId ?? Guid.NewGuid(),
                CommandType = "result",
                DeviceId = deviceId,
                UserId = userId,
                Payload = body,
                RawJson = string.Empty,
                Status = resolvedStatus,
                CreatedAt = DateTime.UtcNow
            });
        }

        if (string.IsNullOrWhiteSpace(deviceId))
            return null;

        var command = await _pushCommandRepository.GetPushCommandByIdAsync(commandId.Value);
        if (command == null || command.DeviceId != deviceId)
            return null;

        var storedResult = PushCommandStatuses.ResultPrefix + body;
        if (command.Status == PushCommandStatuses.DeliveryUncertain && command.RawJson == PushCommandStatuses.QueueOrigin)
        {
            await _pushCommandRepository.ConfirmResultAsync(commandId.Value, deviceId, resolvedStatus, storedResult);
            command = await _pushCommandRepository.GetPushCommandByIdAsync(commandId.Value);
        }

        return command != null && command.DeviceId == deviceId && command.Status == resolvedStatus &&
               command.RawJson == storedResult ? command : null;
    }

    public Task<PushCommandLocal?> StoreLegacyEventAsync(string body, Guid? eventId = null, string? origin = null)
    {
        var command = BuildLegacyCommand(body, eventId);
        command.DeviceId = origin ?? command.DeviceId;
        return _pushCommandRepository.InsertIngressOnceAsync(command);
    }

    public static string? NormalizeResultStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return PushCommandStatuses.Completed;

        return status.Trim().ToLowerInvariant() switch
        {
            "completed" or "success" => PushCommandStatuses.Completed,
            "failed" or "error" or "fail" => PushCommandStatuses.Failed,
            _ => null
        };
    }

    public static bool IsValidJsonPayload(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        try
        {
            using var document = JsonDocument.Parse(payload);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private PushCommandLocal BuildLegacyCommand(string body, Guid? commandId)
    {
        var command = new PushCommandLocal
        {
            CommandId = commandId ?? Guid.NewGuid(),
            ReceivedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            RawJson = string.Empty,
            Payload = body,
            CommandType = "legacy_push_event",
            Status = PushCommandStatuses.Received,
            DeviceId = string.Empty,
            UserId = string.Empty
        };

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return command;

            command.CommandType =
                TryGetJsonString(root, "command_type") ??
                TryGetJsonString(root, "type") ??
                TryGetJsonString(root, "event") ??
                command.CommandType;
            command.DeviceId =
                TryGetJsonString(root, "device_id") ??
                TryGetJsonString(root, "deviceid") ??
                string.Empty;
            command.UserId =
                TryGetJsonString(root, "user_id") ??
                TryGetJsonString(root, "userid") ??
                string.Empty;
            var extractedPayload =
                TryGetJsonString(root, "payload") ??
                TryGetJsonString(root, "data");

            if (!string.IsNullOrWhiteSpace(extractedPayload))
            {
                command.Payload = extractedPayload;
                // O valor de um campo interno não contém o próprio envelope JSON.
                command.RawJson = body;
            }
        }
        catch (JsonException)
        {
            // Older clients can send plain text. Keep it as an opaque event, never as a command.
        }

        return command;
    }

    private static string? TryGetJsonString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var property))
            return null;

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : property.GetRawText();
    }
}

public sealed record PushQueueResult(bool IsQueued, string? ErrorMessage, PushCommandLocal? Command)
{
    internal string RejectionMessage => ErrorMessage ?? "Não foi possível enfileirar o comando.";

    public static PushQueueResult Queued(PushCommandLocal command) => new(true, null, command);

    public static PushQueueResult Invalid(string errorMessage) => new(false, errorMessage, null);
}
