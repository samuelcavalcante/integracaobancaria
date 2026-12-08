# Integração bancária Sicredi e Inter

Um EXE oculto .NET Framework 4.8 registra boletos e sincroniza recebimentos nos bancos `ERP_*` do SQL Server. O VBA cria ações; o EXE lê as configurações da `ContaBancaria` e grava o resultado na própria ação. A baixa usa `Financeiro_Parcela`, `Financeiro_Parcela_Boleto` e, quando presente, `Financeiro_Parcela_CNAB`. O PDF continua no ERP. O projeto tem um único EXE. Os arquivos estão organizados em `Execution` (entrada e sincronização), `Operations` (ações, registro, baixa, certificado e pendências), `Data` (cadastro, SQL e log) e `Banks` (interface e APIs específicas).

## SQL

Se o banco ainda não recebeu esta integração, aplique `sql/instalacao.sql` uma vez em cada `ERP_*` usado. Se uma versão anterior já foi aplicada, use `sql/migracao_arquitetura.sql` em vez de repetir a instalação. Para trocar apenas a tabela de ocorrências antiga, faça backup, exclua-a manualmente e aplique `sql/criar_ocorrencias_api.sql`; esse script não migra registros. Depois, para recuperar os títulos históricos apagados com a tabela, confirme `ApiDataInicialSincronizacao` no início do período desejado e zere `ApiUltimaSincronizacaoSucesso` apenas da conta afetada antes de executar `--sincronizar`. A migração antiga de DPAPI exige informar novamente o caminho e a senha do PFX pelo VBA. Nenhum script foi executado em banco real neste workspace.

`ContaBancaria` ganha apenas os campos API compartilhados:

| Campo | Tipo | Uso |
| --- | --- | --- |
| `ApiHabilitada` | `bit NOT NULL DEFAULT (0)` | Autoriza registro e sincronização; o teste de conexão pode ser executado com valor 0 |
| `ApiCodigoAcesso` | `varchar(500) NULL` | Código de Acesso do Sicredi |
| `ApiClientId` | `varchar(100) NULL` | Client ID do Inter |
| `ApiClientSecret` | `varchar(200) NULL` | Client Secret do Inter |
| `ApiCertificadoCrt` | `varchar(500) NULL` | Caminho do CRT Inter, informado pelo VBA |
| `ApiCertificadoKey` | `varchar(500) NULL` | Caminho do KEY Inter, informado pelo VBA |
| `ApiCertificadoPFX` | `varchar(500) NULL` | Caminho do PFX gerado pelo EXE; somente leitura no VBA |
| `ApiCertificadoSenha` | `varchar(200) NULL` | Senha aleatória do PFX gerada pelo EXE; somente leitura no VBA |
| `ApiCertificadoValidade` | `datetime NULL` | Vencimento do certificado, preenchido pelo EXE sem milissegundos |
| `ApiDataInicialSincronizacao` | `datetime NULL` | Data inicial opcional de consulta |
| `ApiUltimaSincronizacaoSucesso` | `datetime NULL` | Atualizada pelo EXE após a conta sincronizar |

O EXE identifica Sicredi por `Banco.Banco_Numero=748` e Inter por `077`. No Sicredi, usa `Conta_NumConta` (sem o dígito, cadastrado separadamente) como Código do Beneficiário e `Conta_NumAgencia` como Cooperativa. Reaproveita também `Conta_Posto` e `CNAB_DataCredito` conforme o banco. O VBA grava as credenciais na conta e deve restringir o acesso ao Client Secret e à senha do PFX. O EXE lê o PFX diretamente do caminho informado, como a integração NF-e faz com o A1. Não há importação no repositório Windows nem proteção vinculada a uma máquina. O teste de conexão do Inter grava a validade real em `ApiCertificadoValidade` e a mostra em `RetornoAcao`. O SQL guarda as credenciais da conta em texto; proteger acesso por permissões SQL e de arquivo. O App.config guarda a API key geral do Sicredi e as credenciais SQL no formato existente; Base64 não protege contra leitura.

