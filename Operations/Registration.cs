using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AzurraIntegracaoBancaria
{
    internal static partial class Program
    {
        private static void ProcessInterAction(SqlConnection c, string banco, int actionId, int boletoId, int parcelaId, int contaId, BankAccount account)
        {
            using (var api = new Inter(account, banco)) {
                string codigo;
                using (var cmd = Db.Cmd(c, null, "SELECT ApiIdentificador FROM dbo.Financeiro_Parcela_Boleto WHERE Boleto_ID=@id", "@id", boletoId))
                    codigo = cmd.ExecuteScalar() as string;
                if (string.IsNullOrWhiteSpace(codigo) || codigo == InterEnvioInconclusivo) {
                    DateTime? documento;
                    using (var cmd = Db.Cmd(c, null, "SELECT Titulo_DataDocumento FROM dbo.Financeiro_Parcela_Boleto WHERE Boleto_ID=@id", "@id", boletoId)) {
                        var value = cmd.ExecuteScalar();
                        documento = value == null || value == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(value);
                    }
                    if (!documento.HasValue || documento.Value.Date > DateTime.Today)
                        throw new ArgumentException("Data do documento necessária para conciliar cobrança Inter.");
                    var matches = new List<Dictionary<string, object>>();
                    for (var start = documento.Value.Date; start <= DateTime.Today; start = start.AddDays(90)) {
                        var end = start.AddDays(89) < DateTime.Today ? start.AddDays(89) : DateTime.Today;
                        for (var page = 0; ; page++) {
                            if (page > 100000) throw new InvalidOperationException("Paginação de busca Inter excedeu o limite.");
                            var found = Json.Object(api.BuscarPorSeuNumero(boletoId, start, end, page).GetAwaiter().GetResult());
                            matches.AddRange(InterItems(found).Where(x => Json.String(Inter.Cobranca(x), "seuNumero") == boletoId.ToString()));
                            var last = Json.Field(found, "ultimaPagina");
                            if (last == null) throw new InvalidOperationException("Busca Inter sem ultimaPagina.");
                            if (Convert.ToBoolean(last)) break;
                        }
                    }
                    if (matches.Count > 1) throw new InvalidOperationException("Mais de uma cobrança Inter com o mesmo Boleto_ID.");
                    if (matches.Count == 1) {
                        codigo = Inter.Codigo(matches[0]);
                        if (!Guid.TryParse(codigo, out _))
                            throw new InvalidOperationException("Cobrança Inter encontrada sem codigoSolicitacao; ação inconclusiva.");
                    }
                    if (string.IsNullOrWhiteSpace(codigo) || codigo == InterEnvioInconclusivo) {
                        if (codigo == InterEnvioInconclusivo)
                            throw new InvalidOperationException("Envio Inter inconclusivo sem cobrança localizada; ação inconclusiva.");
                        var payload = InterPayload(c, boletoId, parcelaId, contaId);
                        using (var mark = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto SET ApiIdentificador=@marcador
                            WHERE Boleto_ID=@id AND ApiIdentificador IS NULL",
                            "@marcador", InterEnvioInconclusivo, "@id", boletoId))
                            if (mark.ExecuteNonQuery() != 1) throw new InvalidOperationException("Não foi possível reservar o envio Inter.");
                        string raw;
                        try { raw = ((IBankApi)api).Registrar(payload).GetAwaiter().GetResult(); }
                        catch (BankError ex) when ((int)ex.Status == 400 || (int)ex.Status == 401 ||
                                                   (int)ex.Status == 403 || (int)ex.Status == 422) {
                            using (var reset = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto SET ApiIdentificador=NULL
                                WHERE Boleto_ID=@id AND ApiIdentificador=@marcador", "@id", boletoId,
                                "@marcador", InterEnvioInconclusivo)) reset.ExecuteNonQuery();
                            throw;
                        }
                        var response = Json.Object(raw);
                        codigo = Inter.Codigo(response);
                        if (!Guid.TryParse(codigo, out _)) throw new InvalidOperationException("Inter não devolveu codigoSolicitacao; ação inconclusiva.");
                    }
                    using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto SET ApiIdentificador=@codigo
                        WHERE Boleto_ID=@id AND (ApiIdentificador IS NULL OR ApiIdentificador=@marcador OR ApiIdentificador=@codigo)",
                        "@codigo", codigo, "@marcador", InterEnvioInconclusivo, "@id", boletoId))
                        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Identificador Inter não pôde ser salvo.");
                }
                if (!Guid.TryParse(codigo, out _)) throw new InvalidOperationException("ApiIdentificador Inter inválido.");
                while (true) {
                    var details = api.Consultar(codigo).GetAwaiter().GetResult();
                    var obj = Json.Object(details);
                    var cobranca = Inter.Cobranca(obj);
                    if (cobranca == null || Json.String(cobranca, "codigoSolicitacao") != codigo ||
                        Json.String(cobranca, "seuNumero") != boletoId.ToString(CultureInfo.InvariantCulture))
                        throw new InvalidOperationException("Consulta Inter não corresponde ao Boleto_ID; ação inconclusiva.");
                    var situacao = Json.String(cobranca, "situacao");
                    if (situacao == "FALHA_EMISSAO") throw new ArgumentException("Inter informou falha na emissão.");
                    if (situacao == "A_RECEBER" || situacao == "ATRASADO" || situacao == "RECEBIDO") {
                        try {
                            SaveRegistration(c, actionId, boletoId, details, "077");
                            Log.Write(banco, contaId.ToString(), "Boleto Inter registrado: ação " + actionId);
                            return;
                        }
                        catch (InvalidOperationException ex) when
                            (ex.Message == "Resposta Inter sem objeto boleto; ação inconclusiva." ||
                             ex.Message == "Resposta de registro sem dados completos do boleto; ação inconclusiva.") {
                            // Os dados definitivos ainda podem não estar disponíveis.
                        }
                    }
                    var espera = Program.RemainingActionTime();
                    Thread.Sleep(espera < TimeSpan.FromSeconds(2) ? espera : TimeSpan.FromSeconds(2));
                }
            }
        }

        private static List<Dictionary<string, object>> InterItems(Dictionary<string, object> root)
        {
            var value = Json.Field(root, "cobrancas");
            if (!(value is System.Collections.IEnumerable list) || value is string)
                throw new InvalidOperationException("Lista de cobranças Inter não reconhecida.");
            return list.Cast<object>().Select(x => x as Dictionary<string, object> ??
                throw new InvalidOperationException("Cobrança Inter inválida.")).ToList();
        }

        private static string InterPayload(SqlConnection c, int boletoId, int parcelaId, int contaId)
        {
            using (var cmd = Db.Cmd(c, null, @"SELECT bo.Titulo_DataVencimento,bo.Titulo_Valor,bo.Sacado_Nome,bo.Sacado_CPF_CNPJ,
                bo.Sacado_Endereco,bo.Sacado_Bairro,bo.Sacado_Cidade,bo.Sacado_Estado,bo.Sacado_Cep,
                bo.Titulo_JurosTaxaMulta,bo.Titulo_JurosTaxaMora,bo.Titulo_ValorJurosMoraDia
                FROM dbo.Financeiro_Parcela_Boleto bo
                WHERE bo.Boleto_ID=@boleto AND bo.Parcela_ID=@parcela AND bo.Conta_ID=@conta",
                "@boleto", boletoId, "@parcela", parcelaId, "@conta", contaId))
            using (var r = cmd.ExecuteReader()) {
                if (!r.Read() || r.IsDBNull(0) || r.IsDBNull(1)) throw new ArgumentException("Boleto Inter sem vencimento ou valor.");
                var doc = Digits(Convert.ToString(r[3]));
                if (doc.Length != 11 && doc.Length != 14) throw new ArgumentException("Documento do pagador inválido.");
                var pagador = new Dictionary<string, object> {
                    ["tipoPessoa"] = doc.Length == 11 ? "FISICA" : "JURIDICA", ["cpfCnpj"] = doc,
                    ["nome"] = Convert.ToString(r[2]), ["endereco"] = Convert.ToString(r[4]),
                    ["bairro"] = Convert.ToString(r[5]), ["cidade"] = Convert.ToString(r[6]),
                    ["uf"] = Convert.ToString(r[7]), ["cep"] = Digits(Convert.ToString(r[8]))
                };
                var body = new Dictionary<string, object> {
                    ["seuNumero"] = boletoId.ToString(), ["valorNominal"] = Convert.ToDecimal(r[1]),
                    ["dataVencimento"] = r.GetDateTime(0).ToString("yyyy-MM-dd"),
                    ["numDiasAgenda"] = 60,
                    ["pagador"] = pagador,
                    ["formasRecebimento"] = new[] { "BOLETO" }
                };
                decimal multa = r.IsDBNull(9) ? 0m : Convert.ToDecimal(r[9]);
                decimal mora = r.IsDBNull(10) ? 0m : Convert.ToDecimal(r[10]);
                decimal moraDia = r.IsDBNull(11) ? 0m : Convert.ToDecimal(r[11]);
                if (multa > 0m) body["multa"] = new Dictionary<string, object> {
                    ["codigo"] = "PERCENTUAL", ["taxa"] = multa * 100m
                };
                if (moraDia > 0m) body["mora"] = new Dictionary<string, object> {
                    ["codigo"] = "VALORDIA", ["valor"] = moraDia
                };
                else if (mora > 0m) body["mora"] = new Dictionary<string, object> {
                    ["codigo"] = "TAXAMENSAL", ["taxa"] = mora * 30m * 100m
                };
                return Json.Serialize(body);
            }
        }

        private static string RegistrationPayload(SqlConnection c, int boletoId, int parcelaId, int contaId, BankAccount a)
        {
            using (var cmd = Db.Cmd(c, null, @"SELECT bo.Parcela_ID,bo.Titulo_DataVencimento,bo.Titulo_Valor,
                bo.Titulo_NossoNumero,bo.Titulo_Documento,bo.Sacado_Nome,bo.Sacado_CPF_CNPJ,
                bo.Sacado_Endereco,bo.Sacado_Cidade,bo.Sacado_Estado,bo.Sacado_Cep,bo.CNAB_EspecieDocumento
                FROM dbo.Financeiro_Parcela_Boleto bo WHERE bo.Boleto_ID=@boleto AND bo.Parcela_ID=@parcela AND bo.Conta_ID=@conta",
                "@boleto", boletoId, "@parcela", parcelaId, "@conta", contaId)) using (var r = cmd.ExecuteReader()) {
                if (!r.Read()) throw new ArgumentException("Boleto não encontrado na conta.");
                if (r.IsDBNull(0) || r.IsDBNull(1) || r.IsDBNull(2))
                    throw new ArgumentException("Parcela, vencimento ou valor ausente no boleto.");
                string doc = Digits(Convert.ToString(r[6]));
                if (doc.Length != 11 && doc.Length != 14) throw new ArgumentException("Documento do pagador inválido.");
                string seuNumero = Convert.ToString(r[4]) ?? boletoId.ToString();
                if (seuNumero.Length > 10) seuNumero = boletoId.ToString();
                var pagador = new Dictionary<string, object> {
                    ["tipoPessoa"] = doc.Length == 11 ? "PESSOA_FISICA" : "PESSOA_JURIDICA",
                    ["documento"] = doc, ["nome"] = Convert.ToString(r[5])
                };
                if (!r.IsDBNull(7)) pagador["endereco"] = Convert.ToString(r[7]);
                if (!r.IsDBNull(8)) pagador["cidade"] = Convert.ToString(r[8]);
                if (!r.IsDBNull(9)) pagador["uf"] = Convert.ToString(r[9]);
                if (!r.IsDBNull(10)) pagador["cep"] = Digits(Convert.ToString(r[10]));
                var body = new Dictionary<string, object> {
                    ["codigoBeneficiario"] = a.Beneficiario,
                    ["dataVencimento"] = r.GetDateTime(1).ToString("yyyy-MM-dd"),
                    ["especieDocumento"] = Species(Convert.ToString(r[11])),
                    ["tipoCobranca"] = "NORMAL", ["seuNumero"] = seuNumero,
                    ["idTituloEmpresa"] = boletoId.ToString(),
                    ["valor"] = Convert.ToDecimal(r[2]), ["pagador"] = pagador
                };
                string nn = Digits(Convert.ToString(r[3]));
                if (nn.Length == 9) body["nossoNumero"] = nn;
                return Json.Serialize(body);
            }
        }
        private static string Digits(string value) => new string((value ?? "").Where(char.IsDigit).ToArray());
        private static string Species(string code)
        {
            var known = new HashSet<string> {
                "DUPLICATA_MERCANTIL_INDICACAO", "DUPLICATA_RURAL", "NOTA_PROMISSORIA",
                "NOTA_PROMISSORIA_RURAL", "NOTA_SEGUROS", "RECIBO", "LETRA_CAMBIO",
                "NOTA_DEBITO", "DUPLICATA_SERVICO_INDICACAO", "OUTROS",
                "BOLETO_PROPOSTA", "CARTAO_CREDITO", "BOLETO_DEPOSITO"
            };
            if (known.Contains(code ?? "")) return code;
            if (code == "DM") return "DUPLICATA_MERCANTIL_INDICACAO";
            if (code == "DS") return "DUPLICATA_SERVICO_INDICACAO";
            throw new ArgumentException("Espécie de documento não mapeada para API: " + (code ?? "(vazia)"));
        }
        private static void SaveRegistration(SqlConnection c, int actionId, int boletoId, string response, string bancoNumero = "748")
        {
            var obj = Json.Object(response);
            var boleto = bancoNumero == "077" ? Json.Field(obj, "boleto") as Dictionary<string, object> : obj;
            if (boleto == null) throw new InvalidOperationException("Resposta Inter sem objeto boleto; ação inconclusiva.");
            var nn = Digits(bancoNumero == "077" ? Json.String(boleto, "nossoNumero") : Json.NestedString(obj, "nossoNumero"));
            var linha = Digits(bancoNumero == "077" ? Json.String(boleto, "linhaDigitavel") : Json.NestedString(obj, "linhaDigitavel"));
            var barras = Digits(bancoNumero == "077" ? Json.String(boleto, "codigoBarras") : Json.NestedString(obj, "codigoBarras"));
            if (nn.Length != (bancoNumero == "077" ? 11 : 9) ||
                (bancoNumero == "077" && (linha.Length == 0 || barras.Length == 0)))
                throw new InvalidOperationException("Resposta de registro sem dados completos do boleto; ação inconclusiva.");
            if (linha.Length == 0) linha = null;
            if (barras.Length == 0) barras = null;
            using (var tx = c.BeginTransaction()) {
                using (var cmd = Db.Cmd(c, tx, @"UPDATE dbo.Financeiro_Parcela_Boleto SET
                    Titulo_NossoNumero=@nn,Titulo_LinhaDigitavel=COALESCE(@linha,Titulo_LinhaDigitavel),
                    Titulo_CodigoBarras=COALESCE(@barras,Titulo_CodigoBarras) WHERE Boleto_ID=@id",
                    "@nn", nn, "@linha", linha, "@barras", barras, "@id", boletoId))
                    if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Boleto não localizado ao salvar registro.");
                using (var cmd = Db.Cmd(c, tx, @"UPDATE dbo.Financeiro_Parcela_Boleto_Acao SET
                     Situacao='CONCLUIDA',ConcluidaEm=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120),RetornoAcao='OK' WHERE Acao_ID=@id", "@id", actionId)) cmd.ExecuteNonQuery();
                tx.Commit();
            }
        }

    }
}

