namespace Loteria.API.Service
{
    /// <summary>
    /// Limita quanto a API chama a Caixa, que responde 429 e depois 403 quando o volume é alto.
    /// Singleton: o estado é do processo inteiro, não da requisição.
    /// </summary>
    public class ControleConsultasCaixa
    {
        // Enquanto a consulta não termina com sucesso, vale este intervalo (também é a espera após falha).
        private static readonly TimeSpan IntervaloMinimo = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan PausaInicial = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PausaMaxima = TimeSpan.FromHours(1);
        private static readonly TimeSpan PeriodoSemBloqueio = TimeSpan.FromHours(1);
        private static readonly TimeSpan JanelaAntigos = TimeSpan.FromMinutes(1);
        private const Int32 MaximoAntigosPorJanela = 5;
        private static readonly TimeSpan FusoBrasilia = TimeSpan.FromHours(-3);

        private sealed class EstadoLoteria
        {
            public DateTimeOffset ProximaConsulta;
            public Boolean UltimaConsultaOk;
        }

        private readonly Object _trava = new();
        private readonly Dictionary<String, EstadoLoteria> _loterias = new();
        private readonly TimeProvider _relogio;
        private DateTimeOffset _pausadoAte = DateTimeOffset.MinValue;
        private Int32 _bloqueiosSeguidos;
        private DateTimeOffset _fimJanelaAntigos = DateTimeOffset.MinValue;
        private Int32 _consultasAntigosNaJanela;

        public ControleConsultasCaixa(TimeProvider relogio)
        {
            _relogio = relogio;
        }

        /// <summary>
        /// Data de hoje em Brasília: o container roda em UTC e as datas dos sorteios são locais.
        /// </summary>
        public DateTime HojeEmBrasilia => _relogio.GetUtcNow().ToOffset(FusoBrasilia).Date;

        public Boolean EstaPausado
        {
            get
            {
                lock (_trava)
                {
                    return _relogio.GetUtcNow() < _pausadoAte;
                }
            }
        }

        /// <summary>
        /// Reserva a consulta do último concurso da loteria. Só uma requisição por intervalo recebe true.
        /// </summary>
        /// <param name="codigoLoteria"></param>
        /// <param name="ultimaConsultaOk">Se a última consulta terminada foi bem-sucedida, ou seja, se o BD está em dia.</param>
        public Boolean TentarReservarUltimo(String codigoLoteria, out Boolean ultimaConsultaOk)
        {
            lock (_trava)
            {
                var agora = _relogio.GetUtcNow();
                if (!_loterias.TryGetValue(codigoLoteria, out var estado))
                {
                    estado = new EstadoLoteria();
                    _loterias[codigoLoteria] = estado;
                }

                // Durante a pausa não dá para afirmar que o BD está em dia.
                Boolean pausado = agora < _pausadoAte;
                ultimaConsultaOk = estado.UltimaConsultaOk && !pausado;
                if (pausado || agora < estado.ProximaConsulta)
                {
                    return false;
                }

                estado.ProximaConsulta = agora + IntervaloMinimo;
                return true;
            }
        }

        public void RegistrarSucessoUltimo(String codigoLoteria, TimeSpan intervalo)
        {
            lock (_trava)
            {
                var estado = _loterias[codigoLoteria];
                estado.UltimaConsultaOk = true;
                estado.ProximaConsulta = _relogio.GetUtcNow() + intervalo;
            }
        }

        public void RegistrarFalhaUltimo(String codigoLoteria)
        {
            lock (_trava)
            {
                _loterias[codigoLoteria].UltimaConsultaOk = false;
            }
        }

        /// <summary>
        /// A Caixa respondeu 429 ou 403: pausa todas as chamadas, dobrando o tempo a cada bloqueio seguido.
        /// </summary>
        /// <returns>A pausa iniciada, ou null se já havia uma em andamento.</returns>
        public TimeSpan? RegistrarBloqueio(TimeSpan? retryAfter)
        {
            lock (_trava)
            {
                var agora = _relogio.GetUtcNow();

                // Respostas de chamadas que já estavam em voo não contam como bloqueio novo.
                if (agora < _pausadoAte)
                {
                    return null;
                }

                // A Caixa alterna 200 e 429 quando está limitando, então um sucesso isolado não zera a
                // contagem: só um período inteiro sem bloqueio.
                if (agora - _pausadoAte >= PeriodoSemBloqueio)
                {
                    _bloqueiosSeguidos = 0;
                }

                var pausa = PausaInicial * Math.Pow(2, Math.Min(_bloqueiosSeguidos, 10));
                if (retryAfter > pausa)
                {
                    pausa = retryAfter.Value;
                }

                if (pausa > PausaMaxima)
                {
                    pausa = PausaMaxima;
                }

                _bloqueiosSeguidos++;
                _pausadoAte = agora + pausa;
                return pausa;
            }
        }

        /// <summary>
        /// Reserva a consulta de um concurso antigo que falta no BD. O teto é geral, para que uma
        /// varredura de números não vire uma chamada à Caixa por pedido.
        /// </summary>
        public Boolean TentarReservarConcursoAntigo()
        {
            lock (_trava)
            {
                var agora = _relogio.GetUtcNow();
                if (agora >= _fimJanelaAntigos)
                {
                    _fimJanelaAntigos = agora + JanelaAntigos;
                    _consultasAntigosNaJanela = 0;
                }

                if (agora < _pausadoAte || _consultasAntigosNaJanela >= MaximoAntigosPorJanela)
                {
                    return false;
                }

                _consultasAntigosNaJanela++;
                return true;
            }
        }
    }
}
