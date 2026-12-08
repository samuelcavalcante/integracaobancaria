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
        private static void ApplyLiquidation(SqlConnection c, BankAccount a, Dictionary<string, object> item)
        {
            int boletoId, parcelaId;
            ApplyLiquidation(c, a, item, out boletoId, out parcelaId);
        }

        private static void ApplyLiquidation(SqlConnection c, BankAccount a, Dictionary<string, object> item,
            out int boletoLocalizado, out int parcelaLocalizada)
        {
            boletoLocalizado = 0;
            parcelaLocalizada = 0;
            using (var tx = c.BeginTransaction(IsolationLevel.Serializable)) {
                var liquidacao = a.BancoNumero == "077" ? Inter.InterpretarLiquidacao(item) : Sicredi.InterpretarLiquidacao(item);
                string nn = Digits(liquidacao.NossoNumero);
                string externalId = liquidacao.BoletoId;
                int? boletoId = int.TryParse(externalId, out var parsedId) ? parsedId : (int?)null;
                var matched = new List<Tuple<int, int>>();
                using (var cmd = Db.Cmd(c, tx, @"SELECT Boleto_ID,Parcela_ID FROM dbo.Financeiro_Parcela_Boleto WITH(UPDLOCK,HOLDLOCK)
                    WHERE Conta_ID=@conta AND Parcela_ID IS NOT NULL AND
                    (@codigo IS NULL OR ApiIdentificador IS NULL OR ApiIdentificador='' OR ApiIdentificador=@codigo) AND
                    ((@boleto IS NOT NULL AND Boleto_ID=@boleto) OR
                     (@nn<>'' AND REPLACE(REPLACE(REPLACE(REPLACE(Titulo_NossoNumero,'/',''),'-',''),' ',''),'.','')=@nn))",
                    "@conta", a.Id, "@codigo", a.BancoNumero == "077" ? Inter.Codigo(item) : null,
                    "@boleto", boletoId, "@nn", nn))
                using (var r = cmd.ExecuteReader()) while (r.Read()) matched.Add(Tuple.Create(r.GetInt32(0), Convert.ToInt32(r[1])));
                if (matched.Count == 0) throw new InvalidOperationException("Boleto não localizado no ERP.");
                if (matched.Count != 1) throw new InvalidOperationException("Boleto não identificado de forma única no ERP.");
                boletoLocalizado = matched[0].Item1;
                parcelaLocalizada = matched[0].Item2;
                {
                    var paid = liquidacao.ValorPago;
                    var nominal = liquidacao.ValorNominal;
                    var date = liquidacao.DataPagamento;
                    if (!liquidacao.LiquidacaoConfirmada)
                        throw new InvalidOperationException("Liquidação integral não confirmada pelo banco.");
                    if (!paid.HasValue || paid.Value <= 0 || !nominal.HasValue || nominal.Value <= 0 || !date.HasValue)
                        throw new InvalidOperationException("Data, valor nominal ou valor recebido ausente/inválido na resposta bancária.");
                    decimal interest, discount;
                    CalculateDifference(nominal.Value, paid.Value, out interest, out discount);
                    using (var checkNominal = Db.Cmd(c, tx, @"SELECT Titulo_Valor FROM dbo.Financeiro_Parcela_Boleto WITH(UPDLOCK,HOLDLOCK)
                        WHERE Boleto_ID=@boleto AND Parcela_ID=@parcela AND Conta_ID=@conta",
                        "@boleto", matched[0].Item1, "@parcela", matched[0].Item2, "@conta", a.Id)) {
                        var original = checkNominal.ExecuteScalar();
                        if (original == null || original == DBNull.Value || Convert.ToDecimal(original) != nominal.Value)
                            throw new InvalidOperationException("Valor nominal do banco difere do valor original do boleto no ERP.");
                    }
                    {
                        object alreadyPaid;
                        using (var check = Db.Cmd(c, tx, @"SELECT CASE WHEN Parcela_DataPagamento IS NULL AND ConciliacaoBancaria_Data IS NULL THEN 0 ELSE 1 END FROM dbo.Financeiro_Parcela WITH(UPDLOCK,HOLDLOCK)
                            WHERE Parcela_ID=@parcela", "@parcela", matched[0].Item2)) alreadyPaid = check.ExecuteScalar();
                        if (alreadyPaid == null) throw new InvalidOperationException("Parcela vinculada ao boleto não existe.");
                        if (Convert.ToInt32(alreadyPaid) != 0)
                            throw new InvalidOperationException("Parcela já paga ou conciliada; requer conferência manual.");
                        using (var mark = Db.Cmd(c, tx, @"UPDATE dbo.Financeiro_Parcela_Boleto SET
                            RecebidoTipo='1',RecebidoArquivo=@origem,RecebidoPor='INTEGRACAO_API',
                            RecebidoData=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120) WHERE Boleto_ID=@boleto AND RecebidoData IS NULL",
                            "@origem", "API " + (a.BancoNumero == "077" ? "INTER" : "SICREDI"), "@boleto", matched[0].Item1)) mark.ExecuteNonQuery();
                        using (var mark = Db.Cmd(c, tx, @"IF OBJECT_ID('dbo.Financeiro_Parcela_CNAB','U') IS NOT NULL
                            UPDATE dbo.Financeiro_Parcela_CNAB SET
                            RecebidoTipo='1',RecebidoArquivo=@origem,RecebidoPor='INTEGRACAO_API',
                            RecebidoData=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120) WHERE Parcela_ID=@parcela AND RecebidoData IS NULL",
                            "@origem", "API " + (a.BancoNumero == "077" ? "INTER" : "SICREDI"), "@parcela", matched[0].Item2)) mark.ExecuteNonQuery();
                        using (var cmd = Db.Cmd(c, tx, @"UPDATE dbo.Financeiro_Parcela SET
                            Parcela_TipoBaixa='1', Parcela_DataPagamento=@data,
                             Parcela_ValorDesconto=@desconto, Parcela_ValorJuros=@juros, Parcela_ValorPago=@valor,
                             Parcela_DataAlteracao=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120),
                             Parcela_AlteradoPor='INTEGRACAO_API'
                             WHERE Parcela_ID=@parcela AND Parcela_DataPagamento IS NULL AND ConciliacaoBancaria_Data IS NULL",
                            "@data", date.Value.AddDays(a.DiasCredito), "@juros", interest, "@desconto", discount,
                            "@valor", paid.Value, "@parcela", matched[0].Item2)) {
                            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Parcela não foi atualizada.");
                        }
                    }
                }
                tx.Commit();
            }
        }

        private static void CalculateDifference(decimal nominal, decimal paid, out decimal interest, out decimal discount)
        {
            interest = paid > nominal ? paid - nominal : 0m;
            discount = paid < nominal ? nominal - paid : 0m;
        }
    }
}

