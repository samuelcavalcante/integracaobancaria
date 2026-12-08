using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AzurraIntegracaoBancaria
{
    internal sealed class Inter : IBankApi
    {
        private sealed class TokenState { internal string Value; internal DateTime Until; }
        private static readonly SemaphoreSlim TokenGate = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim RequestGate = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<string, TokenState> Tokens = new Dictionary<string, TokenState>();
        private static DateTime nextTokenUtc, nextRequestUtc;
        private readonly BankAccount conta;
        private readonly HttpClient http;
        private readonly string url;
        private readonly string scope;
        private readonly string banco;
        private string token;
        internal DateTime CertificadoValidade { get; }

        internal Inter(BankAccount conta, string banco, bool somenteLeitura = false)
        {
            this.conta = conta;
            this.banco = banco;
            url = Config.InterUrl();
            scope = somenteLeitura ? "boleto-cobranca.read" : "boleto-cobranca.read boleto-cobranca.write";
            var certificatePath = conta.CertificadoPFX;
            if (string.IsNullOrWhiteSpace(certificatePath))
                throw new FileNotFoundException("PFX Inter não configurado. Conta_ID=" + conta.Id +
                    "; ApiCertificadoPFX está vazio. Salve os caminhos CRT/KEY na conta e crie a ação 3.");
            if (!string.Equals(Path.GetExtension(certificatePath), ".pfx", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("PFX Inter inválido. Conta_ID=" + conta.Id +
                    "; ApiCertificadoPFX aponta para " + certificatePath +
                    ". Esse campo deve conter o PFX gerado pela ação 3.");
            if (!File.Exists(certificatePath))
                throw new FileNotFoundException("PFX Inter inexistente ou inacessível para o usuário que executa o EXE. Conta_ID=" +
                    conta.Id + "; caminho=" + certificatePath, certificatePath);
            X509Certificate2 cert;
            try {
                cert = new X509Certificate2(certificatePath, conta.CertificadoSenha,
                    X509KeyStorageFlags.UserKeySet);
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException || ex is IOException || ex is UnauthorizedAccessException) {
                throw new InvalidOperationException("Falha ao abrir o PFX Inter. Conta_ID=" + conta.Id +
                    "; caminho=" + certificatePath + "; causa=" + ex.Message, ex);
            }
            if (!cert.HasPrivateKey) throw new InvalidOperationException("Certificado API sem chave privada na conta " + conta.Id);
            if (cert.NotAfter <= DateTime.Now) throw new InvalidOperationException("Certificado API vencido na conta " + conta.Id);
            CertificadoValidade = cert.NotAfter;
            var handler = new HttpClientHandler();
            handler.ClientCertificateOptions = ClientCertificateOption.Manual;
            handler.ClientCertificates.Add(cert);
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public void Dispose() => http.Dispose();

        private async Task Authenticate()
        {
            using (var cancellation = Program.ActionCancellation()) {
            await TokenGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try {
                var cacheKey = conta.ClientId + "|" + scope;
                if (Tokens.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow < cached.Until) {
                    token = cached.Value;
                    return;
                }
                var delay = nextTokenUtc - DateTime.UtcNow;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                nextTokenUtc = DateTime.UtcNow.AddSeconds(13);
                var form = new Dictionary<string, string> {
                    ["client_id"] = conta.ClientId, ["client_secret"] = conta.ClientSecret,
                    ["grant_type"] = "client_credentials", ["scope"] = scope
                };
                var endpoint = url + "/oauth/v2/token";
                using (var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form), cancellation.Token).ConfigureAwait(false)) {
                    var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) throw HttpFailure("autenticação OAuth", HttpMethod.Post, endpoint, response.StatusCode, raw);
                    var obj = Json.Object(raw);
                    token = Json.String(obj, "access_token");
                    if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Inter não devolveu access_token.");
                    Log.Write(banco, conta.Id.ToString(), "Autenticação: OK");
                    var seconds = Json.Money(obj, "expires_in") ?? 3600;
                    Tokens[cacheKey] = new TokenState { Value = token,
                        Until = DateTime.UtcNow.AddSeconds((double)Math.Max(1, seconds - 60)) };
                }
            }
            finally { TokenGate.Release(); }
            }
        }

        public Task TestarAutenticacao() => Authenticate();

        private async Task<string> Send(HttpMethod method, string path, string payload = null)
        {
            await Authenticate().ConfigureAwait(false);
            using (var cancellation = Program.ActionCancellation()) {
            var endpoint = url + "/cobranca/v3" + path;
            using (var request = new HttpRequestMessage(method, endpoint)) {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (payload != null) request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                await RequestGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
                try {
                    var delay = nextRequestUtc - DateTime.UtcNow;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
                    nextRequestUtc = DateTime.UtcNow.AddMilliseconds(600);
                    using (var response = await http.SendAsync(request, cancellation.Token).ConfigureAwait(false)) {
                        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode) throw HttpFailure("chamada cobrança V3", method, endpoint, response.StatusCode, raw);
                        return raw;
                    }
                }
                finally { RequestGate.Release(); }
            }
            }
        }

        private Exception HttpFailure(string stage, HttpMethod method, string endpoint, HttpStatusCode status, string body)
        {
            var detail = SafeBankDetail(body);
            var message = "Inter: falha em " + stage + "; " + method + " " + endpoint +
                "; HTTP " + (int)status + "; resposta=" + detail;
            Log.Error(banco, conta.Id.ToString(), message);
            if (!string.IsNullOrWhiteSpace(body))
                Log.Error(banco, conta.Id.ToString(), "Inter: corpo HTTP retornado=" + Redact(body, 4000));
            return new BankError(status, message, true);
        }

        private string SafeBankDetail(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "vazia";
            try {
                var obj = Json.Object(body);
                var parts = new List<string>();
                foreach (var key in new[] { "error", "error_description", "codigo", "code", "title", "detail", "message", "mensagem" }) {
                    var value = Json.Field(obj, key) as string;
                    if (!string.IsNullOrWhiteSpace(value)) parts.Add(key + "=" + Redact(value));
                }
                var violations = Json.Field(obj, "violacoes", "violations") as System.Collections.IEnumerable;
                if (violations != null) {
                    int count = 0;
                    foreach (var violation in violations) {
                        if (++count > 5) break;
                        if (!(violation is Dictionary<string, object> item)) continue;
                        var property = Json.String(item, "propriedade", "property", "campo");
                        var reason = Json.String(item, "razao", "reason", "motivo");
                        if (!string.IsNullOrWhiteSpace(property) || !string.IsNullOrWhiteSpace(reason))
                            parts.Add("violação=" + Redact((property ?? "") + ": " + (reason ?? "")));
                    }
                }
                return parts.Count == 0 ? "JSON sem campos de diagnóstico conhecidos" : string.Join("; ", parts);
            }
            catch { return "resposta não JSON (conteúdo omitido)"; }
        }

        private string Redact(string value, int maxLength = 500)
        {
            foreach (var secret in new[] { conta.ClientId, conta.ClientSecret, conta.CertificadoSenha, token, Config.ApiKey() })
                if (!string.IsNullOrEmpty(secret)) value = value.Replace(secret, "[REDACTED]");
            value = Regex.Replace(value, "(?i)(\\\"(?:cpfCnpj|cpf|cnpj|documento|clientSecret|client_secret|access_token|senha|password)\\\"\\s*:\\s*\\\")[^\\\"]*", "$1[REDACTED]");
            value = Regex.Replace(value, @"(?<!\d)(?:\d{11}|\d{14})(?!\d)", "[DOCUMENTO]");
            value = Regex.Replace(value, @"(?i)\bBearer\s+\S+", "Bearer [REDACTED]");
            value = Regex.Replace(value, @"\b[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\b", "[REDACTED]");
            value = value.Replace("\r", " ").Replace("\n", " ");
            return value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
        }

        public Task<string> Registrar(string payload) => Send(HttpMethod.Post, "/cobrancas", payload);
        internal static Dictionary<string, object> Cobranca(Dictionary<string, object> response) =>
            Json.Field(response, "cobranca") as Dictionary<string, object> ?? response;
        internal static string Codigo(Dictionary<string, object> response) => Json.String(Cobranca(response), "codigoSolicitacao");
        internal static string NossoNumero(Dictionary<string, object> response)
        {
            var boleto = Json.Field(response, "boleto") as Dictionary<string, object>;
            var numero = boleto == null ? null : Json.String(boleto, "nossoNumero");
            return string.IsNullOrWhiteSpace(numero) ? Json.NestedString(response, "nossoNumero") : numero;
        }
        internal static LiquidationData InterpretarLiquidacao(Dictionary<string, object> item) => new LiquidationData {
            BoletoId = Json.String(Cobranca(item), "seuNumero"), NossoNumero = NossoNumero(item),
            CodigoSolicitacao = Codigo(item),
            ValorNominal = Json.Money(Cobranca(item), "valorNominal"),
            ValorPago = Json.Money(Cobranca(item), "valorTotalRecebido"),
            LiquidacaoConfirmada = Json.String(Cobranca(item), "situacao") == "RECEBIDO" &&
                Json.String(Cobranca(item), "origemRecebimento") == "BOLETO",
            DataPagamento = Json.Date(Cobranca(item), "dataSituacao"), Original = item
        };
        internal Task<string> Consultar(string codigo) => Send(HttpMethod.Get, "/cobrancas/" + Uri.EscapeDataString(codigo));
        internal Task<string> BuscarPorSeuNumero(int boletoId, DateTime inicio, DateTime fim, int pagina) => Send(HttpMethod.Get,
            "/cobrancas?seuNumero=" + boletoId + "&dataInicial=" + inicio.ToString("yyyy-MM-dd") +
            "&dataFinal=" + fim.ToString("yyyy-MM-dd") +
            "&filtrarDataPor=EMISSAO&paginaAtual=" + pagina + "&itensPorPagina=50");
        internal Task<string> Listar(DateTime inicio, DateTime fim, int pagina) => Send(HttpMethod.Get,
            "/cobrancas?dataInicial=" + inicio.ToString("yyyy-MM-dd") +
            "&dataFinal=" + fim.ToString("yyyy-MM-dd") + "&filtrarDataPor=PAGAMENTO&situacao=RECEBIDO&paginaAtual=" + pagina + "&itensPorPagina=50");
    }
}
