using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace BakuonPrivateServerMod
{
    // PrivateServer 接続時のソーシャルデータ（マイカード編集内容・フォロー・ブロック）を
    // サーバー固有の JSON ファイルへ永続化する。
    //
    // ストレージ位置:
    //   Application.persistentDataPath/BakuonPrivateServerMod/social/server_{hash}.json
    //
    // 名前空間キー: SHA1(AppId + "|" + Region) の上位 12hex
    //   → サーバー (= Photon AppId+Region の組合せ) ごとにデータが分離されるので、
    //      別サーバーへ切り替えると別のフレンドリスト/マイカードがロードされる。
    //
    // データはプロセス内でキャッシュし、SaveCurrent() を呼ぶたびにディスクへ書き戻す。
    internal static class SocialStore
    {
        private static readonly Dictionary<string, SocialData> cache =
            new Dictionary<string, SocialData>();

        // 現在の接続先に対応する SocialData を返す。未ロードなら読み込む。
        internal static SocialData Current
        {
            get
            {
                string key = GetCurrentNamespaceKey();
                SocialData data;
                if (!cache.TryGetValue(key, out data))
                {
                    data = Load(key);
                    cache[key] = data;
                }
                return data;
            }
        }

        // 現在の接続先データをディスクへ書き出す。
        internal static void SaveCurrent()
        {
            string key = GetCurrentNamespaceKey();
            SocialData data;
            if (!cache.TryGetValue(key, out data)) return;
            Save(key, data);
        }

        // AppId + Region から 12 文字のキーを生成。
        // どちらも未設定でも一貫した値を返すようフォールバックを入れる。
        private static string GetCurrentNamespaceKey()
        {
            string app = PrivateServerPlugin.ConfigAppId != null
                ? (PrivateServerPlugin.ConfigAppId.Value ?? "")
                : "";
            string region = PrivateServerPlugin.ConfigRegion != null
                ? (PrivateServerPlugin.ConfigRegion.Value ?? "")
                : "";
            if (string.IsNullOrEmpty(region)) region = "jp";

            string raw = app + "|" + region;
            using (var sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "BakuonPrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "server_" + key + ".json");
        }

        private static SocialData Load(string key)
        {
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path))
                {
                    LogHelper.LogInfo("[SocialStore] new namespace " + key + " (file not found)");
                    return new SocialData();
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                var data = JsonUtility.FromJson<SocialData>(json);
                if (data == null) data = new SocialData();
                if (data.followList == null) data.followList = new List<string>();
                if (data.blockList == null) data.blockList = new List<string>();
                if (data.myCard == null) data.myCard = new MyCardData();
                LogHelper.LogInfo("[SocialStore] loaded " + key
                    + " (follow=" + data.followList.Count
                    + ", block=" + data.blockList.Count + ")");
                return data;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SocialStore] Load failed for " + key + ": " + ex.Message);
                return new SocialData();
            }
        }

        private static void Save(string key, SocialData data)
        {
            string path = GetFilePath(key);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string json = JsonUtility.ToJson(data, true);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SocialStore] Save failed for " + key + ": " + ex.Message);
            }
        }
    }

    // JsonUtility 用なので [Serializable] + public フィールド構成にする。
    [Serializable]
    internal class SocialData
    {
        public MyCardData myCard = new MyCardData();
        public List<string> followList = new List<string>();
        public List<string> blockList = new List<string>();
    }

    [Serializable]
    internal class MyCardData
    {
        public string subPlayerName = "";
        public string comment = "";
        public string tapWord = "";
        public string tapEmotionID = "0";
        public int goodCount = 0;
        // アバター系は GameManager.primaryUnitData をデフォルト値として使うため、空文字なら未編集扱い。
        public string avaterUnitID = "";
        public List<string> avaterEquipAccessoryList = new List<string>();
    }
}
