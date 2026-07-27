using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // Multiplayer モードの「共有ギルドDB」。
    //
    // ギルドはプレイヤー間で共有される可変オブジェクト (定義 + メンバーリスト) であり、
    // カード (各人が自分の分を CustomProperties で配信) とは異なる。そこで:
    //   ・GuildStore がサーバー固有 JSON `social/known_guilds_{hash}.json` に全ギルドを永続化
    //   ・GuildSync が変更を RaiseEvent で全クライアントへ配信 + 入室時に master から一括同期
    //
    // 競合解決は lastModifiedTicks による last-writer-wins。削除は tombstone(deleted=true)で伝播。
    // メンバーリストはレコード単位で新しい方を採用するため、同時加入が稀に取りこぼされ得るが、
    // 受信側で「自分の所属ギルドなら自分をメンバーに含める」自己修復を行い実害を抑える。
    //
    // ギルド操作はユーザー操作 (作成/加入/脱退/編集) で頻度が低いため、保存は変更の都度即時。
    // (カード観測のような高頻度イベントではないのでデバウンス不要)
    internal static class GuildStore
    {
        private static readonly Dictionary<string, Dictionary<string, GuildRecord>> cache =
            new Dictionary<string, Dictionary<string, GuildRecord>>();

        private static Dictionary<string, GuildRecord> CurrentMap()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, GuildRecord> map;
            if (!cache.TryGetValue(key, out map))
            {
                map = Load(key);
                cache[key] = map;
            }
            return map;
        }

        // 非削除のギルドを名前で取得。無ければ null。
        internal static GuildRecord Get(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            GuildRecord rec;
            if (CurrentMap().TryGetValue(name, out rec) && rec != null && !rec.deleted) return rec;
            return null;
        }

        // ローカル変更を取り込む。ticks を更新し deleted を解除して保存。
        internal static GuildRecord UpsertFromInfo(GuildInformation info)
        {
            var rec = FromInfo(info);
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            rec.deleted = false;
            CurrentMap()[rec.guildName] = rec;
            SaveNow();
            return rec;
        }

        // ギルド削除 (tombstone)。
        internal static GuildRecord Tombstone(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var map = CurrentMap();
            GuildRecord rec;
            if (!map.TryGetValue(name, out rec) || rec == null)
                rec = new GuildRecord { guildName = name };
            rec.deleted = true;
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            map[name] = rec;
            SaveNow();
            return rec;
        }

        // 条件に合う非削除ギルドの名前リスト。元の SearchGuild と同じ比較
        // (MemberCount は min より大きく max 未満)。policy/approval は空なら無条件。
        internal static List<string> Search(string policy, string approval, int memberCountMin, int memberCountMax)
        {
            var result = new List<string>();
            foreach (var kv in CurrentMap())
            {
                var r = kv.Value;
                if (r == null || r.deleted || string.IsNullOrEmpty(r.guildName)) continue;
                if (!string.IsNullOrEmpty(policy) && r.guildPolicy != policy) continue;
                if (!string.IsNullOrEmpty(approval) && r.guildApproval != approval) continue;
                if (!(r.guildMemberCount > memberCountMin && r.guildMemberCount < memberCountMax)) continue;
                result.Add(r.guildName);
            }
            return result;
        }

        // ---- ネットワーク同期 (GuildSync が使用) ----

        // 削除分も含めた全レコードを JSON 文字列で返す (tombstone も配って削除を伝播)。
        internal static List<string> ExportAll()
        {
            var result = new List<string>();
            foreach (var kv in CurrentMap())
            {
                if (kv.Value != null) result.Add(JsonUtility.ToJson(kv.Value));
            }
            return result;
        }

        // 受信レコードを ticks で新しい方を採用してマージ。変化したレコードを返す。
        internal static List<GuildRecord> ImportEntries(IEnumerable<string> entryJsons)
        {
            var changed = new List<GuildRecord>();
            if (entryJsons == null) return changed;
            foreach (string ej in entryJsons)
            {
                GuildRecord rec = MergeRecord(ParseRecord(ej));
                if (rec != null) changed.Add(rec);
            }
            if (changed.Count > 0) SaveNow();
            return changed;
        }

        // 1 レコードをマージ (保存あり)。変化したら返す。
        // senderUid が指定された場合、送信者がそのギルドの関係者かを検証してから取り込む
        // (無関係なクライアントによるギルド乗っ取り/改変の防止)。null なら検証しない。
        internal static GuildRecord MergeJson(string entryJson, string senderUid)
        {
            GuildRecord incoming = ParseRecord(entryJson);
            if (incoming == null) return null;
            if (senderUid != null && !IsSenderAssociated(incoming, senderUid))
            {
                LogHelper.LogWarning("[GuildStore] 関係者でない送信者 '" + senderUid
                    + "' からのギルド更新を拒否: " + incoming.guildName);
                return null;
            }
            GuildRecord rec = MergeRecord(incoming);
            if (rec != null) SaveNow();
            return rec;
        }

        private static GuildRecord ParseRecord(string entryJson)
        {
            if (string.IsNullOrEmpty(entryJson)) return null;
            GuildRecord incoming;
            try { incoming = JsonUtility.FromJson<GuildRecord>(entryJson); }
            catch { return null; }
            if (incoming == null || string.IsNullOrEmpty(incoming.guildName)) return null;
            if (incoming.guildMemberUserIDList == null) incoming.guildMemberUserIDList = new List<string>();
            return incoming;
        }

        private static GuildRecord MergeRecord(GuildRecord incoming)
        {
            if (incoming == null) return null;

            // 未来の ticks は受信時刻へクランプする。時計が大きくずれた/悪意ある
            // クライアントの「未来打刻」が last-writer-wins を永久に支配するのを防ぐ
            // (クランプ後も通常の更新で上書き可能になる)。
            long maxAllowed = DateTime.UtcNow.Ticks + FutureTicksToleranceTicks;
            if (incoming.lastModifiedTicks > maxAllowed)
            {
                LogHelper.LogWarning("[GuildStore] 未来の ticks を受信時刻へクランプ: " + incoming.guildName);
                incoming.lastModifiedTicks = DateTime.UtcNow.Ticks;
            }

            var map = CurrentMap();
            GuildRecord existing;
            if (map.TryGetValue(incoming.guildName, out existing)
                && existing != null && existing.lastModifiedTicks >= incoming.lastModifiedTicks)
            {
                return null; // 手元の方が新しい/同じ
            }
            map[incoming.guildName] = incoming;
            return incoming;
        }

        // 許容する時計ずれ (5分)。これを超える未来打刻はクランプ対象。
        private static readonly long FutureTicksToleranceTicks = TimeSpan.FromMinutes(5).Ticks;

        // 送信者 (userID) が対象ギルドの関係者かどうか。
        // 関係者 = 受信レコードまたは手元レコードの guildMaster か メンバー。
        // (作成=新masterとして含まれる / 加入=新レコードに自分が含まれる /
        //  脱退=旧レコードに自分が含まれる / 追放・編集・解散=master、をすべて許容する)
        private static bool IsSenderAssociated(GuildRecord incoming, string senderUid)
        {
            if (string.IsNullOrEmpty(senderUid)) return false;
            if (incoming == null) return false;
            if (senderUid == incoming.guildMasterUserID) return true;
            if (incoming.guildMemberUserIDList != null
                && incoming.guildMemberUserIDList.Contains(senderUid)) return true;

            GuildRecord existing;
            if (CurrentMap().TryGetValue(incoming.guildName, out existing) && existing != null)
            {
                if (senderUid == existing.guildMasterUserID) return true;
                if (existing.guildMemberUserIDList != null
                    && existing.guildMemberUserIDList.Contains(senderUid)) return true;
            }
            return false;
        }

        // ---- 変換 ----

        internal static GuildInformation ToInfo(GuildRecord r)
        {
            return new GuildInformation
            {
                guildName = r.guildName ?? "",
                guildLevel = r.guildLevel,
                guildEXP = r.guildEXP,
                guildComment = r.guildComment,
                guildPolicy = r.guildPolicy,
                guildApproval = r.guildApproval,
                guildMasterUserID = r.guildMasterUserID,
                guildMasterName = r.guildMasterName,
                guildMemberCount = r.guildMemberCount,
                guildMemberUserIDList = r.guildMemberUserIDList != null
                    ? new List<string>(r.guildMemberUserIDList)
                    : new List<string>()
            };
        }

        private static GuildRecord FromInfo(GuildInformation i)
        {
            return new GuildRecord
            {
                guildName = i.guildName ?? "",
                guildLevel = i.guildLevel,
                guildEXP = i.guildEXP,
                guildComment = i.guildComment,
                guildPolicy = i.guildPolicy,
                guildApproval = i.guildApproval,
                guildMasterUserID = i.guildMasterUserID,
                guildMasterName = i.guildMasterName,
                guildMemberCount = i.guildMemberCount,
                guildMemberUserIDList = i.guildMemberUserIDList != null
                    ? new List<string>(i.guildMemberUserIDList)
                    : new List<string>()
            };
        }

        // ---- 永続化 ----

        internal static void ForceFlush() { /* 即時保存のため no-op (対称性のため用意) */ }

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "known_guilds_" + key + ".json");
        }

        private static Dictionary<string, GuildRecord> Load(string key)
        {
            var map = new Dictionary<string, GuildRecord>();
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path)) return map;
                string json = File.ReadAllText(path, Encoding.UTF8);
                var file = JsonUtility.FromJson<GuildFile>(json);
                if (file != null && file.entries != null)
                {
                    foreach (string ej in file.entries)
                    {
                        if (string.IsNullOrEmpty(ej)) continue;
                        // 1 エントリの破損で全体を捨てないよう、エントリ単位で握りつぶす
                        try
                        {
                            var r = JsonUtility.FromJson<GuildRecord>(ej);
                            if (r == null || string.IsNullOrEmpty(r.guildName)) continue;
                            if (r.guildMemberUserIDList == null) r.guildMemberUserIDList = new List<string>();
                            map[r.guildName] = r;
                        }
                        catch { /* 破損エントリはスキップ */ }
                    }
                }
                PurgeOldTombstones(map);
                LogHelper.LogInfo("[GuildStore] loaded " + key + " (" + map.Count + " guilds)");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GuildStore] Load failed for " + key + ": " + ex.Message);
                // 次の保存が破損前の正常データを上書きしてしまうため退避しておく
                StoreFileUtil.BackupCorruptFile(path, "[GuildStore]");
            }
            return map;
        }

        // 古い tombstone (削除済みギルドの痕跡) を破棄する。放置すると永久に蓄積し、
        // 入室のたびに全件送信されるため。90日あれば削除は全アクティブプレイヤーへ
        // 伝播済みとみなす (それ以上離れていた人が stale なギルドを復活させ得るのは許容)。
        private static readonly long TombstoneRetentionTicks = TimeSpan.FromDays(90).Ticks;

        private static void PurgeOldTombstones(Dictionary<string, GuildRecord> map)
        {
            if (map == null) return;
            long cutoff = DateTime.UtcNow.Ticks - TombstoneRetentionTicks;
            var removeKeys = new List<string>();
            foreach (var kv in map)
            {
                var r = kv.Value;
                if (r != null && r.deleted && r.lastModifiedTicks < cutoff) removeKeys.Add(kv.Key);
            }
            foreach (var k in removeKeys) map.Remove(k);
            if (removeKeys.Count > 0)
                LogHelper.LogInfo("[GuildStore] purged " + removeKeys.Count + " old tombstones");
        }

        private static void SaveNow()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, GuildRecord> map;
            if (!cache.TryGetValue(key, out map)) return;
            string path = GetFilePath(key);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var file = new GuildFile();
                foreach (var kv in map)
                {
                    if (kv.Value != null) file.entries.Add(JsonUtility.ToJson(kv.Value));
                }
                File.WriteAllText(path, JsonUtility.ToJson(file, true), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GuildStore] Save failed for " + key + ": " + ex.Message);
            }
        }
    }

    [Serializable]
    internal class GuildRecord
    {
        public string guildName = "";
        public string guildLevel = "1";
        public string guildEXP = "0";
        public string guildComment = "";
        public string guildPolicy = "";
        public string guildApproval = "0";
        public string guildMasterUserID = "";
        public string guildMasterName = "";
        public int guildMemberCount = 0;
        public List<string> guildMemberUserIDList = new List<string>();
        public long lastModifiedTicks = 0;
        public bool deleted = false;
    }

    [Serializable]
    internal class GuildFile
    {
        public List<string> entries = new List<string>();
    }
}
