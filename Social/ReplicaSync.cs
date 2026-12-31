using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 同期手順 (設計書 5章)
    //
    //  A(入室者)                              B(同室者から選んだ相手)
    //   ── ① SUMMARY: 各コレクション 64 バケツの (XOR, 件数) ──▶
    //   ◀─ ② DIFF: 食い違ったバケツの B の (keyHash, 指紋) 一覧。
    //              A のバケツが空なら一覧の代わりにレコード本体を直接送る ──
    //   ── ③ PUSHWANT: A の方が新しい/B に無いレコード + B から欲しい keyHash ──▶
    //   ◀─ ④ RECORDS: 欲しいと言われたレコード ──
    //
    // 相手の選び方 (5.1): 同室者の BkDig (要約の指紋) を見て、自分と一致しない人のうち
    // 多数派からランダムに1人。全員一致なら同期しない (通信ゼロ)。
    // 送り手の上限 (5.6): 合計 32KB/秒 (トークンバケツ)、重い同期は同時に1件 (それ以外は BUSY)。
    // ゲート (6章): ①② と即時配信以外の送信は SyncGate が開いているときだけ。
    // 低速コレクション (公開鍵) は通常の同期が終わった後に同じ手順で行い、16KB/秒 以下に抑える。
    // ==========================================
    internal static class ReplicaSync
    {
        internal const byte EV_SESSION = 184;
        internal const byte EV_PUSH = 183;
        private const byte Proto = 1;

        private const byte T_SUMMARY = 1, T_DIFF = 2, T_PUSHWANT = 3, T_RECORDS = 4, T_BUSY = 5;
        private const byte S_END = 0, S_MASK = 1, S_ENTRIES = 2, S_RECORDS = 3, S_WANT = 4;

        private const int ChunkRawBytes = 40 * 1024;   // 1チャンクの圧縮前サイズ上限
        private const int HeavyBytes = 16 * 1024;      // これを超える応答は「重い同期」
        private const int UrgentMaxBytes = 4 * 1024;   // これ以下の応答はゲートを通さず即送る
        private const float SessionTimeoutSec = 180f;
        private const int MaxAttemptsPerRoom = 3;

        internal const string PropDigest = "BkDig";

        private static bool registered;
        private static readonly System.Random rng = new System.Random();

        // ---- 状態 ----
        internal enum SyncState { Idle, Syncing, Synced, NoPartner }
        internal static SyncState State { get; private set; }

        // 接続後に一度でも通常コレクションの同期を終えたか (5.8 の「同期済み」)
        internal static bool EverSynced { get; private set; }

        internal static event Action NormalSyncCompleted;

        internal static void Register()
        {
            if (registered) return;
            registered = true;
            PhotonNetwork.OnEventCall += OnEvent;
            MainPump.Ensure();
            MainPump.Tick += Tick;
        }

        internal static void ResetConnection()
        {
            EverSynced = false;
            State = SyncState.Idle;
            AbortAll();
        }

        // =========================================================
        // 入室時: 相手を選んで同期を始める
        // =========================================================

        private static readonly HashSet<int> triedActors = new HashSet<int>();
        private static int attempts;
        private static float retryAt = -1f;
        private static bool slowPhaseDone;
        private static int roomSerial;

        internal static void BeginRoom()
        {
            roomSerial++;
            AbortAll();
            triedActors.Clear();
            attempts = 0;
            retryAt = -1f;
            slowPhaseDone = false;
            ChooseAndStart(false);
        }

        private static void ChooseAndStart(bool slow)
        {
            if (!OnlineMode.IsActive || !PhotonNetwork.inRoom) return;
            var store = ReplicaStore.Current;
            string mine = DigestPart(store.DigestString(), slow);

            int withDigest = 0, mismatched = 0;
            var groups = new Dictionary<string, List<PhotonPlayer>>();
            foreach (var p in PhotonNetwork.otherPlayers)
            {
                if (p == null || p.CustomProperties == null) continue;
                string d = p.CustomProperties[PropDigest] as string;
                if (string.IsNullOrEmpty(d)) continue;
                withDigest++;
                string part = DigestPart(d, slow);
                if (part == mine) continue;
                mismatched++;
                if (triedActors.Contains(p.ID)) continue;
                List<PhotonPlayer> g;
                if (!groups.TryGetValue(part, out g)) groups[part] = g = new List<PhotonPlayer>();
                g.Add(p);
            }

            if (withDigest == 0)
            {
                if (!slow && !EverSynced) State = SyncState.NoPartner;
                LogHelper.LogInfo("[ReplicaSync] 同期できる相手が同室にいません");
                return;
            }
            if (groups.Count == 0 && mismatched > 0)
            {
                // 食い違う相手は全員試した (混雑・時間切れ)。このルームでは諦めて次の入室で
                if (!slow && !EverSynced) State = SyncState.Idle;
                LogHelper.LogInfo("[ReplicaSync] 同期できる相手が見つかりませんでした (次のエリア移動で再試行)");
                return;
            }
            if (groups.Count == 0)
            {
                if (!slow)
                {
                    LogHelper.LogInfo("[ReplicaSync] 同室者と要約が一致 (同期不要)");
                    CompleteNormal();
                }
                return;
            }

            // 多数派 (同期が進んでいる側) からランダムに1人
            List<PhotonPlayer> best = null;
            foreach (var g in groups.Values) if (best == null || g.Count > best.Count) best = g;
            var partner = best[rng.Next(best.Count)];
            StartInitiator(partner.ID, slow);
        }

        private static string DigestPart(string digest, bool slow)
        {
            string[] a = (digest ?? "").Split('.');
            Coll[] set = slow ? Colls.Slow : Colls.Normal;
            var parts = new string[set.Length];
            for (int i = 0; i < set.Length; i++)
            {
                int idx = (int)set[i];
                parts[i] = idx < a.Length ? a[idx] : "";
            }
            return string.Join(".", parts);
        }

        private static void CompleteNormal()
        {
            bool first = !EverSynced;
            EverSynced = true;
            State = SyncState.Synced;
            SocialV2.RequestDigestPublish();
            if (NormalSyncCompleted != null)
            {
                try { NormalSyncCompleted(); }
                catch (Exception ex) { LogHelper.LogError("[ReplicaSync] 完了通知で例外: " + ex); }
            }
            if (first) LogHelper.LogInfo("[ReplicaSync] 同期済みになりました");
            // 続けて低速コレクション
            if (!slowPhaseDone)
            {
                slowPhaseDone = true;
                ChooseAndStart(true);
            }
        }

        private static void OnInitiatorFailed(bool slow, int actor, string why)
        {
            LogHelper.LogInfo("[ReplicaSync] 同期を中断 (" + why + ")");
            triedActors.Add(actor);
            if (slow) return; // 低速は次の入室で
            attempts++;
            if (attempts < MaxAttemptsPerRoom)
            {
                retryAt = Time.realtimeSinceStartup + 5f + (float)rng.NextDouble() * 10f;
                State = SyncState.Syncing;
            }
            else if (!EverSynced) State = SyncState.Idle;
        }

        // =========================================================
        // 開始側 (A)
        // =========================================================

        private sealed class InitSession
        {
            public int Id, Actor, Room;
            public bool Slow;
            public Coll[] Colls;
            public int Stage; // 1=②待ち, 2=④待ち
            public float LastActivity;
            public readonly Dictionary<Coll, ulong> Masks = new Dictionary<Coll, ulong>();
            public readonly Dictionary<Coll, Dictionary<ulong, ulong>> Entries = new Dictionary<Coll, Dictionary<ulong, ulong>>();
            // 開始時に自分の側が空だったバケツ (相手はレコード本体を直接送ってくるので、③で送り返さない)
            public readonly Dictionary<Coll, ulong> EmptyAtStart = new Dictionary<Coll, ulong>();
        }

        private static InitSession init;

        private static void StartInitiator(int actor, bool slow)
        {
            var s = new InitSession
            {
                Id = rng.Next(1, int.MaxValue), Actor = actor, Room = roomSerial, Slow = slow,
                Colls = slow ? Colls.Slow : Colls.Normal, Stage = 1, LastActivity = Time.realtimeSinceStartup,
            };
            init = s;
            if (!slow) State = SyncState.Syncing;

            var store = ReplicaStore.Current;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((byte)s.Colls.Length);
            foreach (var c in s.Colls)
            {
                var col = store[c];
                w.Write((byte)c);
                ulong empty = 0;
                for (int b = 0; b < 64; b++)
                {
                    int cnt = col.BucketCount(b);
                    w.Write(col.Xor[b]);
                    w.Write((ushort)Math.Min(cnt, ushort.MaxValue));
                    if (cnt == 0) empty |= 1UL << b;
                }
                s.EmptyAtStart[c] = empty;
            }
            Enqueue(actor, Header(T_SUMMARY, s.Id, 0, true, ms.ToArray()), Prio.Urgent, null);
            LogHelper.LogInfo("[ReplicaSync] " + (slow ? "低速" : "通常") + "同期を開始 相手 actor=" + actor);
        }

        // ② DIFF を受信 (チャンクは別スレッドで展開済み)
        private static void OnDiffChunk(InitSession s, Parsed p, bool final)
        {
            s.LastActivity = Time.realtimeSinceStartup;
            foreach (var kv in p.Masks) s.Masks[kv.Key] = kv.Value;
            foreach (var kv in p.Entries)
            {
                Dictionary<ulong, ulong> d;
                if (!s.Entries.TryGetValue(kv.Key, out d)) s.Entries[kv.Key] = d = new Dictionary<ulong, ulong>();
                foreach (var e in kv.Value) d[e.Key] = e.Value;
            }
            MergeRecords(p.Records);
            if (!final) return;

            // 自分の側と突き合わせて ③ を作る (マージが終わってから行う=FIFO の後ろに積む)
            MainPump.Post(() =>
            {
                if (init != s) return;
                var store = ReplicaStore.Current;
                var push = new Dictionary<Coll, List<Rec>>();
                var want = new Dictionary<Coll, List<ulong>>();
                int pushCount = 0, wantCount = 0;
                var tmp = new List<Rec>();
                foreach (var c in s.Colls)
                {
                    ulong mask;
                    if (!s.Masks.TryGetValue(c, out mask) || mask == 0) continue;
                    ulong emptyAtStart;
                    if (s.EmptyAtStart.TryGetValue(c, out emptyAtStart)) mask &= ~emptyAtStart;
                    Dictionary<ulong, ulong> entries;
                    s.Entries.TryGetValue(c, out entries);
                    var pl = new List<Rec>();
                    var wl = new List<ulong>();

                    // 相手の一覧を先にバケツ別へ振り分ける (バケツごとに全件をなめ直さない)
                    List<ulong>[] theirsByBucket = null;
                    if (entries != null)
                    {
                        theirsByBucket = new List<ulong>[64];
                        foreach (var e in entries)
                        {
                            int eb = (int)(e.Key & 63UL);
                            if (theirsByBucket[eb] == null) theirsByBucket[eb] = new List<ulong>();
                            theirsByBucket[eb].Add(e.Key);
                        }
                    }

                    var mineByHash = new HashSet<ulong>();
                    for (int b = 0; b < 64; b++)
                    {
                        if ((mask & (1UL << b)) == 0) continue;
                        tmp.Clear();
                        store[c].CopyBucket(b, tmp);
                        mineByHash.Clear();
                        foreach (var r in tmp)
                        {
                            mineByHash.Add(r.KeyHash);
                            ulong theirFp;
                            if (entries != null && entries.TryGetValue(r.KeyHash, out theirFp))
                            {
                                if (theirFp != r.Fp) { pl.Add(r); wl.Add(r.KeyHash); }
                            }
                            else pl.Add(r);
                        }
                        if (theirsByBucket != null && theirsByBucket[b] != null)
                        {
                            foreach (ulong h in theirsByBucket[b])
                                if (!mineByHash.Contains(h)) wl.Add(h);
                        }
                    }
                    if (pl.Count > 0) { push[c] = pl; pushCount += pl.Count; }
                    if (wl.Count > 0) { want[c] = wl; wantCount += wl.Count; }
                }

                s.Stage = 2;
                int id = s.Id, actor = s.Actor;
                bool slow = s.Slow;
                LogHelper.LogInfo("[ReplicaSync] 差分: 送る " + pushCount + " 件 / 欲しい " + wantCount + " 件");
                string dir = store.Dir;
                BgWorker.Post(() =>
                {
                    List<byte[]> chunks = BuildChunks(T_PUSHWANT, id, dir, null, null, push, want);
                    MainPump.Post(() =>
                    {
                        if (init != s) return;
                        EnqueueChunks(actor, chunks, slow ? Prio.Slow : Prio.Normal, null);
                        if (wantCount == 0) FinishInitiator(s); // 返事は来ない
                    });
                });
            });
        }

        // ④ RECORDS を受信
        private static void OnRecordsChunk(InitSession s, Parsed p, bool final)
        {
            s.LastActivity = Time.realtimeSinceStartup;
            MergeRecords(p.Records);
            if (final) MainPump.Post(() => { if (init == s) FinishInitiator(s); });
        }

        private static void FinishInitiator(InitSession s)
        {
            init = null;
            LogHelper.LogInfo("[ReplicaSync] " + (s.Slow ? "低速" : "通常") + "同期が完了");
            if (s.Slow) { SocialV2.RequestDigestPublish(); return; }
            CompleteNormal();
        }

        // =========================================================
        // 応答側 (B)
        // =========================================================

        private sealed class RespSession
        {
            public int Id, Actor;
            public bool Slow, Heavy;
            public float LastActivity;
            public readonly List<ulong> Wanted = new List<ulong>();
            public readonly Dictionary<Coll, List<ulong>> WantedByColl = new Dictionary<Coll, List<ulong>>();
        }

        private static readonly Dictionary<long, RespSession> resp = new Dictionary<long, RespSession>();
        private static int heavyActive;

        private static long RespKey(int actor, int id) { return ((long)actor << 32) | (uint)id; }

        // ① SUMMARY を受信
        private static void OnSummary(int actor, int id, byte[] body)
        {
            var store = ReplicaStore.Current;
            var masks = new Dictionary<Coll, ulong>();
            var directs = new Dictionary<Coll, List<Rec>>();
            var entries = new Dictionary<Coll, List<KeyValuePair<ulong, ulong>>>();
            long estimate = 0;
            bool slow = false;

            var r = new BinaryReader(new MemoryStream(body));
            int n = r.ReadByte();
            var tmp = new List<Rec>();
            for (int i = 0; i < n; i++)
            {
                byte cb = r.ReadByte();
                var theirXor = new ulong[64];
                var theirCount = new int[64];
                for (int b = 0; b < 64; b++) { theirXor[b] = r.ReadUInt64(); theirCount[b] = r.ReadUInt16(); }
                if (!Colls.IsValid(cb)) continue;
                var c = (Coll)cb;
                if (Array.IndexOf(Colls.Slow, c) >= 0) slow = true;
                var col = store[c];
                ulong mask = 0;
                for (int b = 0; b < 64; b++)
                {
                    if (theirXor[b] == col.Xor[b] && theirCount[b] == col.BucketCount(b)) continue;
                    mask |= 1UL << b;
                    tmp.Clear();
                    col.CopyBucket(b, tmp);
                    if (theirCount[b] == 0)
                    {
                        List<Rec> dl;
                        if (!directs.TryGetValue(c, out dl)) directs[c] = dl = new List<Rec>();
                        dl.AddRange(tmp);
                        foreach (var x in tmp) estimate += x.ApproxSize;
                    }
                    else
                    {
                        List<KeyValuePair<ulong, ulong>> el;
                        if (!entries.TryGetValue(c, out el)) entries[c] = el = new List<KeyValuePair<ulong, ulong>>();
                        foreach (var x in tmp) el.Add(new KeyValuePair<ulong, ulong>(x.KeyHash, x.Fp));
                        estimate += 16L * tmp.Count;
                    }
                }
                masks[c] = mask;
            }

            bool heavy = !slow && estimate > HeavyBytes;
            if (heavy && heavyActive >= 1)
            {
                LogHelper.LogInfo("[ReplicaSync] 重い同期を処理中のため actor=" + actor + " に BUSY を返す");
                Enqueue(actor, Header(T_BUSY, id, 0, true, new byte[0]), Prio.Urgent, null);
                return;
            }

            var s = new RespSession { Id = id, Actor = actor, Slow = slow, Heavy = heavy, LastActivity = Time.realtimeSinceStartup };
            resp[RespKey(actor, id)] = s;
            if (heavy) heavyActive++;

            string dir = store.Dir;
            BgWorker.Post(() =>
            {
                List<byte[]> chunks = BuildChunks(T_DIFF, id, dir, masks, entries, directs, null);
                MainPump.Post(() =>
                {
                    if (!resp.ContainsKey(RespKey(actor, id))) return;
                    int total = 0;
                    foreach (var ch in chunks) total += ch.Length;
                    Prio pr = total <= UrgentMaxBytes ? Prio.Urgent : (slow ? Prio.Slow : Prio.Normal);
                    EnqueueChunks(actor, chunks, pr, null);
                });
            });
        }

        // ③ PUSHWANT を受信
        private static void OnPushWantChunk(RespSession s, Parsed p, bool final)
        {
            s.LastActivity = Time.realtimeSinceStartup;
            MergeRecords(p.Records);
            foreach (var kv in p.Wants)
            {
                List<ulong> l;
                if (!s.WantedByColl.TryGetValue(kv.Key, out l)) s.WantedByColl[kv.Key] = l = new List<ulong>();
                l.AddRange(kv.Value);
            }
            if (!final) return;

            if (s.WantedByColl.Count == 0) { EndResp(s); return; }

            // ④ 欲しいと言われたレコードを集めて送る
            var store = ReplicaStore.Current;
            var send = new Dictionary<Coll, List<Rec>>();
            var tmp = new List<Rec>();
            foreach (var kv in s.WantedByColl)
            {
                var want = new HashSet<ulong>(kv.Value);
                var list = new List<Rec>();
                var buckets = new HashSet<int>();
                foreach (var h in want) buckets.Add((int)(h & 63UL));
                foreach (int b in buckets)
                {
                    tmp.Clear();
                    store[kv.Key].CopyBucket(b, tmp);
                    foreach (var r in tmp) if (want.Contains(r.KeyHash)) list.Add(r);
                }
                if (list.Count > 0) send[kv.Key] = list;
            }
            int id = s.Id, actor = s.Actor;
            bool slow = s.Slow;
            string dir = store.Dir;
            BgWorker.Post(() =>
            {
                List<byte[]> chunks = BuildChunks(T_RECORDS, id, dir, null, null, send, null);
                MainPump.Post(() =>
                {
                    if (!resp.ContainsKey(RespKey(actor, id))) return;
                    EnqueueChunks(actor, chunks, slow ? Prio.Slow : Prio.Normal, () => EndResp(s));
                });
            });
        }

        private static void EndResp(RespSession s)
        {
            if (resp.Remove(RespKey(s.Actor, s.Id)) && s.Heavy) heavyActive = Math.Max(0, heavyActive - 1);
        }

        // =========================================================
        // 受信
        // =========================================================

        private sealed class Parsed
        {
            public readonly Dictionary<Coll, ulong> Masks = new Dictionary<Coll, ulong>();
            public readonly Dictionary<Coll, List<KeyValuePair<ulong, ulong>>> Entries = new Dictionary<Coll, List<KeyValuePair<ulong, ulong>>>();
            public readonly List<KeyValuePair<Coll, Rec>> Records = new List<KeyValuePair<Coll, Rec>>();
            public readonly Dictionary<Coll, List<ulong>> Wants = new Dictionary<Coll, List<ulong>>();
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (code != EV_SESSION && code != EV_PUSH) return;
            if (!OnlineMode.IsActive) return;
            try
            {
                byte[] data = content as byte[];
                if (data == null || data.Length < 2 || data[0] != Proto)
                {
                    LogOnceVersionMismatch(data);
                    return;
                }
                if (code == EV_PUSH) { OnPush(data, senderId); return; }

                if (data.Length < 9) return;
                byte type = data[1];
                int id = BitConverter.ToInt32(data, 2);
                bool final = data[8] != 0;
                var body = new byte[data.Length - 9];
                Buffer.BlockCopy(data, 9, body, 0, body.Length);

                switch (type)
                {
                    case T_SUMMARY:
                        OnSummary(senderId, id, body);
                        break;
                    case T_BUSY:
                        if (init != null && init.Id == id && init.Actor == senderId)
                        {
                            var s = init; init = null;
                            OnInitiatorFailed(s.Slow, s.Actor, "相手が混雑中");
                        }
                        break;
                    case T_DIFF:
                    case T_RECORDS:
                        {
                            var s = init;
                            if (s == null || s.Id != id || s.Actor != senderId) return;
                            ParseAsync(body, p =>
                            {
                                if (init != s) return;
                                if (type == T_DIFF) OnDiffChunk(s, p, final);
                                else OnRecordsChunk(s, p, final);
                            });
                        }
                        break;
                    case T_PUSHWANT:
                        {
                            RespSession s;
                            if (!resp.TryGetValue(RespKey(senderId, id), out s)) return;
                            ParseAsync(body, p =>
                            {
                                if (!resp.ContainsKey(RespKey(senderId, id))) return;
                                OnPushWantChunk(s, p, final);
                            });
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[ReplicaSync] 受信処理に失敗: " + ex.Message);
            }
        }

        private static bool versionWarned;

        private static void LogOnceVersionMismatch(byte[] data)
        {
            if (versionWarned) return;
            versionWarned = true;
            LogHelper.LogWarning("[ReplicaSync] 同期手順の版が違うクライアントがいます (受信を無視します)");
        }

        // 展開・解析は別スレッド、結果の処理はメインスレッド (受信順を保つ)
        private static void ParseAsync(byte[] body, Action<Parsed> onMain)
        {
            BgWorker.Post(() =>
            {
                Parsed p = null;
                try { p = Parse(body); }
                catch (Exception ex) { LogHelper.LogWarning("[ReplicaSync] チャンクの解析に失敗: " + ex.Message); }
                if (p != null) MainPump.Post(() => onMain(p));
            });
        }

        private static Parsed Parse(byte[] gz)
        {
            var p = new Parsed();
            using (var ms = new MemoryStream(gz))
            using (var z = new GZipStream(ms, CompressionMode.Decompress))
            using (var r = new BinaryReader(z))
            {
                while (true)
                {
                    byte kind = r.ReadByte();
                    if (kind == S_END) break;
                    byte cb = r.ReadByte();
                    bool valid = Colls.IsValid(cb);
                    var c = (Coll)cb;
                    switch (kind)
                    {
                        case S_MASK:
                            {
                                ulong m = r.ReadUInt64();
                                if (valid) p.Masks[c] = m;
                            }
                            break;
                        case S_ENTRIES:
                            {
                                int n = r.ReadInt32();
                                var l = new List<KeyValuePair<ulong, ulong>>(n);
                                for (int i = 0; i < n; i++) l.Add(new KeyValuePair<ulong, ulong>(r.ReadUInt64(), r.ReadUInt64()));
                                if (valid) p.Entries[c] = l;
                            }
                            break;
                        case S_RECORDS:
                            {
                                int n = r.ReadInt32();
                                for (int i = 0; i < n; i++)
                                {
                                    var rec = Rec.Read(r);
                                    if (valid) p.Records.Add(new KeyValuePair<Coll, Rec>(c, rec));
                                }
                            }
                            break;
                        case S_WANT:
                            {
                                int n = r.ReadInt32();
                                var l = new List<ulong>(n);
                                for (int i = 0; i < n; i++) l.Add(r.ReadUInt64());
                                if (valid) p.Wants[c] = l;
                            }
                            break;
                        default:
                            throw new InvalidDataException("unknown section " + kind);
                    }
                }
            }
            return p;
        }

        // 受け取ったレコードをストアへ (1ジョブ 50 件ずつに分けてフレームをまたぐ)
        private static void MergeRecords(List<KeyValuePair<Coll, Rec>> recs)
        {
            if (recs == null || recs.Count == 0) return;
            const int Slice = 50;
            for (int start = 0; start < recs.Count; start += Slice)
            {
                int s0 = start;
                MainPump.Post(() =>
                {
                    var store = ReplicaStore.Current;
                    int end = Math.Min(recs.Count, s0 + Slice);
                    for (int i = s0; i < end; i++) store.Apply(recs[i].Key, recs[i].Value);
                });
            }
        }

        // =========================================================
        // 符号化 (別スレッド)
        // =========================================================

        private static byte[] Header(byte type, int id, ushort seq, bool final, byte[] body)
        {
            var b = new byte[9 + body.Length];
            b[0] = Proto;
            b[1] = type;
            Buffer.BlockCopy(BitConverter.GetBytes(id), 0, b, 2, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, b, 6, 2);
            b[8] = final ? (byte)1 : (byte)0;
            Buffer.BlockCopy(body, 0, b, 9, body.Length);
            return b;
        }

        // セクション群を圧縮前 ChunkRawBytes ごとのチャンクに分けて圧縮する。最後のチャンクに final を立てる
        // dir: 複製の保存先 (マイホームの中身をファイルから詰めるため)
        private static List<byte[]> BuildChunks(byte type, int id, string dir,
            Dictionary<Coll, ulong> masks,
            Dictionary<Coll, List<KeyValuePair<ulong, ulong>>> entries,
            Dictionary<Coll, List<Rec>> records,
            Dictionary<Coll, List<ulong>> wants)
        {
            // マイホームはメモリに見出ししか無いので、送る直前にファイルから中身を詰める (この関数は別スレッドで動く)
            List<Rec> homes;
            if (records != null && records.TryGetValue(Coll.Home, out homes))
                records[Coll.Home] = HomeBlobs.Hydrate(dir, homes);

            var bodies = new List<byte[]>();
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);

            Action flush = () =>
            {
                w.Write(S_END);
                w.Flush();
                bodies.Add(Gzip(ms.ToArray()));
                ms.SetLength(0);
            };

            if (masks != null)
                foreach (var kv in masks) { w.Write(S_MASK); w.Write((byte)kv.Key); w.Write(kv.Value); }

            if (entries != null)
            {
                foreach (var kv in entries)
                {
                    int i = 0;
                    while (i < kv.Value.Count)
                    {
                        int room = Math.Max(64, (ChunkRawBytes - (int)ms.Length) / 16);
                        int n = Math.Min(room, kv.Value.Count - i);
                        w.Write(S_ENTRIES); w.Write((byte)kv.Key); w.Write(n);
                        for (int k = 0; k < n; k++) { w.Write(kv.Value[i + k].Key); w.Write(kv.Value[i + k].Value); }
                        i += n;
                        if (ms.Length >= ChunkRawBytes) flush();
                    }
                }
            }

            if (wants != null)
            {
                foreach (var kv in wants)
                {
                    w.Write(S_WANT); w.Write((byte)kv.Key); w.Write(kv.Value.Count);
                    foreach (var h in kv.Value) w.Write(h);
                    if (ms.Length >= ChunkRawBytes) flush();
                }
            }

            if (records != null)
            {
                foreach (var kv in records)
                {
                    int i = 0;
                    while (i < kv.Value.Count)
                    {
                        // 1セクション内の件数を先に書くため、収まる分を数えてから書く
                        int n = 0;
                        long size = ms.Length + 6;
                        while (i + n < kv.Value.Count && (n == 0 || size + kv.Value[i + n].ApproxSize <= ChunkRawBytes))
                        {
                            size += kv.Value[i + n].ApproxSize;
                            n++;
                        }
                        w.Write(S_RECORDS); w.Write((byte)kv.Key); w.Write(n);
                        for (int k = 0; k < n; k++) kv.Value[i + k].Write(w);
                        i += n;
                        if (ms.Length >= ChunkRawBytes) flush();
                    }
                }
            }

            if (ms.Length > 0 || bodies.Count == 0) flush();

            var chunks = new List<byte[]>(bodies.Count);
            for (int i = 0; i < bodies.Count; i++)
                chunks.Add(Header(type, id, (ushort)i, i == bodies.Count - 1, bodies[i]));
            return chunks;
        }

        private static byte[] Gzip(byte[] raw)
        {
            using (var ms = new MemoryStream())
            {
                using (var z = new GZipStream(ms, CompressionMode.Compress, true)) z.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
        }

        // =========================================================
        // 即時配信 (5.4): 自分のデータを変えたら同室の全員へ1件
        // =========================================================

        internal static void Push(Coll c, Rec r) { PushInternal(c, r, RaiseEventOptions.Default); }

        // 1人だけへ送る (自分の家に入ってきた訪問者へ内装を渡す等)
        internal static void PushTo(int actor, Coll c, Rec r)
        {
            PushInternal(c, r, new RaiseEventOptions { TargetActors = new[] { actor } });
        }

        private static void PushInternal(Coll c, Rec r, RaiseEventOptions opts)
        {
            try
            {
                if (r == null || !OnlineMode.IsActive || !PhotonNetwork.inRoom) return;
                var ms = new MemoryStream();
                var w = new BinaryWriter(ms);
                w.Write(Proto);
                w.Write((byte)c);
                r.Write(w);
                PhotonNetwork.RaiseEvent(EV_PUSH, ms.ToArray(), true, opts);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[ReplicaSync] 即時配信に失敗: " + ex.Message);
            }
        }

        private static void OnPush(byte[] data, int senderId)
        {
            var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
            byte cb = r.ReadByte();
            if (!Colls.IsValid(cb)) return;
            var c = (Coll)cb;
            Rec rec = Rec.Read(r);

            // 送信者の本人性: 自分のレコードしか配れない (ギルドは現マスターの譲渡・解散も可)
            string sender = SenderUserId(senderId);
            if (sender == null) return;
            bool ok = rec.Owner == sender;
            if (!ok && c == Coll.Guild)
            {
                Rec cur = ReplicaStore.Current.Get(c, rec.Key);
                ok = cur != null && cur.Owner == sender;
            }
            if (!ok)
            {
                LogHelper.LogWarning("[ReplicaSync] 持ち主でない送信者 '" + sender + "' の配信を拒否: " + Colls.FileName(c) + "/" + rec.Key);
                return;
            }
            ReplicaStore.Current.Apply(c, rec);
        }

        private static string SenderUserId(int actor)
        {
            var list = PhotonNetwork.playerList;
            if (list == null) return null;
            foreach (var p in list) if (p != null && p.ID == actor) return p.NickName;
            return null;
        }

        // =========================================================
        // 送信キュー (5.6 / 7章): 緊急 → 通常 → 低速 の順。合計 32KB/秒、低速は 16KB/秒
        // =========================================================

        private enum Prio { Urgent = 0, Normal = 1, Slow = 2 }

        private sealed class Out
        {
            public int Actor;
            public byte[] Data;
            public Action OnSent;
        }

        private static readonly Queue<Out>[] queues = { new Queue<Out>(), new Queue<Out>(), new Queue<Out>() };
        private const float BucketCap = 32 * 1024f, BucketRate = 32 * 1024f;
        private const float SlowCap = 16 * 1024f, SlowRate = 16 * 1024f;
        private static float tokens = BucketCap, slowTokens = SlowCap;
        private static float lastRefill;

        private static void Enqueue(int actor, byte[] data, Prio prio, Action onSent)
        {
            queues[(int)prio].Enqueue(new Out { Actor = actor, Data = data, OnSent = onSent });
        }

        private static void EnqueueChunks(int actor, List<byte[]> chunks, Prio prio, Action onLastSent)
        {
            for (int i = 0; i < chunks.Count; i++)
                Enqueue(actor, chunks[i], prio, i == chunks.Count - 1 ? onLastSent : null);
        }

        private static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            float dt = Mathf.Clamp(now - lastRefill, 0f, 1f);
            lastRefill = now;
            tokens = Mathf.Min(BucketCap, tokens + BucketRate * dt);
            slowTokens = Mathf.Min(SlowCap, slowTokens + SlowRate * dt);

            CheckTimeouts(now);
            if (retryAt > 0 && now >= retryAt && init == null)
            {
                retryAt = -1f;
                ChooseAndStart(false);
            }

            if (!PhotonNetwork.inRoom)
            {
                for (int i = 0; i < queues.Length; i++) queues[i].Clear();
                return;
            }

            // 緊急 (小さい要約・BUSY): ゲートを通さない。1フレーム数件まで
            for (int i = 0; i < 4 && queues[0].Count > 0; i++) Send(queues[0].Dequeue(), false);

            if ((queues[1].Count == 0 && queues[2].Count == 0) || !SyncGate.CanSendNow()) return;

            // 通常 → 低速の順に、1フレーム1チャンクまで
            if (queues[1].Count > 0)
            {
                var o = queues[1].Peek();
                if (tokens >= Math.Min(o.Data.Length, BucketCap)) { queues[1].Dequeue(); Send(o, false); }
                return;
            }
            var so = queues[2].Peek();
            float need = Math.Min(so.Data.Length, SlowCap);
            if (tokens >= Math.Min(so.Data.Length, BucketCap) && slowTokens >= need) { queues[2].Dequeue(); Send(so, true); }
        }

        private static void Send(Out o, bool slow)
        {
            if (IsPresent(o.Actor))
            {
                var opts = new RaiseEventOptions { TargetActors = new[] { o.Actor } };
                PhotonNetwork.RaiseEvent(EV_SESSION, o.Data, true, opts);
                tokens -= o.Data.Length;
                if (slow) slowTokens -= o.Data.Length;
            }
            if (o.OnSent != null)
            {
                try { o.OnSent(); } catch (Exception ex) { LogHelper.LogError("[ReplicaSync] 送信後処理で例外: " + ex); }
            }
        }

        private static bool IsPresent(int actor)
        {
            foreach (var p in PhotonNetwork.otherPlayers) if (p != null && p.ID == actor) return true;
            return false;
        }

        // =========================================================
        // 片付け
        // =========================================================

        private static bool AnyQueuedFor(int actor)
        {
            foreach (var q in queues) foreach (var o in q) if (o.Actor == actor) return true;
            return false;
        }

        private static void CheckTimeouts(float now)
        {
            // 自分の送信がゲートで止まっている間は相手を待たせているだけなので時間切れにしない
            if (init != null && now - init.LastActivity > SessionTimeoutSec && !AnyQueuedFor(init.Actor))
            {
                var s = init; init = null;
                OnInitiatorFailed(s.Slow, s.Actor, "時間切れ");
            }
            if (resp.Count > 0)
            {
                List<RespSession> dead = null;
                foreach (var s in resp.Values)
                    if (now - s.LastActivity > SessionTimeoutSec && !AnyQueuedFor(s.Actor)) (dead ?? (dead = new List<RespSession>())).Add(s);
                if (dead != null) foreach (var s in dead) EndResp(s);
            }
        }

        // 相手が退室した
        internal static void OnPlayerLeft(int actor)
        {
            if (init != null && init.Actor == actor)
            {
                var s = init; init = null;
                OnInitiatorFailed(s.Slow, s.Actor, "相手が退室");
            }
            var dead = new List<RespSession>();
            foreach (var s in resp.Values) if (s.Actor == actor) dead.Add(s);
            foreach (var s in dead) EndResp(s);
        }

        private static void AbortAll()
        {
            init = null;
            resp.Clear();
            heavyActive = 0;
            for (int i = 0; i < queues.Length; i++) queues[i].Clear();
        }
    }
}