`Financeiro_Parcela_Boleto` ganha `ApiIdentificador varchar(50) NULL`, que guarda o `codigoSolicitacao` da Cobrança V3 do Inter ou o marcador de envio inconclusivo. `Financeiro_Parcela_Boleto_OcorrenciaApi` guarda apenas liquidações não baixadas, para reprocessamento; as concluídas não geram histórico nessa tabela. O identificador UUID do Inter é a chave estável quando presente; para os demais retornos permanece o hash do conteúdo. A tabela de ações é processada apenas quando o VBA chama `--acao`; o agendador não a executa.

## Ações para o VBA

`Financeiro_Parcela_Boleto_Acao` tem `Acao_ID int IDENTITY`, `TipoAcao int`, `Boleto_ID int NULL`, `Conta_ID int NULL`, `Situacao varchar(20)`, `Tentativas int`, `CriadaEm datetime`, `IniciadaEm datetime NULL`, `ConcluidaEm datetime NULL`, `ProximaTentativaEm datetime NULL` e `RetornoAcao nvarchar(2000) NULL`. O VBA insere a linha; o banco define `Situacao='PENDENTE'`, `Tentativas=0` e `CriadaEm` por padrão.

| `TipoAcao` | Operação | O VBA informa | Resultado |
| --- | --- | --- | --- |
| `1` | Registrar boleto | `Boleto_ID`; `Conta_ID` pode ficar nulo | `CONCLUIDA` somente após dados definitivos do boleto; `RetornoAcao='OK'` |
| `2` | Testar conexão | `Conta_ID`; `Boleto_ID` nulo | `CONCLUIDA` e `RetornoAcao='OK'` ou `OK | Validade certificado: ...` |
| `3` | Preparar PFX Inter | `Conta_ID`; `Boleto_ID` nulo | Lê CRT/KEY da `ContaBancaria`; em `CONCLUIDA`, atualiza PFX, senha e validade da conta |

Ao iniciar, o EXE marca a ação como `PROCESSANDO`. O resultado fica em `CONCLUIDA`, `INCONCLUSIVA` (banco ainda processando, comunicação incerta ou tempo esgotado) ou `CORRIGIR` (erro a corrigir), com motivo em `RetornoAcao`. O VBA decide quando chamar novamente o mesmo `Acao_ID`; `--sincronizar` não executa ações. Se a ação já estiver `PROCESSANDO` ou `CONCLUIDA`, uma nova chamada encerra sem envio ao banco. O bloqueio SQL impede duas execuções simultâneas da mesma ação. A fila usa `Tentativas` para acompanhamento. `TipoAcao` não tem CHECK limitado aos tipos atuais. Para registrar, o índice único impede duas ações do tipo 1 para o mesmo `Boleto_ID`. O registro por API é bloqueado quando o boleto já possui `RemessaData` ou `RecebidoData` do fluxo CNAB.

Exemplos de inserção pelo VBA/SQL, depois de salvar boleto e conta:

```sql
INSERT INTO dbo.Financeiro_Parcela_Boleto_Acao (TipoAcao, Boleto_ID)
OUTPUT inserted.Acao_ID VALUES (1, @Boleto_ID);
INSERT INTO dbo.Financeiro_Parcela_Boleto_Acao (TipoAcao, Conta_ID)
OUTPUT inserted.Acao_ID VALUES (2, @Conta_ID);
SELECT Acao_ID, Situacao, Tentativas, CriadaEm, ConcluidaEm, RetornoAcao
FROM dbo.Financeiro_Parcela_Boleto_Acao WHERE Acao_ID=@Acao_ID;
```

Para a ação 3, o VBA salva os caminhos absolutos e acessíveis ao EXE em `ContaBancaria.ApiCertificadoCrt` e `ApiCertificadoKey`. Depois cria a ação apenas com `Conta_ID`:

