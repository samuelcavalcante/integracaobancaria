using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace AzurraIntegracaoBancaria
{
    internal static partial class Program
    {
        private const string InterEnvioInconclusivo = "ENVIO_INCONCLUSIVO";
        private static DateTime? ActionDeadlineUtc;
        internal static TimeSpan RemainingActionTime()
        {
            if (!ActionDeadlineUtc.HasValue) return TimeSpan.FromSeconds(45);
            var remaining = ActionDeadlineUtc.Value - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Tempo limite da ação atingido; resultado inconclusivo.");
            return remaining;
        }

        internal static int CommandTimeoutSeconds() =>
            ActionDeadlineUtc.HasValue ? Math.Max(1, (int)Math.Ceiling(RemainingActionTime().TotalSeconds)) : 60;

        internal static CancellationTokenSource ActionCancellation()
        {
            var cancellation = new CancellationTokenSource();
            if (ActionDeadlineUtc.HasValue) cancellation.CancelAfter(RemainingActionTime());
            return cancellation;
        }
        private static int Main(string[] args)
        {
            Log.Section();
            var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            Log.Write("Geral", "Geral", "Azurra Integração Bancária - versão " + version.InformationalVersion);
            try {
                if (args.Length == 1 && args[0] == "--sincronizar") return SyncAll();
                if (args.Length == 2 && args.Count(x => x.StartsWith("--acao=")) == 1 &&
                    args.Count(x => x.StartsWith("--banco=")) == 1) {
                    int id = int.Parse(args.Single(x => x.StartsWith("--acao=")).Substring(7), CultureInfo.InvariantCulture);
                    string banco = args.Single(x => x.StartsWith("--banco=")).Substring(8);
                    ActionDeadlineUtc = DateTime.UtcNow.AddSeconds(27);
                    if (!Db.Catalogs().Contains(banco, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException("Banco ERP_* inválido.");
                    Log.Write("Geral", "Geral", banco + " - Início ação " + id);
                    using (var c = Db.Open(banco)) ProcessAction(c, banco, id);
                    Log.Write("Geral", "Geral", banco + " - Término ação " + id);
                    return Log.Failed ? 1 : 0;
                }
                Log.Error("Geral", "Geral", "Parâmetros inválidos. Uso: --banco=ERP_NOME --acao=ID | --sincronizar.");
                return 2;
            }
            catch (Exception ex) { Log.Error("Geral", "Geral", "Falha geral: " + Log.Diagnostic(ex)); return 1; }
        }

    }
}

