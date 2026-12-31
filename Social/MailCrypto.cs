using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 手紙の暗号化 (設計書 3.4)
    //
    // 各プレイヤーが RSA-2048 鍵ペアを持つ。秘密鍵は自分の PC のみ
    // (social/mailkey_{ns}.xml)、公開鍵は pubkey コレクションで配る。
    // 本文は AES-256 (Rijndael 128bit ブロック) で暗号化し、その鍵を宛先と差出人の公開鍵でそれぞれ包む。
    // 中継者の PC には解読できないデータしか残らない。
    //
    // 鍵生成 (Mono では数秒かかり得る) と復号は BgWorker で行う。暗号化 (公開鍵側) は軽いので呼び出し元で行う。
    // ==========================================
    internal static class MailCrypto
    {
        private static string loadedNs;
        private static string privateXml;   // 秘密鍵 (自分の PC のみ)
        private static string publicXml;
        private static long keyCreatedMs;
        private static bool generating;

        // 復号済みの件名・本文 (メモリのみ。ディスクには書かない)
        private static readonly Dictionary<string, string[]> plainCache = new Dictionary<string, string[]>();
        private static readonly HashSet<string> decrypting = new HashSet<string>();

        internal static event Action KeyReady;
        internal static event Action<string> Decrypted; // messageID

        internal static bool HasKey { get { EnsureLoaded(); return privateXml != null; } }
        internal static string PublicKeyXml { get { EnsureLoaded(); return publicXml; } }
        internal static long KeyCreatedMs { get { EnsureLoaded(); return keyCreatedMs; } }

        private static string KeyPath(string ns)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "mailkey_" + ns + ".xml");
        }

        // 鍵ファイルを読む。無ければ別スレッドで生成を始める
        internal static void EnsureLoaded()
        {
            string ns = SocialStore.GetCurrentNamespaceKey();
            if (loadedNs == ns) return;
            loadedNs = ns;
            privateXml = null; publicXml = null; keyCreatedMs = 0;
            plainCache.Clear();
            string path = KeyPath(ns);
            try
            {
                if (File.Exists(path))
                {
                    string xml = File.ReadAllText(path, Encoding.UTF8);
                    using (var rsa = new RSACryptoServiceProvider())
                    {
                        rsa.FromXmlString(xml);
                        publicXml = rsa.ToXmlString(false);
                    }
                    privateXml = xml;
                    keyCreatedMs = Clock.FromUtcTicks(File.GetCreationTimeUtc(path).Ticks);
                    return;
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailCrypto] 鍵の読み込みに失敗: " + ex.Message);
                StoreFileUtil.BackupCorruptFile(path, "[MailCrypto]");
            }
            Generate(ns, path);
        }

        private static void Generate(string ns, string path)
        {
            if (generating) return;
            generating = true;
            LogHelper.LogInfo("[MailCrypto] 手紙用の鍵ペアを生成します (初回のみ)");
            BgWorker.Post(() =>
            {
                string priv = null, pub = null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using (var rsa = new RSACryptoServiceProvider(2048))
                    {
                        rsa.PersistKeyInCsp = false;
                        priv = rsa.ToXmlString(true);
                        pub = rsa.ToXmlString(false);
                    }
                    string dir = Path.GetDirectoryName(path);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, priv, new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    LogHelper.LogError("[MailCrypto] 鍵の生成に失敗: " + ex);
                }
                long ms = sw.ElapsedMilliseconds;
                MainPump.Post(() =>
                {
                    generating = false;
                    if (priv == null || loadedNs != ns) return;
                    privateXml = priv;
                    publicXml = pub;
                    keyCreatedMs = Clock.NowMs();
                    LogHelper.LogInfo("[MailCrypto] 鍵ペアを生成しました (" + ms + "ms)。鍵ファイル: " + path);
                    if (KeyReady != null) KeyReady();
                });
            });
        }

        // ---- 暗号化 (送信時。公開鍵側なので軽い) ----

        internal static MailData Encrypt(string title, string body, string dstPublicXml, string srcPublicXml)
        {
            byte[] plain = Encoding.UTF8.GetBytes((title ?? "").Replace(Fields.FS.ToString(), "") + Fields.FS + (body ?? ""));
            using (var aes = new RijndaelManaged { KeySize = 256, BlockSize = 128, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            {
                aes.GenerateKey();
                aes.GenerateIV();
                byte[] cipher;
                using (var enc = aes.CreateEncryptor()) cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                return new MailData
                {
                    keyForDst = WrapKey(aes.Key, dstPublicXml),
                    keyForSrc = WrapKey(aes.Key, srcPublicXml),
                    iv = Convert.ToBase64String(aes.IV),
                    cipher = Convert.ToBase64String(cipher),
                };
            }
        }

        private static string WrapKey(byte[] key, string publicXml)
        {
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(publicXml);
                return Convert.ToBase64String(rsa.Encrypt(key, true));
            }
        }

        // ---- 復号 (受信側。秘密鍵の処理は重いので別スレッド) ----

        // 復号済みなら [件名, 本文] を返す。未復号なら null を返し、裏で復号を始める
        internal static string[] TryGetPlain(string messageId, MailData d, bool iAmSender)
        {
            string[] p;
            if (plainCache.TryGetValue(messageId, out p)) return p;
            StartDecrypt(messageId, d, iAmSender);
            return null;
        }

        internal static void StartDecrypt(string messageId, MailData d, bool iAmSender)
        {
            if (d == null || plainCache.ContainsKey(messageId) || decrypting.Contains(messageId)) return;
            EnsureLoaded();
            string priv = privateXml;
            if (priv == null) return; // 鍵の準備ができたら KeyReady で受信箱を作り直す
            decrypting.Add(messageId);
            string wrapped = iAmSender ? d.keyForSrc : d.keyForDst;
            string iv = d.iv, cipher = d.cipher;
            BgWorker.Post(() =>
            {
                string[] result;
                try
                {
                    byte[] key;
                    using (var rsa = new RSACryptoServiceProvider())
                    {
                        rsa.PersistKeyInCsp = false;
                        rsa.FromXmlString(priv);
                        key = rsa.Decrypt(Convert.FromBase64String(wrapped), true);
                    }
                    byte[] plain;
                    using (var aes = new RijndaelManaged { KeySize = 256, BlockSize = 128, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
                    using (var dec = aes.CreateDecryptor(key, Convert.FromBase64String(iv)))
                    {
                        byte[] c = Convert.FromBase64String(cipher);
                        plain = dec.TransformFinalBlock(c, 0, c.Length);
                    }
                    string s = Encoding.UTF8.GetString(plain);
                    int i = s.IndexOf(Fields.FS);
                    result = i < 0 ? new[] { "", s } : new[] { s.Substring(0, i), s.Substring(i + 1) };
                }
                catch (Exception ex)
                {
                    LogHelper.LogWarning("[MailCrypto] 復号できない手紙 " + messageId + ": " + ex.Message);
                    result = new[] { "(読めない手紙)", "この手紙は復号できませんでした。鍵ファイルが変わった可能性があります。" };
                }
                MainPump.Post(() =>
                {
                    decrypting.Remove(messageId);
                    plainCache[messageId] = result;
                    if (Decrypted != null) Decrypted(messageId);
                });
            });
        }
    }
}
