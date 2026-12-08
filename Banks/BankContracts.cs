using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AzurraIntegracaoBancaria
{
    internal interface IBankApi : IDisposable
    {
        Task TestarAutenticacao();
        Task<string> Registrar(string payload);
    }

    internal sealed class LiquidationData
    {
        internal string BoletoId;
        internal string NossoNumero;
        internal string CodigoSolicitacao;
        internal decimal? ValorPago;
        internal decimal? ValorNominal;
        internal bool LiquidacaoConfirmada;
        internal DateTime? DataPagamento;
        internal Dictionary<string, object> Original;
    }
}
