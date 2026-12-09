using Loteria.API.Data.Context;
using Loteria.API.DTO;
using Loteria.API.Exceptions;
using Loteria.API.Service;
using Loteria.API.Util;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using MySql.Data.MySqlClient;
using Newtonsoft.Json;
using System.Globalization;

namespace Loteria.API.Controllers
{
    [Route("api/v1/loteria")]
    [ApiController]
    public class LoteriaController : ControllerBase
    {
        private readonly ILogger<LoteriaController> _logger;
        private readonly ILoteriaService _loteriaService;
        private readonly LoteriaContext _loteriaContext;
        private readonly IMemoryCache _cache;
        private readonly ControleConsultasCaixa _controle;
        private const String MensagemNaoEncontrada = "Loteria não foi encontrada para os parâmetros informados";
        private static readonly TimeSpan IntervaloUltimo = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan IntervaloSemDataProximoConcurso = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan EsperaConcursoComFalha = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan EsperaConcursoInexistente = TimeSpan.FromHours(1);
        private readonly String[] LoteriasPermitidas = new String[] { "megasena", "quina", "lotofacil", "lotomania", "duplasena", "timemania", "diadesorte", "federal", "loteca", "supersete", "maismilionaria" };

        public LoteriaController(ILogger<LoteriaController> logger, ILoteriaService loteriaService, LoteriaContext loteriaContext, IMemoryCache cache, ControleConsultasCaixa controle)
        {
            _logger = logger;
            _loteriaService = loteriaService;
            _loteriaContext = loteriaContext;
            _cache = cache;
            _controle = controle;
        }

        /// <summary>
        /// Consulta um concurso pelo código da loteria e número do concurso
        /// </summary>
        /// <param name="CodigoLoteria"></param>
        /// <param name="Concurso"></param>
        /// <returns></returns>
        [HttpGet("healthcheck")]
        public IActionResult HealtCheck()
        {
            return Ok("Tudo certo :D");
        }

        /// <summary>
        /// Consulta um concurso pelo código da loteria e número do concurso
        /// </summary>
        /// <param name="CodigoLoteria"></param>
        /// <param name="Concurso"></param>
        /// <returns></returns>
        [HttpGet("{CodigoLoteria}/{Concurso}")]
        public async Task<IActionResult> Get(String CodigoLoteria, String Concurso)
        {
            if (String.IsNullOrEmpty(CodigoLoteria))
            {
                return BadRequest("O código da loteria não foi informado.");
            }

            if (!LoteriasPermitidas.Contains(CodigoLoteria))
            {
                return BadRequest("A API não é compatível com a loteria informada.");
            }

            if (Concurso.ToUpper() == Constantes.ULTIMO)
            {
                return await ObterUltimo(CodigoLoteria);
            }

            if (!Int32.TryParse(Concurso, NumberStyles.None, CultureInfo.InvariantCulture, out Int32 numero) || numero <= 0)
            {
                return NotFound(MensagemNaoEncontrada);
            }

            return await ObterPorNumero(CodigoLoteria, numero);
        }

        private async Task<IActionResult> ObterUltimo(String codigoLoteria)
        {
            var ultimoDoBD = await ObterUltimoDoBD(codigoLoteria);
            var (concursoNovo, _) = await BuscarConcursoNovo(codigoLoteria, ultimoDoBD);

            if (concursoNovo != null)
            {
                return Ok(concursoNovo);
            }

            if (ultimoDoBD != null)
            {
                return Ok(DeserializarResultado(ultimoDoBD));
            }

            throw CriarErroCaixaIndisponivel();
        }

