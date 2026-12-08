using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AzurraIntegracaoBancaria
{
    internal static partial class Program
    {
        private static void ProcessAction(SqlConnection c, string banco, int id)
        {
            using (var hold = Db.Lock(c, "AzurraBoletoAcao:" + id)) {
                if (hold == null) return;
                int tipoAcao;
                int? boletoId, contaId;
                bool eligible;
                using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto_Acao
                    SET Situacao='PROCESSANDO',Tentativas=Tentativas+1,IniciadaEm=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120),RetornoAcao=NULL,ProximaTentativaEm=NULL
                    OUTPUT inserted.TipoAcao,inserted.Boleto_ID,inserted.Conta_ID
                    WHERE Acao_ID=@id AND TipoAcao IN (1,2,3) AND (Situacao='PENDENTE' OR
                    Situacao IN ('REPETIR','INCONCLUSIVA','CORRIGIR'))", "@id", id))
                using (var r = cmd.ExecuteReader()) {
                    eligible = r.Read();
                    if (eligible) {
                        tipoAcao = r.GetInt32(0);
                        boletoId = r.IsDBNull(1) ? (int?)null : r.GetInt32(1);
                        contaId = r.IsDBNull(2) ? (int?)null : r.GetInt32(2);
                    } else {
                        tipoAcao = 0;
                        boletoId = contaId = null;
                    }
                }
                if (!eligible) {
                    using (var check = Db.Cmd(c, null, "SELECT Situacao FROM dbo.Financeiro_Parcela_Boleto_Acao WHERE Acao_ID=@id", "@id", id)) {
                        var situation = check.ExecuteScalar() as string;
                        if (situation == "PROCESSANDO" || situation == "CONCLUIDA") return;
                    }
                    throw new InvalidOperationException("Ação inexistente ou não elegível: " + id);
                }
                try {
                    int parcelaId = 0;
                    if (tipoAcao == 1) {
                        if (!boletoId.HasValue) throw new ArgumentException("Ação de registro sem Boleto_ID.");
                        using (var check = Db.Cmd(c, null, @"SELECT CASE WHEN RemessaData IS NOT NULL OR RecebidoData IS NOT NULL
                            THEN 1 ELSE 0 END FROM dbo.Financeiro_Parcela_Boleto WHERE Boleto_ID=@id", "@id", boletoId.Value)) {
                            var legacy = check.ExecuteScalar();
                            if (legacy != null && Convert.ToInt32(legacy) != 0)
                                throw new ArgumentException("Boleto já enviado ou recebido por CNAB; registro API bloqueado.");
                        }
                        using (var cmd = Db.Cmd(c, null, "SELECT Parcela_ID,Conta_ID FROM dbo.Financeiro_Parcela_Boleto WHERE Boleto_ID=@id", "@id", boletoId.Value))
                        using (var r = cmd.ExecuteReader()) {
                            if (!r.Read() || r.IsDBNull(0) || r.IsDBNull(1)) throw new ArgumentException("Boleto sem parcela ou conta.");
                            parcelaId = r.GetInt32(0);
                            var contaBoleto = r.GetInt32(1);
                            if (contaId.HasValue && contaId.Value != contaBoleto)
                                throw new ArgumentException("Conta da ação difere da conta do boleto.");
                            contaId = contaBoleto;
                        }
                    } else if (!contaId.HasValue || boletoId.HasValue)
                        throw new ArgumentException("Ação de conta exige Conta_ID e Boleto_ID nulo.");
                    var account = Account(c, contaId.Value);
                    if (tipoAcao == 3) {
                        EnsureInterCertificate(c, banco, account, id, true);
                        Log.Write(banco, contaId.Value.ToString(), "Certificado Inter preparado: ação " + id);
                        return;
                    }
                    if (tipoAcao == 1 && !account.Habilitada)
                        throw new ArgumentException("Integração desabilitada para esta conta.");
                    if (account.BancoNumero == "077") EnsureInterCertificate(c, banco, account);
                    Validate(account);
                    if (tipoAcao == 2) {
                        string retorno;
                        if (account.BancoNumero == "077") using (var api = new Inter(account, banco, true)) {
                            ((IBankApi)api).TestarAutenticacao().GetAwaiter().GetResult();
                            api.Listar(DateTime.Today, DateTime.Today, 0).GetAwaiter().GetResult();
                            var validade = api.CertificadoValidade;
                            validade = new DateTime(validade.Year, validade.Month, validade.Day,
                                validade.Hour, validade.Minute, validade.Second);
                            using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.ContaBancaria
                                SET ApiCertificadoValidade=@validade WHERE Conta_ID=@conta",
                                "@validade", validade, "@conta", contaId.Value)) cmd.ExecuteNonQuery();
                            retorno = "OK | Validade certificado: " + validade.ToString("yyyy-MM-dd HH:mm:ss");
                        } else using (var api = new Sicredi(account)) {
                            ((IBankApi)api).TestarAutenticacao().GetAwaiter().GetResult();
                            api.Liquidados(DateTime.Today, 0).GetAwaiter().GetResult();
                            retorno = "OK";
                        }
                        using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto_Acao
                            SET Situacao='CONCLUIDA',ConcluidaEm=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120),RetornoAcao=@retorno WHERE Acao_ID=@id",
                            "@retorno", retorno, "@id", id)) cmd.ExecuteNonQuery();
                        Log.Write(banco, contaId.Value.ToString(), "Conexão bancária validada: ação " + id);
                        return;
                    }
                    if (account.BancoNumero == "077") {
                        ProcessInterAction(c, banco, id, boletoId.Value, parcelaId, contaId.Value, account);
                    } else using (var api = new Sicredi(account)) {
                        string marcador;
                        using (var cmd = Db.Cmd(c, null, "SELECT ApiIdentificador FROM dbo.Financeiro_Parcela_Boleto WHERE Boleto_ID=@id", "@id", boletoId.Value))
                            marcador = cmd.ExecuteScalar() as string;
                        var existing = api.ConsultarCadastrado(boletoId.Value).GetAwaiter().GetResult();
                        if (existing != null) { SaveRegistration(c, id, boletoId.Value, existing); Log.Write(banco, contaId.Value.ToString(), "Registro conciliado: ação " + id); return; }
                        if (marcador == InterEnvioInconclusivo)
                            throw new InvalidOperationException("Envio Sicredi inconclusivo sem boleto localizado; ação inconclusiva.");
                        if (!string.IsNullOrWhiteSpace(marcador))
                            throw new InvalidOperationException("Identificador bancário inesperado no boleto Sicredi.");
                        var payload = RegistrationPayload(c, boletoId.Value, parcelaId, contaId.Value, account);
                        using (var mark = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto
                            SET ApiIdentificador=@marcador WHERE Boleto_ID=@id AND ApiIdentificador IS NULL",
                            "@marcador", InterEnvioInconclusivo, "@id", boletoId.Value))
                            if (mark.ExecuteNonQuery() != 1) throw new InvalidOperationException("Não foi possível reservar o envio Sicredi.");
                        string response;
                        try { response = ((IBankApi)api).Registrar(payload).GetAwaiter().GetResult(); }
                        catch (BankError ex) when ((int)ex.Status == 400 || (int)ex.Status == 401 ||
                                                   (int)ex.Status == 403 || (int)ex.Status == 422) {
                            using (var reset = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto
                                SET ApiIdentificador=NULL WHERE Boleto_ID=@id AND ApiIdentificador=@marcador",
                                "@id", boletoId.Value, "@marcador", InterEnvioInconclusivo)) reset.ExecuteNonQuery();
                            throw;
                        }
                        SaveRegistration(c, id, boletoId.Value, response);
                        Log.Write(banco, contaId.Value.ToString(), "Boleto registrado: ação " + id);
                    }
                }
                catch (Exception ex) {
                     var status = ex is TimeoutException || ex is System.Threading.Tasks.TaskCanceledException ||
                         ex is System.Net.Http.HttpRequestException ||
                         ex is BankError be && ((int)be.Status == 429 || (int)be.Status >= 500) ||
                         ex.Message.Contains("ação inconclusiva") ? "INCONCLUSIVA" : "CORRIGIR";
                    ActionDeadlineUtc = null;
                    using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto_Acao
                         SET Situacao=@status,RetornoAcao=@erro,ProximaTentativaEm=NULL WHERE Acao_ID=@id",
                        "@status", status, "@erro", ex.Message.Substring(0, Math.Min(2000, ex.Message.Length)), "@id", id)) cmd.ExecuteNonQuery();
                    throw;
                }
            }
        }

    }
}

