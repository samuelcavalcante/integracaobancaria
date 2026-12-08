using System;
using System.Data.SqlClient;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace AzurraIntegracaoBancaria
{
    internal static partial class Program
    {
        private static void EnsureInterCertificate(SqlConnection connection, string banco, BankAccount account,
            int? actionId = null, bool force = false)
        {
            if (account.BancoNumero != "077") throw new ArgumentException("Certificado disponível somente para conta Inter.");
            using (var hold = Db.Lock(connection, "AzurraInterCertificado:" + account.Id, 30000)) {
                if (hold == null) throw new InvalidOperationException("Certificado Inter está sendo gerado por outra execução.");
                var current = Account(connection, account.Id);
                string reason = "ação 3 solicitada";
                if (force || !ExistingPfxValid(current, out reason)) {
                    Log.Write(banco, account.Id.ToString(), "PFX Inter: nova geração necessária; motivo=" + (force ? "ação 3 solicitada" : reason));
                    GenerateInterCertificate(connection, banco, actionId, current);
                    if (!force) Log.Write(banco, account.Id.ToString(), "Certificado: OK (gerado)");
                } else Log.Write(banco, account.Id.ToString(), "Certificado: OK (reutilizado)");
                account.CertificadoPFX = current.CertificadoPFX;
                account.CertificadoSenha = current.CertificadoSenha;
            }
        }

        private static bool ExistingPfxValid(BankAccount account, out string reason)
        {
            reason = "PFX ausente, inacessível ou sem senha";
            var path = account.CertificadoPFX;
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(account.CertificadoSenha) ||
                !string.Equals(Path.GetExtension(path), ".pfx", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return false;
            var stage = "abrir PFX";
            try {
                using (var pfx = new X509Certificate2(path, account.CertificadoSenha, X509KeyStorageFlags.UserKeySet)) {
                    stage = "validar chave privada e validade";
                    if (!pfx.HasPrivateKey || pfx.NotAfter <= DateTime.Now) { reason = "PFX sem chave privada ou vencido"; return false; }
                    if (!string.IsNullOrWhiteSpace(account.CertificadoCrt) && File.Exists(account.CertificadoCrt)) {
                        stage = "comparar CRT";
                        var crt = new X509CertificateParser().ReadCertificate(File.ReadAllBytes(account.CertificadoCrt));
                        using (var source = new X509Certificate2(crt.GetEncoded()))
                            if (source.Thumbprint != pfx.Thumbprint) { reason = "CRT cadastrado difere do certificado no PFX"; return false; }
                    }
                    if (!string.IsNullOrWhiteSpace(account.CertificadoKey) && File.Exists(account.CertificadoKey))
                    {
                        stage = "validar KEY";
                        ReadMatchingPrivateKey(account.CertificadoKey,
                            new X509CertificateParser().ReadCertificate(pfx.RawData));
                    }
                    reason = "válido";
                    return true;
                }
            }
            catch (Exception ex) { reason = "falha em " + stage + ": " + Log.Diagnostic(ex, account); return false; }
        }

        private static void GenerateInterCertificate(SqlConnection connection, string banco, int? actionId, BankAccount account)
        {
            if (account.BancoNumero != "077") throw new ArgumentException("Ação de certificado disponível somente para conta Inter.");
            var crtPath = account.CertificadoCrt;
            var keyPath = account.CertificadoKey;
            if (string.IsNullOrWhiteSpace(crtPath) || !Path.IsPathRooted(crtPath))
                throw new ArgumentException("ApiCertificadoCrt deve conter caminho absoluto. Conta_ID=" + account.Id);
            if (string.IsNullOrWhiteSpace(keyPath) || !Path.IsPathRooted(keyPath))
                throw new ArgumentException("ApiCertificadoKey deve conter caminho absoluto. Conta_ID=" + account.Id);
            if (!File.Exists(crtPath))
                throw new ArgumentException("CRT não encontrado ou inacessível. Conta_ID=" + account.Id + "; caminho=" + crtPath);
            if (!File.Exists(keyPath))
                throw new ArgumentException("KEY não encontrado ou inacessível. Conta_ID=" + account.Id + "; caminho=" + keyPath);

            var directory = Path.GetDirectoryName(Path.GetFullPath(crtPath));
            var previousPath = account.CertificadoPFX;
            var path = Path.Combine(directory, account.Id + "_" + Guid.NewGuid() + ".pfx");
            var passwordBytes = new byte[36];
            new SecureRandom().NextBytes(passwordBytes);
            var password = Convert.ToBase64String(passwordBytes);
            bool committed = false, commitAttempted = false;
            try {
                var validity = CreatePfxFromFiles(crtPath, keyPath, path, password);
                using (var tx = connection.BeginTransaction()) {
                    using (var cmd = Db.Cmd(connection, tx, @"UPDATE dbo.ContaBancaria
                        SET ApiCertificadoPFX=@path,ApiCertificadoSenha=@password,ApiCertificadoValidade=@validity
                        WHERE Conta_ID=@account", "@path", path, "@password", password,
                        "@validity", validity, "@account", account.Id))
                        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Conta Inter não localizada.");
                    if (actionId.HasValue)
                        using (var cmd = Db.Cmd(connection, tx, @"UPDATE dbo.Financeiro_Parcela_Boleto_Acao
                            SET Situacao='CONCLUIDA',ConcluidaEm=CONVERT(datetime,CONVERT(varchar(19),SYSDATETIME(),120),120),
                                RetornoAcao=@result WHERE Acao_ID=@id AND Situacao='PROCESSANDO'",
                            "@result", "OK | Certificado válido até " + validity.ToString("yyyy-MM-dd HH:mm:ss"), "@id", actionId.Value))
                            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Ação de certificado não localizada.");
                    commitAttempted = true;
                    tx.Commit();
                    committed = true;
                }
                account.CertificadoPFX = path;
                account.CertificadoSenha = password;
                DeletePreviousPfx(previousPath, path, crtPath, keyPath, banco, account.Id);
            }
            finally {
                // Se o COMMIT ficar inconclusivo, manter o PFX: o SQL pode já apontar para ele.
                if (!committed && !commitAttempted && File.Exists(path)) File.Delete(path);
            }
        }

        private static void DeletePreviousPfx(string previousPath, string newPath, string crtPath, string keyPath,
            string banco, int accountId)
        {
            if (string.IsNullOrWhiteSpace(previousPath)) return;
            try {
                var previous = Path.GetFullPath(previousPath);
                if (!string.Equals(Path.GetExtension(previous), ".pfx", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previous, Path.GetFullPath(newPath), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previous, Path.GetFullPath(crtPath), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previous, Path.GetFullPath(keyPath), StringComparison.OrdinalIgnoreCase)) return;
                if (File.Exists(previous)) File.Delete(previous);
            }
            catch (Exception ex) {
                // O novo PFX já foi confirmado no SQL: falha na limpeza não desfaz a renovação.
                Log.Error(banco, accountId.ToString(), "PFX anterior não pôde ser excluído: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Isolado do SQL para validar o EXE distribuído com arquivos de teste locais.
        private static DateTime CreatePfxFromFiles(string crtPath, string keyPath, string path, string password)
        {
            Org.BouncyCastle.X509.X509Certificate certificate;
            AsymmetricKeyParameter privateKey;
            try {
                certificate = new X509CertificateParser().ReadCertificate(File.ReadAllBytes(crtPath));
                if (certificate == null) throw new ArgumentException("CRT inválido.");
                privateKey = ReadMatchingPrivateKey(keyPath, certificate);
                if (certificate.NotAfter <= DateTime.UtcNow)
                    throw new ArgumentException("Certificado Inter vencido.");
            }
            catch (ArgumentException) { throw; }
            catch { throw new ArgumentException("Não foi possível ler ou validar CRT e KEY."); }

            var store = new Pkcs12StoreBuilder().Build();
                store.SetKeyEntry("inter", new AsymmetricKeyEntry(privateKey),
                    new[] { new X509CertificateEntry(certificate) });
                using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    store.Save(output, password.ToCharArray(), new SecureRandom());

                DateTime validity;
                using (var check = new X509Certificate2(path, password, X509KeyStorageFlags.UserKeySet)) {
                    using (var original = new X509Certificate2(certificate.GetEncoded())) {
                        if (!check.HasPrivateKey || check.Thumbprint != original.Thumbprint)
                            throw new ArgumentException("PFX gerado não passou na validação.");
                    }
                    validity = check.NotAfter;
                }
                validity = new DateTime(validity.Year, validity.Month, validity.Day,
                    validity.Hour, validity.Minute, validity.Second);
            return validity;
        }

        private static AsymmetricKeyParameter ReadMatchingPrivateKey(string keyPath,
            Org.BouncyCastle.X509.X509Certificate certificate)
        {
            AsymmetricKeyParameter privateKey;
            using (var reader = new StreamReader(keyPath)) {
                var parsed = new PemReader(reader).ReadObject();
                privateKey = parsed is AsymmetricCipherKeyPair pair ? pair.Private : parsed as AsymmetricKeyParameter;
            }
            if (privateKey == null || !privateKey.IsPrivate) throw new ArgumentException("KEY inválido.");
            var algorithm = certificate.GetPublicKey() is RsaKeyParameters ? "SHA256withRSA" :
                certificate.GetPublicKey() is ECPublicKeyParameters ? "SHA256withECDSA" : null;
            if (algorithm == null) throw new ArgumentException("Algoritmo do certificado não suportado.");
            var proof = new byte[32];
            new SecureRandom().NextBytes(proof);
            var signer = SignerUtilities.GetSigner(algorithm);
            signer.Init(true, privateKey);
            signer.BlockUpdate(proof, 0, proof.Length);
            var verifier = SignerUtilities.GetSigner(algorithm);
            verifier.Init(false, certificate.GetPublicKey());
            verifier.BlockUpdate(proof, 0, proof.Length);
            if (!verifier.VerifySignature(signer.GenerateSignature()))
                throw new ArgumentException("CRT não corresponde à chave privada KEY.");
            return privateKey;
        }
    }
}