```sql
INSERT INTO dbo.Financeiro_Parcela_Boleto_Acao (TipoAcao, Conta_ID)
OUTPUT inserted.Acao_ID
VALUES (3, @Conta_ID);
```

Chame o EXE com `--banco=ERP_CLIENTE --acao=<Acao_ID>` e consulte `Situacao` e `RetornoAcao`. A ação 3 funciona com `ApiHabilitada=0` e não usa Client ID/Secret nem chama o banco. `CORRIGIR` indica CRT/KEY inválido, incompatível, cadastro incorreto ou rejeição da API; `INCONCLUSIVA` indica resultado ainda não confirmado. Nenhum JSON é enviado na ação.

## Execução

Há somente duas formas de execução:

```text
AzurraIntegracaoBancaria.exe --banco=ERP_CLIENTE --acao=123
AzurraIntegracaoBancaria.exe --sincronizar
```

`--acao` processa a ação indicada, com orçamento de 27 segundos para a operação e 3 segundos reservados para gravar o resultado; retorna sem trabalho se já estiver `PROCESSANDO` ou `CONCLUIDA`. O teste pode ocorrer antes de `ApiHabilitada=1`. `--sincronizar` percorre os bancos `ERP_*` online visíveis ao login SQL e contas habilitadas somente para consultar pagamentos e aplicar baixas; não registra boletos nem executa ações. Uma falha em um banco ou conta é registrada e a varredura segue para os demais. O log informa quantos bancos foram encontrados e visitados. Agende `--sincronizar` a cada 15 minutos. Na primeira execução sem `ApiDataInicialSincronizacao`, a consulta cobre ontem e hoje; depois, volta um dia a partir da última sincronização bem-sucedida, respeitando a data inicial. O marco só avança depois que os itens tiverem sido baixados ou persistidos como pendência. Há um único TXT diário em `Log/IntegracaoBancaria/yyyyMMdd.txt`, sem subpastas. Cada linha contém data/hora, identificador da execução, banco de dados, conta e mensagem; erros incluem `ERRO` para facilitar a busca. Falha no TXT resulta em código de saída 1 sem desfazer registro/baixa já concluídos. O EXE não abre janela.

No Inter V3, o registro retorna primeiro um UUID. O EXE guarda `ApiIdentificador` e consulta repetidamente a cobrança, com intervalo de 2 segundos, até obter nosso número, linha digitável e código de barras ou esgotar o orçamento da ação. Nesse caso, grava `INCONCLUSIVA` e termina; o VBA decide quando chamar novamente o mesmo `Acao_ID`. Antes de um POST, marca `ENVIO_INCONCLUSIVO`; se a resposta se perder, pesquisa por `seuNumero=Boleto_ID` e não repete o POST sem confirmação. O Sicredi também marca o envio antes do POST e, se a resposta se perder, consulta o título antes de qualquer novo envio. A consulta de recebimentos é paginada e usa a data de pagamento. Para liquidação integral confirmada por Sicredi ou Inter, a rotina compartilhada confere o valor nominal retornado com `Titulo_Valor`: valor recebido acima do nominal vira juros; abaixo vira desconto; igual zera ambos. `Parcela_ValorPago` recebe o valor efetivamente liquidado. Pagamento parcial ou sem confirmação fica pendente; o Inter continua sem baixa automática para recebimento via Pix. A rotina compartilhada só baixa se `Parcela_DataPagamento` e `ConciliacaoBancaria_Data` estiverem nulos; atualiza também `Parcela_DataAlteracao` sem milissegundos e `Parcela_AlteradoPor='INTEGRACAO_API'`. Respostas reais devem validar os nomes exatos dos campos antes de ativar a conta.

## Certificado e configuração

