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
        private static List<int> AccountIds(SqlConnection c)
        {
            var ids = new List<int>();
            using (var cmd = Db.Cmd(c, null, @"SELECT cb.Conta_ID FROM dbo.ContaBancaria cb
                JOIN dbo.Banco b ON b.Banco_ID=cb.Banco_ID
                WHERE b.Banco_Numero IN ('748','077') AND cb.Conta_Inativo=0
                  AND cb.ApiHabilitada=1"))
            using (var r = cmd.ExecuteReader()) while (r.Read()) ids.Add(r.GetInt32(0));
            return ids;
        }
        private static BankAccount Account(SqlConnection c, int id)
        {
            var all = new List<BankAccount>();
            const string sql = @"SELECT cb.Conta_ID, cb.Conta_NumAgencia, cb.Conta_Posto,
                cb.Conta_NumConta, cn.CNAB_DataCredito,
                cb.ApiCodigoAcesso, cb.ApiDataInicialSincronizacao, cb.ApiUltimaSincronizacaoSucesso,
                b.Banco_Numero, cb.ApiClientId, cb.ApiClientSecret, cb.ApiCertificadoPFX, cb.ApiCertificadoSenha,
                 cb.Conta_NumConta, cb.ApiHabilitada, cb.ApiCertificadoCrt, cb.ApiCertificadoKey
                FROM dbo.ContaBancaria cb JOIN dbo.Banco b ON b.Banco_ID=cb.Banco_ID
                LEFT JOIN dbo.ContaBancaria_CNAB cn ON cn.Conta_ID=cb.Conta_ID
                WHERE b.Banco_Numero IN ('748','077') AND cb.Conta_Inativo=0 AND cb.Conta_ID=@id";
            using (var cmd = Db.Cmd(c, null, sql, "@id", id)) using (var r = cmd.ExecuteReader()) {
                while (r.Read()) {
                    var a = new BankAccount {
                        Id = r.GetInt32(0), Cooperativa = Convert.ToString(r[1]), Posto = Convert.ToString(r[2]),
                        Beneficiario = Convert.ToString(r[3]), DiasCredito = r.IsDBNull(4) ? 0 : Convert.ToInt32(r[4]),
                        CodigoAcesso = r.IsDBNull(5) ? null : r.GetString(5),
                        Inicio = r.IsDBNull(6) ? (DateTime?)null : r.GetDateTime(6),
                        UltimoSucesso = r.IsDBNull(7) ? (DateTime?)null : r.GetDateTime(7),
                        BancoNumero = Convert.ToInt32(r[8]).ToString("000", CultureInfo.InvariantCulture), ClientId = Convert.ToString(r[9]),
                        ClientSecret = Convert.ToString(r[10]), CertificadoPFX = Convert.ToString(r[11]),
                         CertificadoSenha = Convert.ToString(r[12]), ContaCorrente = Convert.ToString(r[13]),
                         Habilitada = r.GetBoolean(14), CertificadoCrt = Convert.ToString(r[15]),
                         CertificadoKey = Convert.ToString(r[16])
                    };
                    all.Add(a);
                }
            }
            if (all.Count != 1) throw new InvalidOperationException("Conta API não encontrada ou configuração CNAB duplicada: " + id);
            return all[0];
        }
        private static void Validate(BankAccount a)
        {
            if (a.BancoNumero == "077") {
                if (string.IsNullOrWhiteSpace(a.ClientId) || string.IsNullOrWhiteSpace(a.ClientSecret) ||
                    string.IsNullOrWhiteSpace(a.CertificadoPFX) || string.IsNullOrWhiteSpace(a.CertificadoSenha))
                     throw new ArgumentException("Credenciais API ausentes na conta " + a.Id);
                return;
            }
            if (a.Cooperativa?.Length != 4 || !a.Cooperativa.All(char.IsDigit) || a.Posto?.Length != 2 || !a.Posto.All(char.IsDigit) ||
                a.Beneficiario?.Length != 5 || !a.Beneficiario.All(char.IsDigit))
                 throw new ArgumentException("Cooperativa, posto ou beneficiário inválido na conta " + a.Id);
             if (string.IsNullOrWhiteSpace(a.CodigoAcesso)) throw new ArgumentException("Código de Acesso ausente na conta " + a.Id);
        }
    }
}