        private async Task<IActionResult> ObterPorNumero(String codigoLoteria, Int32 numero)
        {
            var loteriaDoBD = await ObterLoteriaDoBD(codigoLoteria, numero);
            if (loteriaDoBD != null)
            {
                return Ok(DeserializarResultado(loteriaDoBD));
            }

            // Concurso acima do último do BD: em vez de perguntar por ele à Caixa (que dá erro 500 enquanto
            // não há sorteio), confere o último, dentro do mesmo limite de consultas do "ultimo".
            var ultimoDoBD = await ObterUltimoDoBD(codigoLoteria);
            if (ultimoDoBD != null && numero > ultimoDoBD.Concurso)
            {
                var (concursoNovo, bdEmDia) = await BuscarConcursoNovo(codigoLoteria, ultimoDoBD);
                if (concursoNovo != null && concursoNovo.numero == numero)
                {
                    return Ok(concursoNovo);
                }

                if (numero > (concursoNovo?.numero ?? ultimoDoBD.Concurso))
                {
                    return bdEmDia
                        ? NotFound("O concurso informado ainda não foi sorteado ou divulgado.")
                        : throw CriarErroCaixaIndisponivel();
                }
            }

            // Concurso antigo que falta no BD. Se a Caixa acabou de não responder por ele, não insiste.
            String chave = String.Concat("concurso-indisponivel:", codigoLoteria, ":", numero);
            if (_cache.TryGetValue(chave, out Boolean naoExiste))
            {
                return naoExiste ? NotFound(MensagemNaoEncontrada) : throw CriarErroCaixaIndisponivel();
            }

            if (!_controle.TentarReservarConcursoAntigo())
            {
                throw CriarErroCaixaIndisponivel();
            }

            LoteriaDTO? dto;
            try
            {
                dto = await _loteriaService.ObterPelaLoteriaEConcurso(codigoLoteria, numero.ToString(CultureInfo.InvariantCulture));
            }
            catch (LoteriaApiException)
            {
                // Na pausa geral a falha não é deste concurso.
                if (!_controle.EstaPausado)
                {
                    _cache.Set(chave, false, EsperaConcursoComFalha);
                }

                throw;
            }

            if (dto == null)
            {
                _cache.Set(chave, true, EsperaConcursoInexistente);
                return NotFound(MensagemNaoEncontrada);
            }

            await SalvarLoteriaNoBD(dto, codigoLoteria);
            return Ok(dto);
        }

        /// <summary>
        /// Confere na Caixa se há concurso mais novo que o último do BD, respeitando o limite de consultas.
        /// </summary>
        /// <returns>O concurso novo, já gravado, e se dá para afirmar que o BD está em dia.</returns>
        private async Task<(LoteriaDTO? ConcursoNovo, Boolean BDEmDia)> BuscarConcursoNovo(
            String codigoLoteria,
            Loteria.API.Entidade.Loteria? ultimoDoBD)
        {
            // Antes do dia do próximo sorteio não existe concurso novo.
            if (ultimoDoBD?.DataProximoConcurso != null
                && ultimoDoBD.DataProximoConcurso.Value.Date > _controle.HojeEmBrasilia)
            {
                return (null, true);
            }

            if (!_controle.TentarReservarUltimo(codigoLoteria, out Boolean ultimaConsultaOk))
            {
                return (null, ultimaConsultaOk);
            }

            LoteriaDTO? dto = null;
            try
            {
                dto = await _loteriaService.ObterPelaLoteriaEConcurso(codigoLoteria, Constantes.ULTIMO);
            }
            catch (LoteriaApiException ex)
            {
                _logger.LogWarning(
                    ex,
                    "Falha ao atualizar o ultimo concurso da loteria {CodigoLoteria}.",
                    codigoLoteria);
            }

            if (dto == null)
            {
                _controle.RegistrarFalhaUltimo(codigoLoteria);
                return (null, false);
            }

            // Só um concurso mais novo que o do BD substitui o "ultimo".
            LoteriaDTO? concursoNovo = null;
            if (ultimoDoBD == null || dto.numero > ultimoDoBD.Concurso)
            {
                await SalvarLoteriaNoBD(dto, codigoLoteria);
                concursoNovo = dto;
            }

            // A Caixa manda "dataProximoConcurso" vazio na Federal: sem saber o dia do sorteio, confere menos vezes.
            _controle.RegistrarSucessoUltimo(
                codigoLoteria,
                String.IsNullOrEmpty(dto.dataProximoConcurso) ? IntervaloSemDataProximoConcurso : IntervaloUltimo);

            return (concursoNovo, true);
        }