O usuário informa Client ID, Client Secret e seleciona `.crt` e `.key` no VBA, que grava seus caminhos em `ApiCertificadoCrt` e `ApiCertificadoKey`. Antes de registrar boleto, testar a conexão ou consultar pagamentos do Inter, o EXE valida o PFX existente. Se estiver ausente, inválido, vencido ou desatualizado em relação ao CRT/KEY, gera automaticamente outro com a mesma rotina BouncyCastle da ação 3, valida a chave privada e atualiza `ContaBancaria.ApiCertificadoPFX`, `ApiCertificadoSenha` e `ApiCertificadoValidade` antes de continuar a operação. A ação 3 continua disponível para forçar a renovação, mas não é obrigatória. Não solicita senha nem abre janela. Na renovação, o PFX anterior permanece até a validação do novo e a confirmação no SQL; depois o EXE exclui somente o PFX anterior. Se a geração falhar, os dados e o arquivo anteriores permanecem.

O PFX é criado **na mesma pasta do CRT** informado em `ApiCertificadoCrt`, com nome `<Conta_ID>_<GUID>.pfx`, usando `Guid.NewGuid()` no nome. O EXE não cria diretórios próprios nem usa configuração de pasta no `App.config`. As execuções imediata e agendada precisam acessar essa pasta; a ação 3 também precisa de permissão para criar o PFX. O VBA administra o diretório e suas permissões. CRT e KEY não são excluídos nem registrados em logs. Não há necessidade de OpenSSL, PowerShell, importação no Windows ou conversão manual.

Abra `AzurraIntegracaoBancaria.sln` no Visual Studio ou compile com `dotnet build AzurraIntegracaoBancaria.sln -c Release`. O EXE e seu `.exe.config` ficam em `bin/Release/net48`. Configure `sqlServidor`, `sqlUserID` e `sqlPassword` no `.exe.config`, conforme o padrão da NF-e. A `sicrediProducaoApiKey` é compartilhada no pacote; credenciais de beneficiários ficam no SQL. As URLs de produção de Sicredi e Inter já estão no config.

O Release incorpora BouncyCastle ao próprio EXE com Costura.Fody. Distribua apenas `AzurraIntegracaoBancaria.exe` e `AzurraIntegracaoBancaria.exe.config`; não copie DLLs do NuGet. A compilação Release foi conferida com esses dois arquivos, e um teste local isolado gerou PFX e concluiu handshake mTLS em loopback sem DLL adjacente. No .NET Framework 4.8, o cliente Inter abre o PFX com `UserKeySet` para uso pelo Schannel, sem `PersistKeySet`, DPAPI ou importação manual no repositório Windows. O PFX permanece portátil; a identidade que executa o agendador precisa conseguir ler o arquivo e carregar sua chave.

A versão do EXE é editada manualmente na propriedade `Version` de `AzurraIntegracaoBancaria.csproj` pelo Visual Studio. `AssemblyVersion`, `FileVersion` e `InformationalVersion` derivam dela. A versão atual é `4.0.15` e aparece nas propriedades do arquivo no Windows e na primeira linha de cada execução no log TXT.

Não houve conexão real a SQL Server nem chamadas autenticadas aos bancos neste workspace. Primeiro instale o SQL, configure uma conta com `ApiHabilitada=0`, execute uma ação de teste, confira o resultado, e só então habilite a conta. Valide com retornos reais os nomes dos campos de valor, juros, data e origem do recebimento de ambos os bancos. Depois teste registro simples, resposta inconclusiva, duas execuções concorrentes, parcela já paga, parcela conciliada, diferença financeira e falha de comunicação. Não habilite baixa automática para formatos ainda não confirmados.

## Referências

- [Cobrança V3 do Inter](https://developers.inter.co/changelog/18/05/2026)
- [Portal do desenvolvedor Inter](https://developers.inter.co/)
- [Documentação de cobrança Sicredi](https://developers.sicredi.com.br/public/docs/refer%C3%AAncia-de-cadastro)
