using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // Multiplayer モードの「共有メール(ユーザーメッセージ)DB」。
    //
    // 本来 NCMB の UserMessage クラス(DB)が担う手紙機能を、GuildStore と同じ
    // 「全クライアントが同一レジストリを保持し、変更を RaiseEvent で配信 + 入室時に
    //  master から一括同期」する方式で再現する。
    //   ・宛先がオフラインでも、同室の誰か(特に master)がメールを保持していれば、
    //     宛先が後で入室したときに同期で届く (store-and-forward)。
    //   ・既読(readUserList)と削除(isVisible* フラグ)もレコード更新として伝播する。
    //
    // マージ規則 (messageID 単位):
    //   ・本文/宛先/差出人は作成後不変。
    //   ・readUserList は和集合、isVisible* は AND (一度消したら消えたまま)。
    //     → last-writer-wins に依存しないので時計ずれで壊れない。
    //
    // 注意: 中央DBが無い以上、メールは各クライアントのローカル JSON
    // (social/mail_{hash}.json) に平文で保持・中継される。NCMB 時代もクライアントから
    // 全件クエリ可能だったため秘匿性は同等だが、「参加者全員のPCに残る」点は留意。
    //
    // メール操作はユーザー操作で低頻度のため、保存は変更の都度即時 (GuildStore と同様)。
    internal static class MailStore
    {
        private static readonly Dictionary<string, Dictionary<string, MailRecord>> cache =
            new Dictionary<string, Dictionary<string, MailRecord>>();

        // 肥大化防止: 双方が削除したメールは破棄し、全体を新しい順で最大件数に丸める。
        private const int MaxRecords = 1000;
        private static readonly long FutureTicksToleranceTicks = TimeSpan.FromMinutes(5).Ticks;

        private static Dictionary<string, MailRecord> CurrentMap()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, MailRecord> map;
            if (!cache.TryGetValue(key, out map))
            {
                map = Load(key);
                cache[key] = map;
            }
            return map;
        }

        // ---- ローカル操作 (パッチが使用) ----

        // 新規メールを作成して保存する。
        internal static MailRecord CreateAndStore(string srcUserID, string srcPlayerName,
            string dstUserID, string dstPlayerName, string title, string mainText)
        {
            var rec = new MailRecord
            {
                messageID = Guid.NewGuid().ToString("N"),
                sourceUserID = srcUserID ?? "",
                sourcePlayerName = srcPlayerName ?? "",
                destinationUserID = dstUserID ?? "",
                destinationPlayerName = dstPlayerName ?? "",
                title = title ?? "",
                mainText = mainText ?? "",
                readUserList = new List<string> { srcUserID ?? "" },
                isVisibleSourceUser = true,
                isVisibleDestinationUser = true,
                createdTicks = DateTime.UtcNow.Ticks,
                lastModifiedTicks = DateTime.UtcNow.Ticks
            };
            CurrentMap()[rec.messageID] = rec;
            SaveNow();
            return rec;
        }

        // 既読を付与して保存。変化が無ければ null。
        internal static MailRecord MarkRead(string messageID, string userID)
        {
            if (string.IsNullOrEmpty(messageID) || string.IsNullOrEmpty(userID)) return null;
            MailRecord rec;
            if (!CurrentMap().TryGetValue(messageID, out rec) || rec == null) return null;
            if (rec.readUserList == null) rec.readUserList = new List<string>();
            if (rec.readUserList.Contains(userID)) return null;
            rec.readUserList.Add(userID);
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            SaveNow();
            return rec;
        }

        // 片側削除 (非表示化) して保存。変化が無ければ null。
        internal static MailRecord SetInvisible(string messageID, bool isSourceUser)
        {
            if (string.IsNullOrEmpty(messageID)) return null;
            MailRecord rec;
            if (!CurrentMap().TryGetValue(messageID, out rec) || rec == null) return null;
            if (isSourceUser)
            {
                if (!rec.isVisibleSourceUser) return null;
                rec.isVisibleSourceUser = false;
            }
            else
            {
                if (!rec.isVisibleDestinationUser) return null;
                rec.isVisibleDestinationUser = false;
            }
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            SaveNow();
            return rec;
        }

        // 自分が差出人または宛先のメールを返す (元の GetUserMessage のクエリと同じ範囲。
        // 可視フラグでの絞り込みは元実装同様 UI 側に任せる)。
        internal static List<MailRecord> GetForUser(string userID)
        {
            var result = new List<MailRecord>();
            if (string.IsNullOrEmpty(userID)) return result;
            foreach (var kv in CurrentMap())
            {
                var r = kv.Value;
                if (r == null) continue;
                if (r.sourceUserID == userID || r.destinationUserID == userID) result.Add(r);
            }
            // 古い順 (UI は CreateDate で昇順ソートするが、順序を安定させておく)
            result.Sort((a, b) => a.createdTicks.CompareTo(b.createdTicks));
            return result;
        }

        internal static bool Contains(string messageID)
        {
            return !string.IsNullOrEmpty(messageID) && CurrentMap().ContainsKey(messageID);
        }

        // ---- ネットワーク同期 (MailSync が使用) ----

        // 全レコードを JSON 文字列で返す (master が入室者へ配る用)。
        internal static List<string> ExportAll()
        {
            var result = new List<string>();
            foreach (var kv in CurrentMap())
            {
                if (kv.Value != null) result.Add(JsonUtility.ToJson(kv.Value));
            }
            return result;
        }

        // 単発の変更配信を受信してマージする。変化したレコードを返す (無変化なら null)。
        // senderUid が指定された場合:
        //   ・新規レコードは「送信者 == 差出人」のときだけ受け付ける (メール捏造の防止)
        //   ・既存レコードの更新は「送信者 == 差出人 or 宛先」のときだけ受け付ける
        internal static MailRecord MergeFromNetwork(string entryJson, string senderUid)
        {
            MailRecord incoming = ParseRecord(entryJson);
            if (incoming == null) return null;

            if (senderUid != null)
            {
                bool exists = CurrentMap().ContainsKey(incoming.messageID);
                bool allowed = exists
                    ? (senderUid == incoming.sourceUserID || senderUid == incoming.destinationUserID)
                    : (senderUid == incoming.sourceUserID);
                if (!allowed)
                {
                    LogHelper.LogWarning("[MailStore] 当事者でない送信者 '" + senderUid
                        + "' からのメール配信を拒否: " + incoming.messageID);
                    return null;
                }
            }

            MailRecord rec = MergeRecord(incoming);
            if (rec != null) SaveNow();
            return rec;
        }

        // 入室時同期のチャンクを取り込む (master 経由の中継のため送信者検証はしない)。
        internal static int ImportEntries(IEnumerable<string> entryJsons)
        {
            int changed = 0;
            if (entryJsons == null) return 0;
            foreach (string ej in entryJsons)
            {
                if (MergeRecord(ParseRecord(ej)) != null) changed++;
            }
            if (changed > 0) SaveNow();
            return changed;
        }

        private static MailRecord ParseRecord(string entryJson)
        {
            if (string.IsNullOrEmpty(entryJson)) return null;
            MailRecord incoming;
            try { incoming = JsonUtility.FromJson<MailRecord>(entryJson); }
            catch { return null; }
            if (incoming == null || string.IsNullOrEmpty(incoming.messageID)) return null;
            if (incoming.readUserList == null) incoming.readUserList = new List<string>();
            return incoming;
        }

        // messageID 単位のマージ。本文は不変、readUserList は和集合、isVisible* は AND。
        // 変化があれば手元の最新レコードを返す。
        private static MailRecord MergeRecord(MailRecord incoming)
        {
            if (incoming == null) return null;

            long now = DateTime.UtcNow.Ticks;
            if (incoming.createdTicks > now + FutureTicksToleranceTicks) incoming.createdTicks = now;
            if (incoming.lastModifiedTicks > now + FutureTicksToleranceTicks) incoming.lastModifiedTicks = now;

            var map = CurrentMap();
            MailRecord existing;
            if (!map.TryGetValue(incoming.messageID, out existing) || existing == null)
            {
                map[incoming.messageID] = incoming;
                return incoming;
            }

            bool changed = false;
            foreach (var uid in incoming.readUserList)
            {
                if (string.IsNullOrEmpty(uid)) continue;
                if (existing.readUserList == null) existing.readUserList = new List<string>();
                if (!existing.readUserList.Contains(uid))
                {
                    existing.readUserList.Add(uid);
                    changed = true;
                }
            }
            if (existing.isVisibleSourceUser && !incoming.isVisibleSourceUser)
            {
                existing.isVisibleSourceUser = false;
                changed = true;
            }
            if (existing.isVisibleDestinationUser && !incoming.isVisibleDestinationUser)
            {
                existing.isVisibleDestinationUser = false;
                changed = true;
            }
            if (changed && incoming.lastModifiedTicks > existing.lastModifiedTicks)
            {
                existing.lastModifiedTicks = incoming.lastModifiedTicks;
            }
            return changed ? existing : null;
        }

        // ---- 永続化 ----

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "mail_" + key + ".json");
        }

        private static Dictionary<string, MailRecord> Load(string key)
        {
            var map = new Dictionary<string, MailRecord>();
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path)) return map;
                string json = File.ReadAllText(path, Encoding.UTF8);
                var file = JsonUtility.FromJson<MailFile>(json);
                if (file != null && file.entries != null)
                {
                    foreach (string ej in file.entries)
                    {
                        if (string.IsNullOrEmpty(ej)) continue;
                        try
                        {
                            var r = JsonUtility.FromJson<MailRecord>(ej);
                            if (r == null || string.IsNullOrEmpty(r.messageID)) continue;
                            if (r.readUserList == null) r.readUserList = new List<string>();
                            map[r.messageID] = r;
                        }
                        catch { /* 破損エントリはスキップ */ }
                    }
                }
                PruneNoSave(map);
                LogHelper.LogInfo("[MailStore] loaded " + key + " (" + map.Count + " mails)");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailStore] Load failed for " + key + ": " + ex.Message);
                StoreFileUtil.BackupCorruptFile(path, "[MailStore]");
            }
            return map;
        }

        // 双方が削除したメールを破棄し、全体を作成日時の新しい順で MaxRecords に丸める。
        private static void PruneNoSave(Dictionary<string, MailRecord> map)
        {
            var removeKeys = new List<string>();
            foreach (var kv in map)
            {
                var r = kv.Value;
                if (r == null || (!r.isVisibleSourceUser && !r.isVisibleDestinationUser))
                    removeKeys.Add(kv.Key);
            }
            foreach (var k in removeKeys) map.Remove(k);

            if (map.Count > MaxRecords)
            {
                var all = new List<MailRecord>(map.Values);
                all.Sort((a, b) => b.createdTicks.CompareTo(a.createdTicks));
                for (int i = MaxRecords; i < all.Count; i++) map.Remove(all[i].messageID);
            }
        }

        private static void SaveNow()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, MailRecord> map;
            if (!cache.TryGetValue(key, out map)) return;
            string path = GetFilePath(key);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var file = new MailFile();
                foreach (var kv in map)
                {
                    if (kv.Value != null) file.entries.Add(JsonUtility.ToJson(kv.Value));
                }
                File.WriteAllText(path, JsonUtility.ToJson(file, true), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailStore] Save failed for " + key + ": " + ex.Message);
            }
        }
    }

    [Serializable]
    internal class MailRecord
    {
        public string messageID = "";
        public string sourceUserID = "";
        public string sourcePlayerName = "";
        public string destinationUserID = "";
        public string destinationPlayerName = "";
        public string title = "";
        public string mainText = "";
        public List<string> readUserList = new List<string>();
        public bool isVisibleSourceUser = true;
        public bool isVisibleDestinationUser = true;
        public long createdTicks = 0;
        public long lastModifiedTicks = 0;
    }

    [Serializable]
    internal class MailFile
    {
        public List<string> entries = new List<string>();
    }
}
