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
        private static int StoreOccurrence(SqlConnection c, int contaId, Dictionary<string, object> item, string error)
        {
            var raw = Json.Serialize(item);
            var hash = ContentHash(raw);
            var nn = Inter.NossoNumero(item);
            var bankId = Inter.Codigo(item);
            if (!Guid.TryParse(bankId, out _)) bankId = null;
            var situation = error.Contains("já paga ou conciliada") ||
                error.Contains("diferença financeira") ||
                error.Contains("ausente/inválido") ? "CORRIGIR" : "PENDENTE";
            var safeError = error.Substring(0, Math.Min(2000, error.Length));
            using (var cmd = Db.Cmd(c, null, @"IF EXISTS(SELECT 1 FROM dbo.Financeiro_Parcela_Boleto_OcorrenciaApi WITH(UPDLOCK,HOLDLOCK)
                    WHERE Conta_ID=@conta AND ((@bankId IS NOT NULL AND IdentificadorBanco=@bankId) OR (@bankId IS NULL AND ChaveConteudo=@hash)))
                UPDATE dbo.Financeiro_Parcela_Boleto_OcorrenciaApi SET
                    Tentativas=CASE WHEN Situacao='CORRIGIR' THEN Tentativas ELSE Tentativas+1 END,Erro=@erro,
                    RespostaJson=@json,Situacao=CASE WHEN Situacao='CORRIGIR' THEN 'CORRIGIR' ELSE @situacao END
                    WHERE Conta_ID=@conta AND ((@bankId IS NOT NULL AND IdentificadorBanco=@bankId) OR (@bankId IS NULL AND ChaveConteudo=@hash));
                ELSE INSERT INTO dbo.Financeiro_Parcela_Boleto_OcorrenciaApi(Conta_ID,IdentificadorBanco,NossoNumero,ChaveConteudo,RespostaJson,Tentativas,Erro,Situacao)
                    VALUES(@conta,@bankId,@nn,@hash,@json,1,@erro,@situacao);
                SELECT Ocorrencia_ID FROM dbo.Financeiro_Parcela_Boleto_OcorrenciaApi
                    WHERE Conta_ID=@conta AND ((@bankId IS NOT NULL AND IdentificadorBanco=@bankId) OR (@bankId IS NULL AND ChaveConteudo=@hash))",
                "@conta", contaId, "@bankId", bankId, "@hash", hash, "@nn", nn, "@json", raw, "@erro", safeError,
                "@situacao", situation)) {
                ConfigureHashParameter(cmd);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
        }
        private static void ConfigureHashParameter(SqlCommand cmd)
        {
            cmd.Parameters["@hash"].SqlDbType = SqlDbType.VarChar;
            cmd.Parameters["@hash"].Size = 64;
        }
        private static string ContentHash(string raw)
        {
            byte[] hashBytes;
            using (var sha = SHA256.Create()) hashBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
            return BitConverter.ToString(hashBytes).Replace("-", "");
        }
        private static void ReprocessOccurrences(SqlConnection c, string banco, BankAccount a)
        {
            var ids = new List<int>();
            using (var cmd = Db.Cmd(c, null, @"SELECT Ocorrencia_ID FROM dbo.Financeiro_Parcela_Boleto_OcorrenciaApi
                WHERE Conta_ID=@conta AND Situacao='PENDENTE'", "@conta", a.Id))
            using (var r = cmd.ExecuteReader()) while (r.Read()) ids.Add(r.GetInt32(0));
            foreach (var id in ids) {
                string raw;
                using (var cmd = Db.Cmd(c, null, "SELECT RespostaJson FROM dbo.Financeiro_Parcela_Boleto_OcorrenciaApi WHERE Ocorrencia_ID=@id", "@id", id))
                    raw = cmd.ExecuteScalar() as string;
                if (raw == null) continue;
                try {
                    ApplyLiquidation(c, a, Json.Object(raw));
                    using (var cmd = Db.Cmd(c, null, "DELETE dbo.Financeiro_Parcela_Boleto_OcorrenciaApi WHERE Ocorrencia_ID=@id", "@id", id)) cmd.ExecuteNonQuery();
                    Log.Write(banco, a.Id.ToString(), "Liquidação pendente resolvida: " + id);
                }
                catch (Exception ex) {
                    var status = ex.Message.Contains("já paga ou conciliada") ||
                        ex.Message.Contains("diferença financeira") || ex.Message.Contains("ausente/inválido")
                        ? "CORRIGIR" : "PENDENTE";
                    using (var cmd = Db.Cmd(c, null, @"UPDATE dbo.Financeiro_Parcela_Boleto_OcorrenciaApi
                        SET Tentativas=Tentativas+1,Erro=@erro,Situacao=@status WHERE Ocorrencia_ID=@id",
                        "@erro", ex.Message.Substring(0, Math.Min(2000, ex.Message.Length)), "@status", status, "@id", id)) cmd.ExecuteNonQuery();
                    Log.Write(banco, a.Id.ToString(), "Reprocessamento " + id + ": " + ex.Message);
                }
            }
        }

    }
}

