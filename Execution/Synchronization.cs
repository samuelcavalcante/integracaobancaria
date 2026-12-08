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
        private static int SyncAll()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            Log.Write("Geral", "Geral", "Início sincronização");
            int errors = 0;
            using (var master = Db.Open("master"))
            using (var global = Db.Lock(master, "AzurraIntegracaoBancaria:Sincronizar")) {
            if (global == null) { Log.Write("Geral", "Geral", "Sincronização já em execução"); return 0; }
            var bancos = Db.Catalogs();
            Log.Write("Geral", "Geral", "Bancos ERP_* online encontrados: " + bancos.Count);
            int bancosVisitados = 0;
            int bancosSemIntegracao = 0, bancosComIntegracao = 0, bancosSemContas = 0, contasElegiveis = 0;
            foreach (var banco in bancos) {
                bancosVisitados++;
                try {
                    using (var c = Db.Open(banco)) {
                        if (!Db.HasIntegrationSchema(c)) { bancosSemIntegracao++; continue; }
                        bancosComIntegracao++;
                        var accountIds = AccountIds(c);
                        contasElegiveis += accountIds.Count;
                        if (accountIds.Count == 0) bancosSemContas++;
                        else { Log.Section(); Log.Write("Geral", "Geral", banco); }
                        foreach (var accountId in accountIds) {
                            BankAccount conta = null;
                            var counts = new int[6]; // recebidos, baixados, pagos, conciliados, não localizados, outras pendências
                            string etapa = "carregar cadastro bancário";
                            try {
                                conta = Account(c, accountId);
                                etapa = "obter lock da conta";
                                using (var hold = Db.Lock(c, "AzurraBankingSync:" + conta.Id)) {
                                    if (hold == null) { Log.Write(banco, conta.Id.ToString(), "Sincronização já em execução"); continue; }
                                    Log.Write(banco, conta.Id.ToString(), "Conta: " + conta.Id + " - Banco " + conta.BancoNumero);
                                     if (!conta.Habilitada) {
                                         Log.Write(banco, conta.Id.ToString(), "Conta desabilitada: consulta de pagamentos ignorada");
                                         continue;
                                     }
                                    {
                                        etapa = "reprocessar liquidações pendentes";
                                        ReprocessOccurrences(c, banco, conta);
                                        var from = conta.UltimoSucesso.HasValue ? conta.UltimoSucesso.Value.Date.AddDays(-1) : DateTime.Today.AddDays(-1);
                                        if (!conta.UltimoSucesso.HasValue && conta.Inicio.HasValue) from = conta.Inicio.Value.Date;
                                        if (conta.Inicio.HasValue && from < conta.Inicio.Value.Date) from = conta.Inicio.Value.Date;
                                        var until = DateTime.Today;
                                        Log.Write(banco, conta.Id.ToString(), "Período: " + from.ToString("dd/MM/yyyy") + " a " + until.ToString("dd/MM/yyyy"));
                                        etapa = (conta.BancoNumero == "077" ? "validar PFX e consultar pagamentos Inter" : "consultar pagamentos Sicredi") +
                                            " de " + from.ToString("yyyy-MM-dd") + " a " + until.ToString("yyyy-MM-dd");
                                        if (conta.BancoNumero == "077") SyncInter(c, banco, conta, from, until,
                                            counts);
                                        else using (var api = new Sicredi(conta)) for (var day = from; day <= until; day = day.AddDays(1)) {
                                            for (int page = 0; ; page++) {
                                                if (page > 100000) throw new InvalidOperationException("Paginação excedeu o limite de proteção.");
                                                var response = api.Liquidados(day, page).GetAwaiter().GetResult();
                                                var items = Json.Items(response);
                                                foreach (var item in items) ProcessTitle(c, banco, conta, item, null, counts);
                                                var hasNext = Json.HasNext(response);
                                                if (hasNext == false || (!hasNext.HasValue && items.Count < 500)) break;
                                            }
                                        }
                                        if (counts[0] != counts[1] + counts[2] + counts[3] + counts[4] + counts[5])
                                            throw new InvalidOperationException("Nem todos os títulos retornados foram classificados; sincronização não avançou.");
                                        etapa = "gravar última sincronização";
                                        using (var cmd = Db.Cmd(c, null,
                                            "UPDATE dbo.ContaBancaria SET ApiUltimaSincronizacaoSucesso=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120) WHERE Conta_ID=@id", "@id", conta.Id)) cmd.ExecuteNonQuery();
                                    }
                                    Log.Write(banco, conta.Id.ToString(), "Títulos encontrados: " + counts[0]);
                                    Log.Write(banco, conta.Id.ToString(), "Títulos baixados: " + counts[1]);
                                    Log.Write(banco, conta.Id.ToString(), "Já pagos: " + counts[2]);
                                    Log.Write(banco, conta.Id.ToString(), "Já conciliados: " + counts[3]);
                                    Log.Write(banco, conta.Id.ToString(), "Não localizados: " + counts[4]);
                                    Log.Write(banco, conta.Id.ToString(), "Outras pendências: " + counts[5]);
                                }
                            }
                            catch (Exception ex) { errors++; Log.Error(banco, accountId.ToString(), "Falha na conta " + accountId + "; etapa=" + etapa + "; detalhe=" + Log.Diagnostic(ex, conta)); }
                        }
                    }
                }
                catch (Exception ex) { errors++; Log.Error(banco, "Geral", "Falha no banco " + banco + ": " + Log.Diagnostic(ex)); }
            }
            Log.Section();
            Log.Write("Geral", "Geral", "Término sincronização");
            Log.Write("Geral", "Geral", "Bancos visitados: " + bancosVisitados + "/" + bancos.Count);
            Log.Write("Geral", "Geral", "Contas processadas: " + contasElegiveis);
            Log.Write("Geral", "Geral", "Falhas: " + errors);
            Log.Write("Geral", "Geral", "Tempo de execução: " + Math.Round(timer.Elapsed.TotalSeconds, 1) + " segundos");
            return errors == 0 && !Log.Failed ? 0 : 1;
            }
        }

        private static void SyncInter(SqlConnection c, string banco, BankAccount conta, DateTime from, DateTime until,
            int[] counts)
        {
            EnsureInterCertificate(c, banco, conta);
            using (var api = new Inter(conta, banco)) {
                for (var start = from; start <= until; start = start.AddDays(90)) {
                    var end = start.AddDays(89) < until ? start.AddDays(89) : until;
                    var foundInPeriod = 0;
                    for (var page = 0; ; page++) {
                        if (page > 100000) throw new InvalidOperationException("Paginação Inter excedeu o limite.");
                        var root = Json.Object(api.Listar(start, end, page).GetAwaiter().GetResult());
                        var items = InterItems(root);
                        foundInPeriod += items.Count;
                        foreach (var item in items) {
                            ProcessTitle(c, banco, conta, item, () => {
                                if (Json.String(Inter.Cobranca(item), "situacao") != "RECEBIDO")
                                    throw new InvalidOperationException("Situação retornada pela lista Inter: " + Json.String(Inter.Cobranca(item), "situacao"));
                                var codigo = Inter.Codigo(item);
                                if (!Guid.TryParse(codigo, out _)) throw new InvalidOperationException("Cobrança Inter recebida sem identificador.");
                                var detail = Json.Object(api.Consultar(codigo).GetAwaiter().GetResult());
                                var cobranca = Inter.Cobranca(detail);
                                if (cobranca == null || Json.String(cobranca, "codigoSolicitacao") != codigo ||
                                    Json.String(cobranca, "situacao") != "RECEBIDO")
                                    throw new InvalidOperationException("Detalhe Inter não corresponde à cobrança recebida.");
                                return detail;
                            }, counts);
                        }
                        var last = Json.Field(root, "ultimaPagina");
                        if (last == null) throw new InvalidOperationException("Paginação Inter sem ultimaPagina.");
                        if (Convert.ToBoolean(last)) break;
                    }
                    Log.Write(banco, conta.Id.ToString(), "Período consultado: " + start.ToString("dd/MM/yyyy") +
                        " a " + end.ToString("dd/MM/yyyy") + "; títulos encontrados: " + foundInPeriod);
                }
            }
        }

        private static void ProcessTitle(SqlConnection c, string banco, BankAccount conta,
            Dictionary<string, object> listed, Func<Dictionary<string, object>> loadDetail, int[] counts)
        {
            counts[0]++;
            var item = listed;
            int boletoId = 0, parcelaId = 0;
            string result;
            try {
                if (loadDetail != null) item = loadDetail();
                ApplyLiquidation(c, conta, item, out boletoId, out parcelaId);
                counts[1]++;
                result = "BAIXADO";
            }
            catch (Exception ex) {
                int existing = 0;
                if (parcelaId != 0 && ex is InvalidOperationException &&
                    ex.Message == "Parcela já paga ou conciliada; requer conferência manual.") {
                    using (var cmd = Db.Cmd(c, null, @"SELECT CASE WHEN ConciliacaoBancaria_Data IS NOT NULL THEN 2
                        WHEN Parcela_DataPagamento IS NOT NULL THEN 1 ELSE 0 END
                        FROM dbo.Financeiro_Parcela WHERE Parcela_ID=@id", "@id", parcelaId))
                        existing = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
                }
                if (existing == 1) { counts[2]++; result = "JÁ PAGO; parcela preservada"; }
                else if (existing == 2) { counts[3]++; result = "JÁ CONCILIADO; parcela preservada"; }
                else {
                    var occurrenceId = StoreOccurrence(c, conta.Id, item, ex.Message);
                    if (ex.Message.Contains("não localizado")) {
                        counts[4]++;
                        result = "NÃO LOCALIZADO";
                    } else {
                        counts[5]++;
                        result = "PENDENTE";
                    }
                    result += "; ocorrência=" + occurrenceId;
                    result += "; motivo=" + Log.Diagnostic(ex, conta);
                }
            }
            var nn = Json.NestedString(item, "nossoNumero");
            var seu = conta.BancoNumero == "077" ? Json.String(Inter.Cobranca(item), "seuNumero") : Json.String(item, "idTituloEmpresa");
            var paymentDate = conta.BancoNumero == "077" ? Json.String(Inter.Cobranca(item), "dataSituacao") : Json.String(item, "dataPagamento");
            var values = conta.BancoNumero == "077" ? Inter.InterpretarLiquidacao(item) : Sicredi.InterpretarLiquidacao(item);
            decimal juros = 0m, desconto = 0m;
            if (values.ValorNominal.HasValue && values.ValorPago.HasValue)
                CalculateDifference(values.ValorNominal.Value, values.ValorPago.Value, out juros, out desconto);
            var culture = CultureInfo.GetCultureInfo("pt-BR");
            Log.Write(banco, conta.Id.ToString(), "Título: NossoNúmero=" + (string.IsNullOrWhiteSpace(nn) ? "-" : nn) +
                "; SeuNúmero=" + (string.IsNullOrWhiteSpace(seu) ? "-" : seu) +
                "; pagamento=" + (string.IsNullOrWhiteSpace(paymentDate) ? "-" : paymentDate) +
                "; nominal=" + (values.ValorNominal.HasValue ? values.ValorNominal.Value.ToString("N2", culture) : "-") +
                "; recebido=" + (values.ValorPago.HasValue ? values.ValorPago.Value.ToString("N2", culture) : "-") +
                "; juros=" + (values.ValorNominal.HasValue && values.ValorPago.HasValue ? juros.ToString("N2", culture) : "-") +
                "; desconto=" + (values.ValorNominal.HasValue && values.ValorPago.HasValue ? desconto.ToString("N2", culture) : "-") +
                "; Boleto_ID=" + (boletoId == 0 ? "-" : boletoId.ToString()) +
                "; Parcela_ID=" + (parcelaId == 0 ? "-" : parcelaId.ToString()) +
                "; resultado=" + result);
        }

    }
}

