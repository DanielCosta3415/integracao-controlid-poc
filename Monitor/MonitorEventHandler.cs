using System;
using System.Threading.Tasks;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Database;
using Microsoft.Extensions.Logging;

namespace Integracao.ControlID.PoC.Monitor
{
    public class MonitorEventHandler
    {
        private readonly MonitorEventRepository _monitorEventRepository;
        private readonly ILogger<MonitorEventHandler> _logger;

        public MonitorEventHandler(MonitorEventRepository monitorEventRepository, ILogger<MonitorEventHandler> logger)
        {
            _monitorEventRepository = monitorEventRepository;
            _logger = logger;
        }

        /// <summary>
        /// Processa um evento de monitoramento recebido da API Control iD (Webhook/Push).
        /// Persiste o evento localmente e pode disparar outras ações (ex: log, notificação, auditoria).
        /// </summary>
        public async Task HandleMonitorEventAsync(MonitorEvent evt)
        {
            var eventId = Guid.Empty;
            try
            {
                eventId = evt.EventId == Guid.Empty ? Guid.NewGuid() : evt.EventId;
                var monitorEventLocal = new MonitorEventLocal
                {
                    EventId = eventId,
                    EventType = evt.EventType,
                    Payload = evt.Payload,
                    Status = evt.Notes,
                    DeviceId = evt.DeviceId,
                    ReceivedAt = DateTime.UtcNow,
                    UserId = evt.UserId,
                    RawJson = evt.RawJson
                };

                await _monitorEventRepository.AddMonitorEventAsync(monitorEventLocal);

                _logger.LogInformation("Evento monitorado salvo: {MonitorEventId}.", eventId);
            }
            catch (Exception ex)
            {
                _logger.LogError("Erro ao processar evento monitorado {MonitorEventId}: {FailureType}.",
                    eventId, ex.GetType().Name);
            }
        }
    }
}
