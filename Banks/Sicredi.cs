using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace AzurraIntegracaoBancaria
{
    internal sealed class BankAccount
    {
        internal int Id, DiasCredito;
        internal bool Habilitada;
        internal string BancoNumero, Cooperativa, Posto, Beneficiario, CodigoAcesso, ClientId, ClientSecret, ContaCorrente;
        internal string CertificadoCrt, CertificadoKey, CertificadoPFX, CertificadoSenha;
        internal DateTime? Inicio;
        internal DateTime? UltimoSucesso;
    }

    internal sealed class BankError : Exception
    {
        internal readonly HttpStatusCode Status;
        internal BankError(HttpStatusCode status, string body) : base("API bancária HTTP " + (int)status + " (resposta omitida do log)") { Status = status; }
        internal BankError(HttpStatusCode status, string safeMessage, bool sanitized)
            : base(sanitized ? safeMessage : "API bancária HTTP " + (int)status) { Status = status; }
    }

    internal sealed class Sicredi : IBankApi
    {
        private readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        private readonly BankAccount conta;
        private readonly string url, apiKey;
        private string token, refresh;
        private DateTime tokenValidoAte, refreshValidoAte;
        internal Sicredi(BankAccount conta)
        {
            this.conta = conta;
            url = Config.BaseUrl();
            apiKey = Config.ApiKey();
            if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("API key não configurada.");
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
        public void Dispose() => http.Dispose();
        public Task TestarAutenticacao() => Authenticate();
        private async Task Authenticate()
        {
            if (DateTime.UtcNow < tokenValidoAte) return;
            using (var cancellation = Program.ActionCancellation()) {
            var renewing = refresh != null && DateTime.UtcNow < refreshValidoAte;
            var form = renewing
                ? new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh }
                : new Dictionary<string, string> { ["grant_type"] = "password", ["username"] = conta.Beneficiario + conta.Cooperativa,
                    ["password"] = conta.CodigoAcesso, ["scope"] = "cobranca" };
            var authUrl = url + "/auth/openapi/token";
            var username = renewing ? conta.Beneficiario + conta.Cooperativa : form["username"];
            var diagnostic = "Sicredi autenticação: ambiente=produção; URL=" + authUrl +
                "; beneficiário=" + SafeIdentifier(conta.Beneficiario) + "; cooperativa=" + SafeIdentifier(conta.Cooperativa) +
                "; username=" + SafeIdentifier(username) + "; comprimento Código de Acesso=" +
                (conta.CodigoAcesso == null ? "nulo" : conta.CodigoAcesso.Length.ToString(CultureInfo.InvariantCulture)) +
                "; origem x-api-key=produção (sicrediProducaoApiKey); grant_type=" + form["grant_type"] +
                "; caracteres anômalos: beneficiário=" + CharacterIssues(conta.Beneficiario) +
                ", cooperativa=" + CharacterIssues(conta.Cooperativa) +
                ", Código de Acesso=" + CharacterIssues(conta.CodigoAcesso);
            Log.Write("Sicredi", conta.Id.ToString(), diagnostic);
            using (var req = new HttpRequestMessage(HttpMethod.Post, authUrl)) {
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("context", "COBRANCA");
                req.Content = new FormUrlEncodedContent(form);
                using (var res = await http.SendAsync(req, cancellation.Token).ConfigureAwait(false)) {
                    var body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode) {
                        var safeError = SafeError(res.StatusCode, body);
                        Log.Error("Sicredi", conta.Id.ToString(), "Autenticação: " + safeError);
                        throw new BankError(res.StatusCode, safeError, true);
                    }
                    Log.Write("Sicredi", conta.Id.ToString(), "Autenticação: HTTP " + (int)res.StatusCode + "; sucesso");
                    var json = Json.Object(body);
                    token = Json.String(json, "access_token");
                    refresh = Json.String(json, "refresh_token");
                    if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Autenticação sem access_token.");
                    var expires = Json.Money(json, "expires_in") ?? 300;
                    var refreshExpires = Json.Money(json, "refresh_expires_in") ?? 0;
                    tokenValidoAte = DateTime.UtcNow.AddSeconds((double)Math.Max(1, expires - 20));
                    refreshValidoAte = DateTime.UtcNow.AddSeconds((double)Math.Max(0, refreshExpires - 20));
                }
            }
            }
        }
        private static string SafeIdentifier(string value)
        {
            if (value == null) return "nulo";
            var chars = value.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                if (!char.IsDigit(chars[i]) || chars[i] > '9') chars[i] = '?';
            return new string(chars);
        }
        private static string CharacterIssues(string value)
        {
            if (value == null) return "nulo";
            var spaces = 0;
            var invisible = 0;
            foreach (var ch in value) {
                if (char.IsWhiteSpace(ch)) spaces++;
                else if (char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format ||
                    char.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark ||
                    char.GetUnicodeCategory(ch) == UnicodeCategory.EnclosingMark) invisible++;
            }
            return "espaços=" + spaces + ", invisíveis=" + invisible;
        }
        private async Task<string> Send(HttpMethod method, string path, string json = null, bool allow404 = false)
        {
            await Authenticate().ConfigureAwait(false);
            using (var cancellation = Program.ActionCancellation()) {
            using (var req = new HttpRequestMessage(method, url + path)) {
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("cooperativa", conta.Cooperativa);
                req.Headers.Add("posto", conta.Posto);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using (var res = await http.SendAsync(req, cancellation.Token).ConfigureAwait(false)) {
                    var body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (allow404 && res.StatusCode == HttpStatusCode.NotFound) return null;
                    if (!res.IsSuccessStatusCode) throw new BankError(res.StatusCode, SafeError(res.StatusCode, body), true);
                    return body;
                }
            }
            }
        }
        private string SafeError(HttpStatusCode status, string body)
        {
            var message = "Sicredi: HTTP " + (int)status;
            try {
                var obj = Json.Object(body);
                foreach (var key in new[] { "error", "error_description", "title", "detail", "message", "mensagem" }) {
                    var value = Json.Field(obj, key) as string;
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    foreach (var secret in new[] { conta.CodigoAcesso, token, refresh, apiKey })
                        if (!string.IsNullOrEmpty(secret)) value = value.Replace(secret, "[REDACTED]");
                    value = value.Replace("\r", " ").Replace("\n", " ");
                    message += "; " + key + "=" + (value.Length <= 500 ? value : value.Substring(0, 500));
                }
            }
            catch { /* Resposta não reconhecida: registrar apenas o status HTTP. */ }
            return message;
        }
        internal Task<string> ConsultarCadastrado(int boletoId) => Send(HttpMethod.Get,
            "/cobranca/boleto/v1/boletos/cadastrados?codigoBeneficiario=" + conta.Beneficiario + "&idTituloEmpresa=" + boletoId, null, true);
        public Task<string> Registrar(string json) => Send(HttpMethod.Post, "/cobranca/boleto/v1/boletos", json);
        internal static LiquidationData InterpretarLiquidacao(Dictionary<string, object> item) => new LiquidationData {
            BoletoId = Json.String(item, "idTituloEmpresa"), NossoNumero = Json.String(item, "nossoNumero"),
            ValorNominal = Json.Money(item, "valor"),
            ValorPago = Json.Money(item, "valorLiquidado") ?? Json.Money(item, "valorPago"),
            LiquidacaoConfirmada = !Json.String(item, "tipoLiquidacao").StartsWith("AVISO DE PAGAMENTO", StringComparison.OrdinalIgnoreCase) &&
                Json.String(item, "tipoLiquidacao").IndexOf("PARCIAL", StringComparison.OrdinalIgnoreCase) < 0,
            DataPagamento = Json.Date(item, "dataPagamento"), Original = item
        };
        internal Task<string> Liquidados(DateTime dia, int pagina) => Send(HttpMethod.Get,
            "/cobranca/boleto/v1/boletos/liquidados/dia?codigoBeneficiario=" + conta.Beneficiario +
            "&dia=" + Uri.EscapeDataString(dia.ToString("dd/MM/yyyy")) + "&pagina=" + pagina);
    }
}
