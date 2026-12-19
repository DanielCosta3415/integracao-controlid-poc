using System.Data;
using Integracao.ControlID.PoC.Data;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Models.Security;
using Integracao.ControlID.PoC.ViewModels.Privacy;
using Microsoft.EntityFrameworkCore;

namespace Integracao.ControlID.PoC.Services.Privacy;

public sealed class PrivacySubjectReportService
{
    private readonly IntegracaoControlIDContext _dbContext;

    public PrivacySubjectReportService(IntegracaoControlIDContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<PrivacySubjectReportViewModel> BuildReportAsync(string identifier, CancellationToken cancellationToken = default)
    {
        var kind = long.TryParse(identifier, out _) ? PrivacyIdentifierKind.Id :
            identifier.Contains('@') ? PrivacyIdentifierKind.Email : PrivacyIdentifierKind.Username;
        return await BuildReportAsync(identifier, kind, cancellationToken);
    }

    public async Task<PrivacySubjectReportViewModel> BuildReportAsync(
        string identifier, PrivacyIdentifierKind kind, CancellationToken cancellationToken = default)
    {
        var normalizedIdentifier = (identifier ?? string.Empty).Trim();
        var identifierRef = PrivacyLogHelper.PseudonymizeIdentifier(normalizedIdentifier, "ref:not-informed");
        var matchedUsers = await FindMatchingUsersAsync(normalizedIdentifier, kind, cancellationToken);
        if (matchedUsers.Count > 1)
            return new() { GeneratedAtUtc = DateTime.UtcNow, IdentifierRef = identifierRef, IsAmbiguous = true };

        var userIds = BuildCandidateUserIds(kind == PrivacyIdentifierKind.Id ? normalizedIdentifier : "", matchedUsers.Select(user => user.Id));
        var candidateKeys = BuildCandidateUserKeys("", userIds, matchedUsers.Select(user => user.Username), matchedUsers.Select(user => user.Registration));
        var userKeys = new List<string>();
        foreach (var key in candidateKeys)
        {
            if (long.TryParse(key, out var numericKey) && userIds.Contains(numericKey))
            {
                var owners = await FindMatchingUsersAsync(key, null, cancellationToken);
                if (owners.All(owner => owner.Id == numericKey))
                    userKeys.Add(key);
            }
            else
            {
                var keyMatches = await FindMatchingUsersAsync(key, null, cancellationToken);
                if (keyMatches.Count == 1 && userIds.Contains(keyMatches[0].Id))
                    userKeys.Add(key);
            }
        }
        var counts = await CountRelatedRecordsAsync(userIds, userKeys,
            matchedUsers.Select(user => user.Username), cancellationToken);

        var report = new PrivacySubjectReportViewModel
        {
            GeneratedAtUtc = DateTime.UtcNow,
            IdentifierRef = identifierRef,
            MatchedUserRefs = userIds
                .Select(id => PrivacyLogHelper.PseudonymizeIdentifier(id))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList()
        };

        report.DataCategories.Add(Category(
            "Usuários locais",
            "Pessoal comum e credencial derivada",
            matchedUsers.Count,
            "Enquanto a conta local for necessária; exclusão exige avaliação de acesso administrativo.",
            "Confirmar titularidade e usar os fluxos administrativos de usuário; nunca expor hash, salt ou senha."));

        report.DataCategories.Add(Category(
            "Sessões locais",
            "Credencial/confidencial e técnico identificável",
            counts.Sessions,
            "Curto prazo; sessões podem ser encerradas pelo administrador.",
            "Encerrar sessões ativas antes de exportar ou eliminar dados relacionados."));

        report.DataCategories.Add(Category(
            "Fotos faciais locais",
            "Sensível quando identifica pessoa",
            counts.Photos,
            "Mínimo necessário para homologação; evitar dados reais na PoC.",
            "Confirmar base legal/RIPD antes de compartilhar ou eliminar; não exportar Base64 por este relatório."));

        report.DataCategories.Add(Category(
            "Templates biométricos locais",
            "Sensível",
            counts.BiometricTemplates,
            "Mínimo necessário; alto risco.",
            "Exigir decisão DPO/jurídico e não exportar template bruto por canais inseguros."));

        report.DataCategories.Add(Category(
            "Cartões RFID/tags",
            "Pessoal e credencial de acesso físico",
            counts.Cards,
            "Mínimo necessário para controle de acesso.",
            "Tratar valor do cartão como segredo operacional; revogar antes de eliminar quando aplicável."));

        report.DataCategories.Add(Category(
            "QR Codes",
            "Pessoal e credencial de acesso físico",
            counts.QrCodes,
            "Mínimo necessário para controle de acesso.",
            "Tratar valor do QR Code como segredo operacional; revogar antes de eliminar quando aplicável."));

        report.DataCategories.Add(Category(
            "Logs de acesso locais",
            "Pessoal/operacional",
            counts.AccessLogs,
            "Mínimo necessário para auditoria e QA.",
            "Avaliar obrigação de preservação antes de anonimizar, bloquear ou eliminar."));

        report.DataCategories.Add(Category(
            "Callbacks e monitoramento",
            "Pessoal, técnico e possivelmente sensível",
            counts.MonitorEvents,
            "Curto prazo; expurgo guiado por retenção.",
            "Payload bruto não aparece neste relatório; usar expurgo por retenção quando autorizado."));

        report.DataCategories.Add(Category(
            "Push e resultados",
            "Pessoal, técnico e possivelmente sensível",
            counts.PushCommands,
            "Curto prazo; expurgo guiado por retenção.",
            "Payload bruto não aparece neste relatório; usar expurgo por retenção quando autorizado."));

        report.RightsCoverage =
        [
            "Confirmação/acesso: este relatório informa categorias e contagens sem payload sensível bruto.",
            "Correção: usar telas administrativas específicas após confirmar titularidade.",
            "Eliminação/bloqueio/anonimização: exige decisão humana, verificação de obrigação de retenção e confirmação por fluxo de alto impacto.",
            "Portabilidade: exportação bruta por titular ainda requer formato aprovado e revisão DPO/jurídico.",
            "Informação sobre compartilhamento: consultar docs/seguranca-privacidade/privacy-and-data-retention.md e docs/seguranca-privacidade/privacy-governance-runbook.md."
        ];

        report.RequiredHumanDecisions =
        [
            "Validar base legal do tratamento antes de cumprir a solicitação.",
            "Confirmar identidade, poderes do solicitante e escopo da solicitação.",
            "Verificar se existe obrigação de preservação de logs, auditoria, segurança ou defesa de direitos.",
            "Registrar decisão do controlador/DPO antes de qualquer exclusão, exportação bruta ou compartilhamento.",
            "Acionar runbook de incidente se a solicitação revelar tratamento indevido ou vazamento."
        ];

        return report;
    }

    private async Task<List<MatchedUser>> FindMatchingUsersAsync(
        string identifier, PrivacyIdentifierKind? kind, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return [];

        var numericId = long.TryParse(identifier, out var parsedId) ? parsedId : (long?)null;
        var normalized = LocalIdentityPolicy.NormalizeIdentifier(identifier);

        return await _dbContext.Users
            .Where(user =>
                ((kind == null || kind == PrivacyIdentifierKind.Id) && numericId.HasValue && user.Id == numericId.Value) ||
                ((kind == null || kind == PrivacyIdentifierKind.Registration) && user.Registration == identifier) ||
                ((kind == null || kind == PrivacyIdentifierKind.Username) && user.NormalizedUsername == normalized) ||
                ((kind == null || kind == PrivacyIdentifierKind.Email) && user.NormalizedEmail == normalized) ||
                ((kind == null || kind == PrivacyIdentifierKind.Phone) && user.Phone == identifier))
            .Select(user => new MatchedUser(user.Id, user.Username, user.Registration))
            .Take(25)
            .ToListAsync(cancellationToken);
    }

    private static List<long> BuildCandidateUserIds(string identifier, IEnumerable<long> matchedUserIds)
    {
        var ids = matchedUserIds.ToHashSet();
        if (long.TryParse(identifier, out var parsedId))
            ids.Add(parsedId);

        return ids.Order().ToList();
    }

    private static List<string> BuildCandidateUserKeys(string identifier, IEnumerable<long> userIds, IEnumerable<string> usernames, IEnumerable<string> registrations)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddIfPresent(keys, identifier);

        foreach (var userId in userIds)
            keys.Add(userId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        foreach (var username in usernames)
            AddIfPresent(keys, username);

        foreach (var registration in registrations)
            AddIfPresent(keys, registration);

        return keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddIfPresent(ISet<string> values, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            values.Add(value.Trim());
    }

    private static PrivacyDataCategorySummaryViewModel Category(
        string area,
        string classification,
        int recordCount,
        string retention,
        string fulfillmentGuidance)
    {
        return new PrivacyDataCategorySummaryViewModel
        {
            Area = area,
            Classification = classification,
            RecordCount = recordCount,
            Retention = retention,
            FulfillmentGuidance = fulfillmentGuidance
        };
    }

    private async Task<RelatedRecordCounts> CountRelatedRecordsAsync(
        IReadOnlyCollection<long> userIds,
        IReadOnlyCollection<string> userKeys,
        IEnumerable<string> sessionUsernames,
        CancellationToken cancellationToken)
    {
        if (userIds.Count == 0 && userKeys.Count == 0)
            return RelatedRecordCounts.Empty;

        var connection = _dbContext.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
            await connection.OpenAsync(cancellationToken);

        RelatedRecordCounts counts;
        try
        {
            await using var command = connection.CreateCommand();
            var userIdParameters = AddParameters(command, "userId", userIds.Cast<object>());
            var userKeyParameters = AddParameters(command, "userKey", userKeys.Cast<object>());
            var sessionParameters = AddParameters(command, "sessionUser", sessionUsernames.Cast<object>());
            command.CommandText = $"""
                SELECT
                    (SELECT COUNT(*) FROM "Sessions" WHERE "Username" IN ({sessionParameters})),
                    (SELECT COUNT(*) FROM "Photos" WHERE "UserId" IN ({userIdParameters})),
                    (SELECT COUNT(*) FROM "BiometricTemplates" WHERE "UserId" IN ({userIdParameters})),
                    (SELECT COUNT(*) FROM "Cards" WHERE "UserId" IN ({userIdParameters})),
                    (SELECT COUNT(*) FROM "QRCodes" WHERE "UserId" IN ({userIdParameters})),
                    (SELECT COUNT(*) FROM "AccessLogs" WHERE "UserId" IN ({userIdParameters})),
                    (SELECT COUNT(*) FROM "MonitorEvents" WHERE "UserId" IN ({userKeyParameters})),
                    (SELECT COUNT(*) FROM "PushCommands" WHERE "UserId" IN ({userKeyParameters}));
                """;

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            counts = await ReadCountsAsync(reader, cancellationToken);
        }
        finally
        {
            if (openedHere)
                await connection.CloseAsync();
        }

        return counts;
    }

    internal static async Task<RelatedRecordCounts> ReadCountsAsync(
        System.Data.Common.DbDataReader reader, CancellationToken cancellationToken)
    {
        if (!await reader.ReadAsync(cancellationToken))
            return RelatedRecordCounts.Empty;

        return new RelatedRecordCounts(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7));
    }

    private static string AddParameters(
        System.Data.Common.DbCommand command,
        string prefix,
        IEnumerable<object> values)
    {
        var names = new List<string>();
        foreach (var value in values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@{prefix}{names.Count}";
            parameter.Value = value;
            command.Parameters.Add(parameter);
            names.Add(parameter.ParameterName);
        }

        return names.Count == 0 ? "NULL" : string.Join(", ", names);
    }

    private sealed record MatchedUser(long Id, string Username, string Registration);

    internal sealed record RelatedRecordCounts(
        int Sessions,
        int Photos,
        int BiometricTemplates,
        int Cards,
        int QrCodes,
        int AccessLogs,
        int MonitorEvents,
        int PushCommands)
    {
        public static RelatedRecordCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);
    }
}
