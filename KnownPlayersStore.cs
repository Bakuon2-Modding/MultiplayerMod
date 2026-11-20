using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // Multiplayer モードにおける「疑似DB（read-replica）」。
    //
    // 本来 NCMB(サーバーDB) は全プレイヤーのカード情報を保持しており、相手がオフラインでも
    // GetUserInformation で引けた。Multiplayer にはそれが無いため、MyCardBroadcast は
    // 「今同じ Photon ルームにいる人」の CustomProperties しか読めない (= 揮発的)。
    //
    // KnownPlayersStore は、一度でも観測した他プレイヤーのカードをサーバー固有 JSON へ
    // 蓄積していく。これにより:
    //   ・フォロー中の相手がオフライン/別ルームでも最終既知カードを表示できる
    //   ・プレイヤー名検索が過去に出会った相手にもヒットする
    //   ・GetFollowerList が過去に観測したフォロワーも拾える
    //   ・マイカード掲示板ランダムがキャッシュから出せる
    //
    // ストレージ位置:
    //   Application.persistentDataPath/PrivateServerMod/social/known_players_{hash}.json
    //   ({hash} は SocialStore.GetCurrentNamespaceKey() と同じ = サーバーごとに分離)
    //
    // データはあくまで「最後に観測したスナップショット」であり、中央DBのような整合性は無い。
    // 各クライアントが自分の遭遇履歴を独立に貯めるため、小規模コミュニティで実用上 DB 相当に
    // 見える、という割り切り。
    internal static class KnownPlayersStore
    {
        // namespaceKey -> (userID -> KnownPlayerData)
        private static readonly Dictionary<string, Dictionary<string, KnownPlayerData>> cache =
            new Dictionary<string, Dictionary<string, KnownPlayerData>>();

        // ディスク書き込みのデバウンス用。内容変化のたびに全文書き込みするとヒッチ要因に
        // なるため、変更を「保留中の namespaceKey 集合」に積み、一定間隔でまとめて flush する。
        // チェックは Upsert/Merge 起点なので毎フレーム処理は発生しない。
        private static readonly HashSet<string> dirtyKeys = new HashSet<string>();
        private static float lastFlushTime = -999f;
        private const float FlushIntervalSec = 5f;

        // 肥大化防止: 蓄積は観測順に無限成長するため、observed の古い順に剪定して
        // 上限件数に収める (ExportNewestRecords の転送上限と同じ値)。
        private const int MaxRecords = 2000;

        // lastSeenTicks はフレンド一覧の「最終ログイン」表示の元値なので、カード内容が
        // 不変でも観測のたびにメモリ上は必ず前進させる。ただしディスク書き込みまで
        // 毎回行うと SweepRoom/カード再表示の連続 Upsert でディスクを叩くため、
        // ticks だけの変化はこの間隔以上進んだときだけ dirty 化する。
        private static readonly long TicksOnlyDirtyIntervalTicks = TimeSpan.FromMinutes(10).Ticks;

        // ticks をメモリ上でのみ前進させた (dirty 化を間引いた) 状態かどうか。
        // ForceFlush 時にこれが立っていれば全キャッシュを書き出して取りこぼしを防ぐ。
        private static bool ticksAheadOfDisk = false;

        // map が上限を超えていたら lastSeenTicks の古い順に削除して収める。
        private static void PruneIfNeeded(Dictionary<string, KnownPlayerData> map)
        {
            if (map == null || map.Count <= MaxRecords) return;
            var all = new List<KnownPlayerData>(map.Values);
            all.Sort((a, b) => b.lastSeenTicks.CompareTo(a.lastSeenTicks));
            for (int i = MaxRecords; i < all.Count; i++)
            {
                if (all[i] != null && !string.IsNullOrEmpty(all[i].userID)) map.Remove(all[i].userID);
            }
            LogHelper.LogInfo("[KnownPlayersStore] pruned to " + map.Count + " players");
        }

        private static Dictionary<string, KnownPlayerData> CurrentMap()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, KnownPlayerData> map;
            if (!cache.TryGetValue(key, out map))
            {
                map = Load(key);
                cache[key] = map;
            }
            return map;
        }

        // 観測した他プレイヤーのカードを取り込む。内容に変化があったときだけディスク保存する。
        // 戻り値は変更があったか (デバッグ用)。
        internal static bool Upsert(UserInformation ui)
        {
            if (ui == null || string.IsNullOrEmpty(ui.userID)) return false;
            try
            {
                var map = CurrentMap();
                var fresh = FromUserInformation(ui);

                KnownPlayerData existing;
                if (map.TryGetValue(ui.userID, out existing))
                {
                    // lastSeenTicks は毎回変わるので内容比較から除外する。
                    long bump = fresh.lastSeenTicks;
                    fresh.lastSeenTicks = existing.lastSeenTicks;
                    if (JsonUtility.ToJson(existing) == JsonUtility.ToJson(fresh))
                    {
                        // 内容不変でも観測時刻は前進させる (「最終ログイン」表示の元値。
                        // 更新しないとカード内容を変えないフレンドの最終ログインが凍結する)。
                        // ディスク書き込みだけ間引く (取りこぼしは ForceFlush が拾う)。
                        bool advanced = bump - existing.lastSeenTicks >= TicksOnlyDirtyIntervalTicks;
                        if (bump > existing.lastSeenTicks)
                        {
                            existing.lastSeenTicks = bump;
                            if (advanced) MarkDirtyAndMaybeFlush(SocialStore.GetCurrentNamespaceKey());
                            else ticksAheadOfDisk = true;
                        }
                        return advanced;
                    }
                    fresh.lastSeenTicks = bump; // 内容が変わったので観測時刻を更新
                }

                map[ui.userID] = fresh;
                MarkDirtyAndMaybeFlush(SocialStore.GetCurrentNamespaceKey());
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] Upsert(" + ui.userID + ") failed: " + ex.Message);
                return false;
            }
        }

        // レジストリ同期で受け取った 1 エントリを取り込む。
        // 既存より新しい (lastSeenTicks が大きい) ときだけ上書きする。
        private static bool MergeEntry(KnownPlayerData incoming)
        {
            if (incoming == null || string.IsNullOrEmpty(incoming.userID)) return false;
            if (incoming.avaterEquipAccessoryList == null) incoming.avaterEquipAccessoryList = new List<string>();
            if (incoming.followList == null) incoming.followList = new List<string>();
            if (incoming.blockList == null) incoming.blockList = new List<string>();

            // 未来の ticks は受信時刻へクランプ (時計ずれ/未来打刻が「最新」として
            // 永久に居座り、以後の正規更新をすべて弾いてしまうのを防ぐ)。
            long maxAllowed = DateTime.UtcNow.Ticks + TimeSpan.FromMinutes(5).Ticks;
            if (incoming.lastSeenTicks > maxAllowed) incoming.lastSeenTicks = DateTime.UtcNow.Ticks;

            var map = CurrentMap();
            KnownPlayerData existing;
            if (map.TryGetValue(incoming.userID, out existing)
                && existing.lastSeenTicks >= incoming.lastSeenTicks)
            {
                return false; // 手元の方が新しい/同じ → 無視
            }
            map[incoming.userID] = incoming;
            return true;
        }

        // ---- ディスク書き込み (デバウンス) ----

        private static void MarkDirtyAndMaybeFlush(string key)
        {
            dirtyKeys.Add(key);
            float now = NowSeconds();
            if (now - lastFlushTime >= FlushIntervalSec)
            {
                FlushDirty(true); // 通常はバックグラウンド書き込み (メインスレッドを止めない)
            }
        }

        private static float NowSeconds()
        {
            // Photon コールバック / Harmony パッチはすべてメインスレッド上なので Time 参照は安全。
            try { return Time.realtimeSinceStartup; }
            catch { return lastFlushTime; }
        }

        // 保留中の全 namespaceKey をディスクへ書き出す。
        // background=true: ファイル書き込みを別スレッドで行いメインスレッドを止めない。
        // background=false: 同期書き込み (終了/切断時、確実に書き終えたいとき)。
        private static void FlushDirty(bool background)
        {
            if (dirtyKeys.Count == 0) return;
            lastFlushTime = NowSeconds();
            foreach (string key in dirtyKeys)
            {
                Dictionary<string, KnownPlayerData> map;
                if (cache.TryGetValue(key, out map)) Save(key, map, background);
            }
            dirtyKeys.Clear();
        }

        // 切断/アプリ終了など、確実に永続化したいタイミングで呼ぶ (同期書き込み)。
        // 先に投入済みのバックグラウンド書き込みが完了するのを待ってから同期書き込みする
        // (待たないと、プロセス即終了で書き込み途中のデータが失われる/古い内容で上書きされる)。
        internal static void ForceFlush()
        {
            try
            {
                // ticks だけメモリ上で前進させて dirty 化を間引いた分があれば、
                // ここで全キャッシュを dirty 扱いにして確実に書き出す。
                if (ticksAheadOfDisk)
                {
                    foreach (var key in cache.Keys) dirtyKeys.Add(key);
                    ticksAheadOfDisk = false;
                }
                Task chain;
                lock (chainLock) { chain = writeChain; }
                try { chain.Wait(3000); } catch { /* 書き込み側でログ済み */ }
                FlushDirty(false);
            }
            catch (Exception ex) { LogHelper.LogWarning("[KnownPlayersStore] ForceFlush failed: " + ex.Message); }
        }

        // ---- レジストリ同期 (RegistrySync が使用) ----

        // lastSeenTicks の新しい順に最大 max 件のレコードを返す (シリアライズしない=軽い)。
        // シリアライズは送信側コルーチンがチャンクごとに行い、フレーム分散する。
        internal static List<KnownPlayerData> ExportNewestRecords(int max)
        {
            var all = new List<KnownPlayerData>();
            try
            {
                all.AddRange(CurrentMap().Values);
                all.Sort((a, b) => b.lastSeenTicks.CompareTo(a.lastSeenTicks));
                if (all.Count > max) all.RemoveRange(max, all.Count - max);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] ExportNewestRecords failed: " + ex.Message);
            }
            return all;
        }

        // レジストリ同期で受信したエントリ群をマージする。変化があれば dirty 化する。
        internal static int ImportEntries(IEnumerable<string> entryJsons)
        {
            int changed = 0;
            if (entryJsons == null) return 0;
            try
            {
                foreach (string ej in entryJsons)
                {
                    if (string.IsNullOrEmpty(ej)) continue;
                    KnownPlayerData d;
                    try { d = JsonUtility.FromJson<KnownPlayerData>(ej); }
                    catch { continue; }
                    if (MergeEntry(d)) changed++;
                }
                if (changed > 0)
                {
                    PruneIfNeeded(CurrentMap()); // 大量受信で上限を超えたら古い順に剪定
                    MarkDirtyAndMaybeFlush(SocialStore.GetCurrentNamespaceKey());
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] ImportEntries failed: " + ex.Message);
            }
            if (changed > 0) LogHelper.LogInfo("[KnownPlayersStore] レジストリ同期: " + changed + " 件取り込み (計 " + Count + ")");
            return changed;
        }

        private static bool sweepRunning = false;

        // 同一ルーム内の全プレイヤーのカードをキャッシュへ取り込む。
        // 入室時のヒッチを避けるため、数人/フレームに分けて処理する (フレームが重いときは待つ)。
        internal static void SweepRoom()
        {
            try
            {
                if (sweepRunning) return;
                if (PhotonNetwork.playerList == null) return;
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
            // ルーム変動に備えてスナップショットを取る。
            var snapshot = new List<PhotonPlayer>();
            try
            {
                var list = PhotonNetwork.playerList;
                if (list != null) snapshot.AddRange(list);
            }
            catch { }

            const int PerFrame = 3;
            int processed = 0;
            foreach (PhotonPlayer p in snapshot)
            {
                try
                {
                    if (p != null && p != PhotonNetwork.player)
                    {
                        string uid = p.NickName;
                        if (!string.IsNullOrEmpty(uid))
                            MyCardBroadcast.TryReadFor(uid); // 内部で Upsert される
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.LogWarning("[KnownPlayersStore] SweepRoom entry failed: " + ex.Message);
                }

                processed++;
                if (processed % PerFrame == 0)
                {
                    yield return null;
                    while (!HitchMonitor.IsFrameLight(Time.unscaledDeltaTime)) yield return null;
                }
            }
            sweepRunning = false;
        }

        // 「オンラインであること」だけ分かる観測経路 (チャット在席通知など、カード本体が
        // 取れないもの) から、既知レコードの観測時刻を現在へ進める。未知の userID には
        // カードを捏造できないので何もしない (同室になれば Upsert で作られる)。
        internal static void TouchLastSeen(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return;
            try
            {
                KnownPlayerData d;
                if (!CurrentMap().TryGetValue(userId, out d) || d == null) return;
                long now = DateTime.UtcNow.Ticks;
                if (now <= d.lastSeenTicks) return;
                bool advanced = now - d.lastSeenTicks >= TicksOnlyDirtyIntervalTicks;
                d.lastSeenTicks = now;
                if (advanced) MarkDirtyAndMaybeFlush(SocialStore.GetCurrentNamespaceKey());
                else ticksAheadOfDisk = true;
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] TouchLastSeen(" + userId + ") failed: " + ex.Message);
            }
        }

        // userID の最終既知カードを返す。無ければ null。
        internal static UserInformation TryGet(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return null;
            try
            {
                KnownPlayerData data;
                if (CurrentMap().TryGetValue(userId, out data)) return ToUserInformation(data);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] TryGet(" + userId + ") failed: " + ex.Message);
            }
            return null;
        }

        // playerName が完全一致するキャッシュ済みプレイヤーをすべて返す。
        internal static List<UserInformation> FindByPlayerName(string playerName)
        {
            var result = new List<UserInformation>();
            if (string.IsNullOrEmpty(playerName)) return result;
            try
            {
                foreach (var kv in CurrentMap())
                {
                    if (kv.Value != null && kv.Value.playerName == playerName)
                        result.Add(ToUserInformation(kv.Value));
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] FindByPlayerName failed: " + ex.Message);
            }
            return result;
        }

        // followList に myUserId を含む（= myUserId をフォローしている）キャッシュ済み userID 群。
        internal static List<string> FindFollowersFor(string myUserId)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(myUserId)) return result;
            try
            {
                foreach (var kv in CurrentMap())
                {
                    var d = kv.Value;
                    if (d == null || d.followList == null) continue;
                    if (d.followList.Contains(myUserId) && !result.Contains(kv.Key))
                        result.Add(kv.Key);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] FindFollowersFor failed: " + ex.Message);
            }
            return result;
        }

        // blockList に myUserId を含む（= myUserId をブロックしている）キャッシュ済み userID 群。
        internal static List<string> FindBlockersFor(string myUserId)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(myUserId)) return result;
            try
            {
                foreach (var kv in CurrentMap())
                {
                    var d = kv.Value;
                    if (d == null || d.blockList == null) continue;
                    if (d.blockList.Contains(myUserId) && !result.Contains(kv.Key))
                        result.Add(kv.Key);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] FindBlockersFor failed: " + ex.Message);
            }
            return result;
        }

        // 掲示板ランダム用: excludeUserId を除いた最大 max 件のカードを返す。
        // 乱数は UnityEngine.Random を使い、毎回違う並びにする。
        internal static List<UserInformation> GetRandom(int max, string excludeUserId)
        {
            var pool = new List<UserInformation>();
            try
            {
                foreach (var kv in CurrentMap())
                {
                    if (kv.Key == excludeUserId) continue;
                    if (kv.Value != null) pool.Add(ToUserInformation(kv.Value));
                }

                // Fisher-Yates で先頭 max 件をシャッフル
                for (int i = 0; i < pool.Count && i < max; i++)
                {
                    int j = UnityEngine.Random.Range(i, pool.Count);
                    var t = pool[i]; pool[i] = pool[j]; pool[j] = t;
                }
                if (pool.Count > max) pool.RemoveRange(max, pool.Count - max);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersStore] GetRandom failed: " + ex.Message);
            }
            return pool;
        }

        internal static int Count
        {
            get
            {
                try { return CurrentMap().Count; }
                catch { return 0; }
            }
        }

        // ---- 変換 ----

        private static KnownPlayerData FromUserInformation(UserInformation ui)
        {
            return new KnownPlayerData
            {
                userID = ui.userID ?? "",
                playerName = ui.playerName ?? "",
                subPlayerName = ui.subPlayerName ?? "",
                comment = ui.comment ?? "",
                tapWord = ui.tapWord ?? "",
                tapEmotionID = string.IsNullOrEmpty(ui.tapEmotionID) ? "0" : ui.tapEmotionID,
                guildName = ui.guildName ?? "",
                countryID = ui.countryID,
                avaterUnitID = string.IsNullOrEmpty(ui.avaterUnitID) ? "0" : ui.avaterUnitID,
                avaterEquipAccessoryList = ui.avaterEquipAccessoryList != null
                    ? new List<string>(ui.avaterEquipAccessoryList)
                    : new List<string>(),
                followList = ui.followList != null
                    ? new List<string>(ui.followList)
                    : new List<string>(),
                blockList = ui.blockList != null
                    ? new List<string>(ui.blockList)
                    : new List<string>(),
                lastSeenTicks = DateTime.UtcNow.Ticks
            };
        }

        private static UserInformation ToUserInformation(KnownPlayerData d)
        {
            var ui = new UserInformation();
            ui.userID = d.userID ?? "";
            ui.playerName = d.playerName ?? "";
            ui.subPlayerName = d.subPlayerName ?? "";
            ui.comment = d.comment ?? "";
            ui.tapWord = d.tapWord ?? "";
            ui.tapEmotionID = string.IsNullOrEmpty(d.tapEmotionID) ? "0" : d.tapEmotionID;
            ui.guildName = d.guildName ?? "";
            ui.countryID = d.countryID;
            ui.goodCount = 0;
            ui.avaterUnitID = string.IsNullOrEmpty(d.avaterUnitID) ? "0" : d.avaterUnitID;
            // 旧バージョンが破損させた accessory リスト (カンマで平坦化され 1 フィールドずつに
            // 分解されたもの) を読み込むと ShowMyCardFront の array[1..11] で落ちるため、
            // 読み出し時に不正要素を除去する。
            ui.avaterEquipAccessoryList = MyCardBroadcast.SanitizeAccessoryList(d.avaterEquipAccessoryList);
            ui.followList = d.followList != null
                ? new List<string>(d.followList)
                : new List<string>();
            ui.blockList = d.blockList != null
                ? new List<string>(d.blockList)
                : new List<string>();
            try { ui.lastLoginDateTime = new DateTime(d.lastSeenTicks, DateTimeKind.Utc).ToLocalTime(); }
            catch { /* 不正な ticks は既定値のまま */ }
            return ui;
        }

        // ---- 永続化 ----
        // JsonUtility は List<カスタムクラス> を確実に往復できない (Unity2019 既知の問題、
        // SocialStore と同じ事情)。各エントリを個別に ToJson した文字列の List として保存する。

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "known_players_" + key + ".json");
        }

        private static Dictionary<string, KnownPlayerData> Load(string key)
        {
            var map = new Dictionary<string, KnownPlayerData>();
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path))
                {
                    LogHelper.LogInfo("[KnownPlayersStore] new namespace " + key + " (file not found)");
                    return map;
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                var file = JsonUtility.FromJson<KnownPlayersFile>(json);
                if (file != null && file.entries != null)
                {
                    foreach (string entryJson in file.entries)
                    {
                        if (string.IsNullOrEmpty(entryJson)) continue;
                        // 1 エントリの破損で全体を捨てないよう、エントリ単位で握りつぶす
                        try
                        {
                            var d = JsonUtility.FromJson<KnownPlayerData>(entryJson);
                            if (d == null || string.IsNullOrEmpty(d.userID)) continue;
                            if (d.avaterEquipAccessoryList == null) d.avaterEquipAccessoryList = new List<string>();
                            if (d.followList == null) d.followList = new List<string>();
                            if (d.blockList == null) d.blockList = new List<string>();
                            map[d.userID] = d;
                        }
                        catch { /* 破損エントリはスキップ */ }
                    }
                }
                PruneIfNeeded(map);
                LogHelper.LogInfo("[KnownPlayersStore] loaded " + key + " (" + map.Count + " players)");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[KnownPlayersStore] Load failed for " + key + ": " + ex.Message);
                // ファイル全体が壊れている場合、次の保存で正常だったデータごと空で上書き
                // してしまうため、証拠と復旧手段として .corrupt へ退避しておく。
                StoreFileUtil.BackupCorruptFile(path, "[KnownPlayersStore]");
            }
            return map;
        }

        private static readonly object fileLock = new object();

        private static void Save(string key, Dictionary<string, KnownPlayerData> map, bool background)
        {
            string path = GetFilePath(key);
            string json;
            try
            {
                // シリアライズはメインスレッドで行う (JsonUtility はスレッドセーフでない)。
                var file = new KnownPlayersFile();
                foreach (var kv in map)
                {
                    if (kv.Value == null) continue;
                    file.entries.Add(JsonUtility.ToJson(kv.Value));
                }
                json = JsonUtility.ToJson(file, true);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[KnownPlayersStore] Save(serialize) failed for " + key + ": " + ex.Message);
                return;
            }

            // ファイル書き込み (I/O) はメインスレッドのヒッチ要因なので、通常は別スレッドへ。
            // チェーン (ContinueWith) で FIFO を保証し、古い内容が後から書かれて
            // 新しい内容を潰す逆転を防ぐ。ForceFlush はこのチェーンの完了を待つ。
            if (background)
            {
                string p = path, j = json;
                lock (chainLock)
                {
                    writeChain = writeChain.ContinueWith(_ => WriteFile(p, j));
                }
            }
            else
            {
                WriteFile(path, json);
            }
        }

        // バックグラウンド書き込みの直列化チェーン (FIFO)。
        private static readonly object chainLock = new object();
        private static Task writeChain = Task.CompletedTask;

        // 実ファイル書き込み。スレッド間で同一ファイルに競合しないよう lock で直列化する。
        private static void WriteFile(string path, string json)
        {
            lock (fileLock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, json, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    LogHelper.LogError("[KnownPlayersStore] WriteFile failed for " + path + ": " + ex.Message);
                }
            }
        }
    }

    [Serializable]
    internal class KnownPlayerData
    {
        public string userID = "";
        public string playerName = "";
        public string subPlayerName = "";
        public string comment = "";
        public string tapWord = "";
        public string tapEmotionID = "0";
        public string guildName = "";
        public int countryID = 0;
        public string avaterUnitID = "0";
        public List<string> avaterEquipAccessoryList = new List<string>();
        public List<string> followList = new List<string>();
        public List<string> blockList = new List<string>();
        public long lastSeenTicks = 0;
    }

    [Serializable]
    internal class KnownPlayersFile
    {
        // 各要素は JsonUtility.ToJson(KnownPlayerData) した文字列。
        public List<string> entries = new List<string>();
    }
}
