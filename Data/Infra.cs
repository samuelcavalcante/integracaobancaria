using System;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Collections;
using System.Collections.Generic;

namespace AzurraIntegracaoBancaria
{
    internal static class Config
    {
        internal static string Get(string name) => ConfigurationManager.AppSettings[name] ?? "";
        internal static string Connection(string catalog)
        {
            var b = new SqlConnectionStringBuilder {
                DataSource = Get("sqlServidor"), InitialCatalog = catalog,
                UserID = DecodeLegacy(Get("sqlUserID")), Password = DecodeLegacy(Get("sqlPassword")),
                ConnectTimeout = 15
            };
            return b.ConnectionString;
        }
        private static string DecodeLegacy(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
        internal static string BaseUrl()
        {
            var url = Get("sicrediProducaoUrl").TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Configure URL HTTPS de produção do Sicredi.");
            return url;
        }
        internal static string ApiKey()
        {
            return Get("sicrediProducaoApiKey");
        }
        internal static string InterUrl()
        {
            var url = Get("interProducaoUrl").TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Configure URL HTTPS de produção do Inter.");
            return url;
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();
        internal static bool Failed { get; private set; }
        internal static string Diagnostic(Exception ex, BankAccount account = null)
        {
            var detail = ex.GetType().Name + ": " + ex.Message;
            if (ex is SqlException sql) detail += "; SQL=" + sql.Number;
            if (ex.InnerException != null && ex.InnerException.Message != ex.Message)
                detail += "; causa=" + ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
            if (account != null) {
                foreach (var secret in new[] { account.CodigoAcesso, account.ClientSecret, account.CertificadoSenha })
                    if (!string.IsNullOrEmpty(secret)) detail = detail.Replace(secret, "[REDACTED]");
            }
            var apiKey = Config.ApiKey();
            if (!string.IsNullOrEmpty(apiKey)) detail = detail.Replace(apiKey, "[REDACTED]");
            var sqlPassword = Config.Get("sqlPassword");
            if (!string.IsNullOrEmpty(sqlPassword)) {
                detail = detail.Replace(sqlPassword, "[REDACTED]");
                try {
                    var decoded = DecodePassword(sqlPassword);
                    if (!string.IsNullOrEmpty(decoded)) detail = detail.Replace(decoded, "[REDACTED]");
                } catch (FormatException) { }
            }
            return detail.Length <= 2000 ? detail : detail.Substring(0, 2000);
        }
        private static string DecodePassword(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
        internal static void Error(string banco, string conta, string message) => Write(banco, conta, "ERRO | " + message);
        internal static void Section() => Append(Environment.NewLine);
        internal static void Write(string banco, string conta, string message)
        {
            var detail = (message ?? "").Replace("\r", " ").Replace("\n", " | ");
            var line = (string.Equals(banco, "Geral", StringComparison.OrdinalIgnoreCase) ?
                DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss") + " - " : "    ") + detail;
            Append(line + Environment.NewLine);
        }
        private static void Append(string content)
        {
            var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Log", "IntegracaoBancaria");
            lock (Gate) {
                try {
                    Directory.CreateDirectory(root);
                    using (var file = new FileStream(Path.Combine(root, DateTime.Now.ToString("yyyyMMdd") + ".txt"),
                        FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var writer = new StreamWriter(file, new UTF8Encoding(false))) {
                        writer.Write(content);
                    }
                }
                catch { Failed = true; }
            }
        }
    }

    internal static class Json
    {
        internal static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        internal static Dictionary<string, object> Object(string json) => Serializer.Deserialize<Dictionary<string, object>>(json);
        internal static string Serialize(object value) => Serializer.Serialize(value);
        internal static object Field(IDictionary<string, object> obj, params string[] names)
        {
            foreach (var name in names) {
                var key = obj.Keys.FirstOrDefault(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
                if (key != null) return obj[key];
            }
            return null;
        }
        internal static string String(IDictionary<string, object> obj, params string[] names) => Convert.ToString(Field(obj, names), System.Globalization.CultureInfo.InvariantCulture);
        internal static string NestedString(object value, params string[] names)
        {
            if (value is IDictionary<string, object> obj) {
                var direct = String(obj, names);
                if (!string.IsNullOrWhiteSpace(direct)) return direct;
                foreach (var child in obj.Values) {
                    var found = NestedString(child, names);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            } else if (value is IEnumerable sequence && !(value is string)) {
                foreach (var child in sequence) {
                    var found = NestedString(child, names);
                    if (!string.IsNullOrWhiteSpace(found)) return found;
                }
            }
            return null;
        }
        internal static decimal? Money(IDictionary<string, object> obj, params string[] names)
        {
            var v = Field(obj, names);
            if (v == null) return null;
            if (decimal.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
            return null;
        }
        internal static DateTime? Date(IDictionary<string, object> obj, params string[] names)
        {
            var v = Field(obj, names);
            if (v == null) return null;
            if (DateTime.TryParse(Convert.ToString(v), System.Globalization.CultureInfo.GetCultureInfo("pt-BR"), System.Globalization.DateTimeStyles.None, out var d)) return d.Date;
            return null;
        }
        internal static List<Dictionary<string, object>> Items(string response)
        {
            object parsed = Serializer.DeserializeObject(response);
            object list = parsed;
            if (parsed is Dictionary<string, object> root) {
                list = Field(root, "boletos", "liquidados", "items", "content", "data", "resultado", "titulos", "registros");
                if (list is Dictionary<string, object> envelope)
                    list = Field(envelope, "boletos", "liquidados", "items", "content", "data", "titulos", "registros");
            }
            if (!(list is IEnumerable a) || list is string || list is IDictionary)
                throw new InvalidOperationException("Formato da lista de liquidados não reconhecido; nenhuma baixa efetuada.");
            return a.Cast<object>().Select(x => x as Dictionary<string, object> ?? throw new InvalidOperationException("Item de liquidação inválido.")).ToList();
        }
        internal static bool? HasNext(string response)
        {
            var root = Object(response);
            var value = Field(root, "hasNext");
            if (value == null) return null;
            if (bool.TryParse(Convert.ToString(value), out var result)) return result;
            throw new InvalidOperationException("hasNext inválido na paginação Sicredi.");
        }
    }

    internal static class Db
    {
        internal static SqlConnection Open(string banco) { var c = new SqlConnection(Config.Connection(banco)); c.Open(); return c; }
        internal static bool HasIntegrationSchema(SqlConnection c)
        {
            using (var cmd = Cmd(c, null, @"SELECT CASE WHEN
                OBJECT_ID('dbo.ContaBancaria','U') IS NOT NULL AND
                OBJECT_ID('dbo.Banco','U') IS NOT NULL AND
                OBJECT_ID('dbo.Financeiro_Parcela_Boleto_Acao','U') IS NOT NULL AND
                COL_LENGTH('dbo.ContaBancaria','ApiHabilitada') IS NOT NULL
                THEN 1 ELSE 0 END")) return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
        internal static SqlCommand Cmd(SqlConnection c, SqlTransaction t, string sql, params object[] values)
        {
            var cmd = new SqlCommand(sql, c, t) { CommandTimeout = Program.CommandTimeoutSeconds() };
            for (int i = 0; i < values.Length; i += 2) cmd.Parameters.AddWithValue((string)values[i], values[i + 1] ?? DBNull.Value);
            return cmd;
        }
        internal static List<string> Catalogs()
        {
            using (var c = Open("master")) using (var cmd = Cmd(c, null,
                "SELECT name FROM sys.databases WHERE name LIKE 'ERP[_]%' AND state_desc='ONLINE' ORDER BY name"))
            using (var r = cmd.ExecuteReader()) { var all = new List<string>(); while (r.Read()) all.Add(r.GetString(0)); return all; }
        }
        internal static IDisposable Lock(SqlConnection c, string resource, int timeoutMs = 0)
        {
            using (var cmd = Cmd(c, null, "DECLARE @r int; EXEC @r=sp_getapplock @Resource=@p, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=@timeout; SELECT @r", "@p", resource, "@timeout", timeoutMs))
                if (Convert.ToInt32(cmd.ExecuteScalar()) < 0) return null;
            return new SessionLock(c, resource);
        }
        private sealed class SessionLock : IDisposable
        {
            private readonly SqlConnection c; private readonly string name;
            internal SessionLock(SqlConnection c, string name) { this.c = c; this.name = name; }
            public void Dispose() { using (var cmd = Cmd(c, null, "EXEC sp_releaseapplock @Resource=@p, @LockOwner='Session'", "@p", name)) cmd.ExecuteNonQuery(); }
        }
    }
}
