using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.ViewModels.OfficialApi;

namespace Integracao.ControlID.PoC.Services.ControlIDApi
{
    public sealed class OfficialApiContractDocumentationService
    {
        private readonly OfficialApiDocumentationSeedCatalog _seedCatalog;
        private readonly OfficialApiQueryParameterStrategy _queryParameterStrategy;
        private readonly OfficialApiBodyParameterStrategy _bodyParameterStrategy;

        public OfficialApiContractDocumentationService(
            OfficialApiDocumentationSeedCatalog seedCatalog,
            OfficialApiQueryParameterStrategy queryParameterStrategy,
            OfficialApiBodyParameterStrategy bodyParameterStrategy)
        {
            _seedCatalog = seedCatalog;
            _queryParameterStrategy = queryParameterStrategy;
            _bodyParameterStrategy = bodyParameterStrategy;
        }

        public OfficialApiContractViewModel Build(OfficialApiEndpointDefinition endpoint)
        {
            var seed = _seedCatalog.GetSeed(endpoint.Id);
            var queryParameters = _queryParameterStrategy.Build(endpoint, seed);
            var bodyParameters = _bodyParameterStrategy.Build(endpoint, seed);

            return new OfficialApiContractViewModel
            {
                FunctionalSummary = !string.IsNullOrWhiteSpace(endpoint.FunctionalDescription)
                    ? endpoint.FunctionalDescription
                    : endpoint.Summary,
                InteractionSummary = BuildInteractionSummary(endpoint),
                RequestGuidance = BuildRequestGuidance(endpoint, seed),
                ResponseGuidance = BuildResponseGuidance(endpoint, seed),
                QueryGuidance = BuildQueryGuidance(seed, queryParameters),
                QueryTemplate = !string.IsNullOrWhiteSpace(endpoint.QueryTemplate)
                    ? endpoint.QueryTemplate
                    : BuildQueryTemplate(queryParameters),
                SamplePayload = endpoint.SamplePayload,
                QueryParameters = queryParameters,
                BodyParameters = bodyParameters,
                DeveloperTips = BuildDeveloperTips(endpoint, queryParameters, bodyParameters)
            };
        }

        private static string BuildInteractionSummary(OfficialApiEndpointDefinition endpoint)
        {
            return endpoint.Direction.Equals("server-callback", StringComparison.OrdinalIgnoreCase)
                ? "Fluxo de entrada: o equipamento chama a PoC. Essa rota existe para receber dados do dispositivo, não para ser disparada manualmente."
                : "Fluxo de saída: a PoC envia a requisição ao equipamento, usando o método, corpo e contexto de sessão indicados abaixo.";
        }

        private static string BuildRequestGuidance(OfficialApiEndpointDefinition endpoint, OfficialApiEndpointDocumentationSeed seed)
        {
            if (!string.IsNullOrWhiteSpace(seed.RequestGuidance))
            {
                return seed.RequestGuidance;
            }

            return endpoint.BodyKind.ToLowerInvariant() switch
            {
                "none" => "Informe o endereço e, quando aplicável, os parâmetros de consulta. A PoC usa a sessão do equipamento mantida no servidor.",
                "json" => "Envie o corpo em JSON UTF-8. Ajuste os campos do exemplo conforme o contrato do equipamento.",
                "binary" => "Envie o corpo como base64 puro do arquivo ou binário exigido pelo endpoint.",
                "multipart" => "Monte o envio multipart com campos textuais e arquivos conforme a observacao tecnica abaixo.",
                "form" => "Esse fluxo trabalha com envio de formulário ou callback e normalmente não deve ser disparado manualmente nesta tela.",
                _ => "Confira o contrato abaixo e use a documentação oficial para detalhes especificos do corpo."
            };
        }

        private static string BuildResponseGuidance(OfficialApiEndpointDefinition endpoint, OfficialApiEndpointDocumentationSeed seed)
        {
            if (!string.IsNullOrWhiteSpace(seed.ResponseGuidance))
            {
                return seed.ResponseGuidance;
            }

            if (endpoint.Direction.Equals("server-callback", StringComparison.OrdinalIgnoreCase))
            {
                return "Como se trata de callback, o dado real chega do equipamento para a PoC quando o evento correspondente acontece.";
            }

            return endpoint.BodyKind.Equals("binary", StringComparison.OrdinalIgnoreCase)
                ? "O retorno pode vir em binário ou base64 ou em confirmação textual, dependendo do endpoint e do equipamento."
                : "O retorno costuma ser JSON ou confirmação textual processada pela PoC e exibida no painel técnico abaixo.";
        }

        private static string BuildQueryGuidance(
            OfficialApiEndpointDocumentationSeed seed,
            IList<OfficialApiParameterDocViewModel> queryParameters)
        {
            if (!string.IsNullOrWhiteSpace(seed.QueryGuidance))
            {
                return seed.QueryGuidance;
            }

            return queryParameters.Count == 0
                ? "Esta PoC não encontrou query adicional estruturada para esta chamada."
                : "Preencha a query adicional apenas quando o endpoint exigir parâmetros fora do corpo principal.";
        }

        private static string BuildQueryTemplate(IList<OfficialApiParameterDocViewModel> queryParameters)
        {
            if (queryParameters.Count == 0)
            {
                return string.Empty;
            }

            return string.Join("&", queryParameters.Select(parameter => $"{parameter.Path.Split('.').Last()}={parameter.Example}"));
        }

        private static IList<string> BuildDeveloperTips(
            OfficialApiEndpointDefinition endpoint,
            IList<OfficialApiParameterDocViewModel> queryParameters,
            IList<OfficialApiParameterDocViewModel> bodyParameters)
        {
            var tips = new List<string>();

            if (!string.IsNullOrWhiteSpace(endpoint.Notes))
            {
                tips.Add(endpoint.Notes);
            }

            if (!string.IsNullOrWhiteSpace(endpoint.DeveloperGuidance))
            {
                tips.Add(endpoint.DeveloperGuidance);
            }

            if (endpoint.RequiresSession)
            {
                tips.Add("Garanta uma sessão valida antes da chamada. Sem ela, o equipamento pode recusar a operação.");
            }

            if (endpoint.BodyKind.Equals("json", StringComparison.OrdinalIgnoreCase)
                && bodyParameters.Count == 0
                && !string.IsNullOrWhiteSpace(endpoint.SamplePayload))
            {
                tips.Add("Os campos abaixo foram inferidos do payload de exemplo. Quando a obrigatoriedade não estiver marcada como explícita, confirme na documentação oficial.");
            }

            if (queryParameters.Any(parameter => parameter.SourceLabel != "Especificado pela PoC"))
            {
                tips.Add("Alguns parâmetros de query foram inferidos das observações do catálogo. Use-os como guia rápido, não como contrato absoluto.");
            }

            return tips.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