        private Task<Loteria.API.Entidade.Loteria?> ObterUltimoDoBD(String codigoLoteria)
        {
            return _loteriaContext.Loterias
                .AsNoTracking()
                .Where(x => x.CodigoLoteria == codigoLoteria)
                .OrderByDescending(x => x.Concurso)
                .FirstOrDefaultAsync();
        }

        private static ExternalLotteryServiceUnavailableException CriarErroCaixaIndisponivel()
        {
            return new ExternalLotteryServiceUnavailableException(
                "Nao foi possivel consultar a API externa da loteria neste momento. Tente novamente em alguns minutos.");
        }

        private async Task<Loteria.API.Entidade.Loteria> SalvarLoteriaNoBD(LoteriaDTO DTOLoteria, String CodigoLoteria)
        {
            var loteriaExistente = await ObterLoteriaDoBD(CodigoLoteria, DTOLoteria.numero);
            if (loteriaExistente != null)
            {
                return loteriaExistente;
            }

            var loteriaDoBD = new Loteria.API.Entidade.Loteria();
            loteriaDoBD.Concurso = DTOLoteria.numero;
            loteriaDoBD.CodigoLoteria = CodigoLoteria;
            loteriaDoBD.Resultado = JsonConvert.SerializeObject(DTOLoteria);
            loteriaDoBD.DataCadastro = DateTime.Now;

            loteriaDoBD.Dezena1 = ObterDezena(DTOLoteria.listaDezenas, 0);
            loteriaDoBD.Dezena2 = ObterDezena(DTOLoteria.listaDezenas, 1);
            loteriaDoBD.Dezena3 = ObterDezena(DTOLoteria.listaDezenas, 2);
            loteriaDoBD.Dezena4 = ObterDezena(DTOLoteria.listaDezenas, 3);
            loteriaDoBD.Dezena5 = ObterDezena(DTOLoteria.listaDezenas, 4);
            loteriaDoBD.Dezena6 = ObterDezena(DTOLoteria.listaDezenas, 5);
            if (!String.IsNullOrEmpty(DTOLoteria.dataProximoConcurso))
            {
                loteriaDoBD.DataProximoConcurso = DateTime.ParseExact(DTOLoteria.dataProximoConcurso, "dd/MM/yyyy", CultureInfo.InvariantCulture);
            }

            await _loteriaContext.Loterias.AddAsync(loteriaDoBD);

            try
            {
                await _loteriaContext.SaveChangesAsync();
                return loteriaDoBD;
            }
            catch (DbUpdateException ex) when (EhErroDeRegistroDuplicado(ex))
            {
                _loteriaContext.Entry(loteriaDoBD).State = EntityState.Detached;

                _logger.LogWarning(
                    "Concurso {Concurso} da loteria {CodigoLoteria} ja foi gravado por outra requisicao concorrente.",
                    DTOLoteria.numero,
                    CodigoLoteria);

                loteriaExistente = await ObterLoteriaDoBD(CodigoLoteria, DTOLoteria.numero);
                if (loteriaExistente != null)
                {
                    return loteriaExistente;
                }

                throw;
            }
        }

        private string ObterDezena(List<string> listaDezenas, int posicao)
        {
            return (listaDezenas != null && listaDezenas.Count > posicao) ? listaDezenas[posicao] : String.Empty;
        }

        private Task<Loteria.API.Entidade.Loteria?> ObterLoteriaDoBD(string codigoLoteria, int concurso)
        {
            return _loteriaContext.Loterias
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.CodigoLoteria == codigoLoteria && x.Concurso == concurso);
        }

        private static LoteriaDTO DeserializarResultado(Loteria.API.Entidade.Loteria loteriaDoBD)
        {
            var dto = JsonConvert.DeserializeObject<LoteriaDTO>(loteriaDoBD.Resultado);
            if (dto == null)
            {
                throw new InvalidOperationException(
                    $"Nao foi possivel desserializar o resultado salvo do concurso {loteriaDoBD.Concurso} da loteria {loteriaDoBD.CodigoLoteria}.");
            }

            return dto;
        }

        private static bool EhErroDeRegistroDuplicado(DbUpdateException exception)
        {
            return exception.InnerException is MySqlException mySqlException
                && mySqlException.Number == 1062;
        }
    }
}
