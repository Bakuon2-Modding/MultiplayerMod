using System;
using System.Collections;
using System.Collections.Generic;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // 他プレイヤーのカードの「疑似DB」 (ソーシャル同期 v2 の card / presence コレクションの窓口)
    //
    // 本来 NCMB が持っていた全プレイヤーのカードを、各クライアントの複製 (ReplicaStore) として持つ。
    // 中身は本人が書いたもの (version = 本人の書き換え時刻) で、見かけただけでは変わらない。
    // 検索・一覧は手元の複製を引くだけで、通信しない。
    //
    // 最終ログイン = presence コレクション (本人がログイン時に上げる) と、
    // このセッション中に同室/チャットでオンラインを見かけた時刻 (メモリのみ) の新しい方。
    // ==========================================
    internal static class KnownPlayersStore
    {
        // payload の解析結果のキャッシュ (同じ Rec なら再解析しない)
        private static readonly Dictionary<string, KeyValuePair<Rec, CardData>> decoded =
            new Dictionary<string, KeyValuePair<Rec, CardData>>();

        // このセッション中にオンラインを見かけた時刻 (UNIX ms。メモリのみ)
        private static readonly Dictionary<string, long> seenOnline = new Dictionary<string, long>();

        private static CardData Decode(Rec r)
        {
            if (r == null || r.Deleted) return null;
            KeyValuePair<Rec, CardData> kv;
            if (decoded.TryGetValue(r.Key, out kv) && ReferenceEquals(kv.Key, r)) return kv.Value;
            CardData d = CardData.Decode(r.Payload);
            decoded[r.Key] = new KeyValuePair<Rec, CardData>(r, d);
            return d;
        }

        // 同室の相手のカード (プレイヤープロパティ) を複製へ取り込む。
        // version は本人が配っている BkVer。無ければ (旧版のクライアント) 手元に無いときだけ version 0 で入れる
        internal static void Upsert(UserInformation ui, long version)
        {
            if (ui == null || string.IsNullOrEmpty(ui.userID)) return;
            try
            {
                seenOnline[ui.userID] = Clock.NowMs();
                var store = ReplicaStore.Current;
                if (version <= 0 && store.Get(Coll.Card, ui.userID) != null) return;
                var card = CardData.FromUserInformation(ui);
                store.Apply(Coll.Card, new Rec(ui.userID, ui.userID, Math.Max(0, version), false, card.Tag(), card.Encode()));
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] Upsert(" + ui.userID + ") failed: " + ex.Message);
            }
        }

        // チャットの在席通知など「オンラインであること」だけ分かったとき
        internal static void TouchLastSeen(string userId)
        {
            if (!string.IsNullOrEmpty(userId)) seenOnline[userId] = Clock.NowMs();
        }

        internal static DateTime LastLogin(string userId)
        {
            long t = 0;
            Rec p = ReplicaStore.Current.Get(Coll.Presence, userId);
            if (p != null) t = p.Version;
            long s;
            if (seenOnline.TryGetValue(userId, out s) && s > t) t = s;
            return t > 0 ? Clock.ToLocal(t) : default(DateTime);
        }

        internal static UserInformation TryGet(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return null;
            try
            {
                CardData d = Decode(ReplicaStore.Current.Get(Coll.Card, userId));
                if (d == null) return null;
                var ui = d.ToUserInformation(userId);
                ui.lastLoginDateTime = LastLogin(userId);
                return ui;
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] TryGet(" + userId + ") failed: " + ex.Message);
                return null;
            }
        }

        // プレイヤー名の完全一致 (tag だけを見るので payload を解析しない)
        internal static List<UserInformation> FindByPlayerName(string playerName)
        {
            var result = new List<UserInformation>();
            if (string.IsNullOrEmpty(playerName)) return result;
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
            {
                if (r.Deleted || CardData.TagName(r.Tag) != playerName) continue;
                var ui = TryGet(r.Key);
                if (ui != null) result.Add(ui);
            }
            return result;
        }

        // 同名のプレイヤーがいるか (名前変更の重複チェック用。自分は除く)
        internal static bool NameTakenByOther(string playerName, string myUserId)
        {
            if (string.IsNullOrEmpty(playerName)) return false;
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
                if (!r.Deleted && r.Key != myUserId && CardData.TagName(r.Tag) == playerName) return true;
            return false;
        }

        // 名前 → userID (同名が複数なら最終ログインが新しい方。マイホーム訪問の持ち主特定用)
        internal static string FindUserIdByName(string playerName)
        {
            string best = null;
            long bestT = long.MinValue;
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
            {
                if (r.Deleted || CardData.TagName(r.Tag) != playerName) continue;
                Rec p = ReplicaStore.Current.Get(Coll.Presence, r.Key);
                long t = p != null ? p.Version : 0;
                if (t > bestT) { bestT = t; best = r.Key; }
            }
            return best;
        }

        internal static List<string> FindFollowersFor(string myUserId)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(myUserId)) return result;
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
            {
                CardData d = Decode(r);
                if (d != null && d.follows.Contains(myUserId)) result.Add(r.Key);
            }
            return result;
        }

        internal static List<string> FindBlockersFor(string myUserId)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(myUserId)) return result;
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
            {
                CardData d = Decode(r);
                if (d != null && d.blocks.Contains(myUserId)) result.Add(r.Key);
            }
            return result;
        }

        // ギルド名 → (userID, カードの版) の索引。カードが変わったときだけ作り直す
        // (ギルド一覧の表示でギルドごとに全カードをなめないように)
        private static Dictionary<string, List<KeyValuePair<string, long>>> guildIndex;
        private static int guildIndexSerial = -1;
        private static ReplicaStore guildIndexStore;

        private static Dictionary<string, List<KeyValuePair<string, long>>> GuildIndex()
        {
            var store = ReplicaStore.Current;
            var col = store[Coll.Card];
            if (guildIndex != null && guildIndexStore == store && guildIndexSerial == col.ChangeSerial) return guildIndex;
            var idx = new Dictionary<string, List<KeyValuePair<string, long>>>();
            foreach (var r in col.All())
            {
                if (r.Deleted) continue;
                string g = CardData.TagGuild(r.Tag);
                if (string.IsNullOrEmpty(g)) continue;
                List<KeyValuePair<string, long>> l;
                if (!idx.TryGetValue(g, out l)) idx[g] = l = new List<KeyValuePair<string, long>>();
                l.Add(new KeyValuePair<string, long>(r.Key, r.Version));
            }
            guildIndex = idx;
            guildIndexStore = store;
            guildIndexSerial = col.ChangeSerial;
            return idx;
        }

        // ギルドのメンバー (カードのギルド名から導出。追放は GuildStore 側で除外する)
        internal static List<KeyValuePair<string, long>> CardsInGuild(string guildName)
        {
            if (string.IsNullOrEmpty(guildName)) return new List<KeyValuePair<string, long>>();
            List<KeyValuePair<string, long>> l;
            return GuildIndex().TryGetValue(guildName, out l)
                ? new List<KeyValuePair<string, long>>(l)
                : new List<KeyValuePair<string, long>>();
        }

        // ギルドごとのメンバー数 (追放を考慮しない概数。ギルド検索の絞り込み用)
        internal static int CardCountInGuild(string guildName)
        {
            List<KeyValuePair<string, long>> l;
            return !string.IsNullOrEmpty(guildName) && GuildIndex().TryGetValue(guildName, out l) ? l.Count : 0;
        }

        internal static long CardVersion(string userId)
        {
            Rec r = ReplicaStore.Current.Get(Coll.Card, userId);
            return r != null ? r.Version : 0;
        }

        // 掲示板ランダム用
        internal static List<UserInformation> GetRandom(int max, string excludeUserId)
        {
            var keys = new List<string>();
            foreach (var r in ReplicaStore.Current[Coll.Card].All())
                if (!r.Deleted && r.Key != excludeUserId) keys.Add(r.Key);
            for (int i = 0; i < keys.Count && i < max; i++)
            {
                int j = UnityEngine.Random.Range(i, keys.Count);
                var t = keys[i]; keys[i] = keys[j]; keys[j] = t;
            }
            var pool = new List<UserInformation>();
            for (int i = 0; i < keys.Count && pool.Count < max; i++)
            {
                var ui = TryGet(keys[i]);
                if (ui != null) pool.Add(ui);
            }
            return pool;
        }

        internal static int Count { get { return ReplicaStore.Current[Coll.Card].Count; } }

        internal static void ForceFlush()
        {
            try { ReplicaStore.Current.FlushNow(true); }
            catch (Exception ex) { LogHelper.LogWarning("[KnownPlayersStore] ForceFlush failed: " + ex.Message); }
        }

        // ---- 同室者のカードの取り込み (5.7: 1フレーム最大 10 人) ----

        private static bool sweepRunning;

        internal static void SweepRoom()
        {
            try
            {
                if (sweepRunning || PhotonNetwork.playerList == null) return;
                sweepRunning = true;
                CoroutineRunner.Instance.StartCoroutine(SweepRoomCoroutine());
            }
            catch (Exception ex)
            {
                sweepRunning = false;
                LogHelper.LogWarning("[KnownPlayersStore] SweepRoom failed: " + ex.Message);
            }
        }

        private static IEnumerator SweepRoomCoroutine()
        {
            var snapshot = new List<PhotonPlayer>();
            try { var list = PhotonNetwork.playerList; if (list != null) snapshot.AddRange(list); }
            catch { }

            const int PerFrame = 10;
            int processed = 0;
            foreach (PhotonPlayer p in snapshot)
            {
                try
                {
                    if (p != null && p != PhotonNetwork.player && !string.IsNullOrEmpty(p.NickName))
                        MyCardBroadcast.TryReadFor(p.NickName);
                }
                catch (Exception ex) { LogHelper.LogWarning("[KnownPlayersStore] SweepRoom entry failed: " + ex.Message); }

                processed++;
                if (processed % PerFrame == 0)
                {
                    yield return null;
                    // 重いフレームは見送る (最大 10 フレームまで。常時重い PC でも進むように)
                    for (int wait = 0; wait < 10 && FrameLoad.IsHeavyNow; wait++) yield return null;
                }
            }
            sweepRunning = false;
        }
    }
}
