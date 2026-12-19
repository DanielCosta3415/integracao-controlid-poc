using System.Threading.Channels;
using System.Threading;
using System.Threading.Tasks;
using Integracao.ControlID.PoC.Models.ControlIDApi;

namespace Integracao.ControlID.PoC.Monitor
{
    public class MonitorEventQueue
    {
        private readonly Channel<MonitorEvent> _queue = Channel.CreateUnbounded<MonitorEvent>();

        /// <summary>Encerra a escrita sem descartar os eventos que ainda aguardam leitura.</summary>
        internal bool TryComplete() => _queue.Writer.TryComplete();

        /// <summary>
        /// Adiciona um evento à fila.
        /// </summary>
        public void Enqueue(MonitorEvent evt)
        {
            if (!_queue.Writer.TryWrite(evt))
                throw new ChannelClosedException();
        }

        /// <summary>
        /// Aguarda e retorna o próximo evento da fila.
        /// </summary>
        public async Task<MonitorEvent> DequeueAsync(CancellationToken cancellationToken)
        {
            return await _queue.Reader.ReadAsync(cancellationToken);
        }

        /// <summary>
        /// Retorna o número de eventos na fila.
        /// </summary>
        public int Count => _queue.Reader.Count;

        /// <summary>
        /// Remove todos os eventos da fila.
        /// </summary>
        public void Clear()
        {
            // Limita o trabalho mesmo se produtores continuarem publicando durante a limpeza.
            var remaining = _queue.Reader.Count;
            while (remaining-- > 0 && _queue.Reader.TryRead(out _)) { }
        }
    }
}
