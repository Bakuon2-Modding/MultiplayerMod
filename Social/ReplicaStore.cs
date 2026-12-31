using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 複製ストア (設計書 3〜5章)
    //
    // 1サーバー (= SocialStore の名前空間キー) ごとに、6つのコレクションを持つ。
    // 各コレクションは key のハッシュで 64 個のバケツに分け、バケツごとに
    // 「全レコードの指紋の XOR」と件数を差分で維持する (= 要約は常に手元にあり計算コストなし)。
    //
    // メインスレッド専用。別スレッドへは Rec (不変) の参照リストを渡す。
    // 保存はデバウンス (5秒) し、書き出しは BgWorker で行う。
    // ==========================================
    internal sealed class ReplicaCollection
    {
        internal readonly Coll Id;
        private readonly Dictionary<string, Rec>[] buckets = new Dictionary<string, Rec>[64];
        internal readonly ulong[] Xor = new ulong[64];
        internal int Count { get; private set; }

        // 変更のたびに増える (要約の指紋キャッシュ・保存の要否に使う)
        internal int ChangeSerial { get; private set; }

        internal ReplicaCollection(Coll id)
        {
            Id = id;
            for (int i = 0; i < 64; i++) buckets[i] = new Dictionary<string, Rec>();
        }

        internal Rec Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            Rec r;
            return buckets[(int)(Hash64.Of(key) & 63UL)].TryGetValue(key, out r) ? r : null;
        }

        internal int BucketCount(int b) { return buckets[b].Count; }

        internal void CopyBucket(int b, List<Rec> dst) { dst.AddRange(buckets[b].Values); }

        internal IEnumerable<Rec> All()
        {
            for (int i = 0; i < 64; i++)
                foreach (var r in buckets[i].Values) yield return r;
        }

        internal List<Rec> Snapshot()
        {
            var l = new List<Rec>(Count);
            for (int i = 0; i < 64; i++) l.AddRange(buckets[i].Values);
            return l;
        }

        // 置き換え (判定は呼び出し側)。古いものを返す
        internal Rec Put(Rec r)
        {
            var d = buckets[r.Bucket];
            Rec old;
            if (d.TryGetValue(r.Key, out old)) Xor[r.Bucket] ^= old.Fp;
            else Count++;
            d[r.Key] = r;
            Xor[r.Bucket] ^= r.Fp;
            ChangeSerial++;
            return old;
        }

        internal bool Remove(string key)
        {
            int b = (int)(Hash64.Of(key) & 63UL);
            Rec old;
            if (!buckets[b].TryGetValue(key, out old)) return false;
            buckets[b].Remove(key);
            Xor[b] ^= old.Fp;
            Count--;
            ChangeSerial++;
            return true;
        }

        // コレクション全体の指紋 (BkDig 用。全員一致なら同期不要)
        internal ulong Digest()
        {
            ulong h = 1469598103934665603UL;
            for (int i = 0; i < 64; i++) h = Hash64.Mix(h, Xor[i]);
            return Hash64.Final(h);
        }
    }

    // マージ規則と受け入れ条件 (全 PC で同じ結論になる決定的な規則)
    internal static class RecRules
    {
        // 未来の版の許容幅。版を上げるのは本人だけなので、時計が進んでいる人の版が未来でも困るのは本人だけ。
        // 厳しくすると「PC の時計が少し進んでいる人」のデータが全員に拒否されてしまうため、1日まで許す
        // (それ以上は壊れた値・捏造とみなして受け取らない)
        private const long FutureToleranceMs = 24 * 60 * 60 * 1000L;
        internal const long TombstoneRetentionMs = 90L * 24 * 60 * 60 * 1000;

        // incoming が current を置き換えるべきか
        internal static bool IsNewer(Coll c, Rec cur, Rec inc)
        {
            if (cur == null) return true;
            if (c == Coll.Guild && cur.Tag != inc.Tag) return GuildIncarnationWins(cur, inc);
            if (inc.Version != cur.Version) return inc.Version > cur.Version;
            if (inc.Deleted != cur.Deleted) return inc.Deleted;
            // 同じ版で中身が違う (通常は起きない) ときの決定的な決め方。
            // マイホームはメモリに中身を持たない (tag = 中身のハッシュ) ので tag を先に比べる
            int t = string.CompareOrdinal(inc.Tag, cur.Tag);
            if (t != 0) return t > 0;
            return string.CompareOrdinal(inc.Payload, cur.Payload) > 0;
        }

        // 同名ギルドの別の「代」どうし: 作成時刻が早い方、同時なら作成者 userID の小さい方。
        // ただし解散済みの代より後に作られた代は、解散済みに勝つ (解散後の作り直し)。
        private static bool GuildIncarnationWins(Rec cur, Rec inc)
        {
            long curCreated, incCreated;
            string curCreator, incCreator;
            ParseGuildTag(cur.Tag, out curCreated, out curCreator);
            ParseGuildTag(inc.Tag, out incCreated, out incCreator);
            if (cur.Deleted && incCreated > cur.Version) return true;
            if (inc.Deleted && curCreated > inc.Version) return false;
            if (incCreated != curCreated) return incCreated < curCreated;
            return string.CompareOrdinal(incCreator, curCreator) < 0;
        }

        internal static void ParseGuildTag(string tag, out long created, out string creator)
        {
            created = 0; creator = "";
            if (string.IsNullOrEmpty(tag)) return;
            int i = tag.IndexOf('|');
            string a = i >= 0 ? tag.Substring(0, i) : tag;
            creator = i >= 0 ? tag.Substring(i + 1) : "";
            long.TryParse(a, out created);
        }

        // 受信レコードを受け入れてよいか (形式・本人性・未来打刻・期限切れ削除印)
        internal static bool Acceptable(Coll c, Rec r, long nowMs)
        {
            if (r == null || string.IsNullOrEmpty(r.Key) || string.IsNullOrEmpty(r.Owner)) return false;
            if (r.Version > nowMs + FutureToleranceMs) return false;
            if (r.Deleted && r.Version < nowMs - TombstoneRetentionMs) return false;
            switch (c)
            {
                case Coll.Card:
                case Coll.Presence:
                case Coll.PubKey:
                case Coll.Home:
                    return r.Key == r.Owner;
                case Coll.MailState:
                    return r.Key.EndsWith("/" + r.Owner, StringComparison.Ordinal);
            }
            return true;
        }
    }

    internal sealed class ReplicaStore
    {
        // ---- 名前空間 (= 接続先サーバー) ごとのインスタンス ----
        private static ReplicaStore current;

        internal static ReplicaStore Current
        {
            get
            {
                string ns = SocialStore.GetCurrentNamespaceKey();
                if (current == null || current.Namespace != ns)
                {
                    if (current != null) current.FlushNow(true);
                    current = new ReplicaStore(ns);
                    current.Load();
                }
                return current;
            }
        }

        // ---- 先読み: ファイルの読み込み・解析を別スレッドで済ませておく ----
        // (プラグイン起動時に呼ぶ。接続して最初に使うときはメインスレッドで表へ入れるだけになる)
        private static string preNs;
        private static System.Threading.ManualResetEvent preDone;
        private static List<Rec>[] preData;

        internal static void Preload()
        {
            try
            {
                string ns = SocialStore.GetCurrentNamespaceKey();
                if ((current != null && current.Namespace == ns) || preNs == ns) return;
                preNs = ns;
                var done = new System.Threading.ManualResetEvent(false);
                preDone = done;
                preData = null;
                string dir = DirOf(ns);
                BgWorker.Post(() =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try { preData = ParseAll(dir); }
                    finally { done.Set(); }
                    LogHelper.LogInfo("[ReplicaStore] 先読み完了 " + ns + " (" + sw.ElapsedMilliseconds + "ms, 別スレッド)");
                });
            }
            catch (Exception ex) { LogHelper.LogWarning("[ReplicaStore] 先読みの開始に失敗: " + ex.Message); }
        }

        // 読み込み済みのときだけ書き出す (終了時に新たな読み込み・移行を走らせない)
        internal static void FlushIfLoaded(bool sync)
        {
            if (current != null) current.FlushNow(sync);
        }

        // 変更通知 (メインスレッド): (コレクション, 旧, 新)
        internal static event Action<Coll, Rec, Rec> Changed;

        internal readonly string Namespace;
        private readonly ReplicaCollection[] colls = new ReplicaCollection[Colls.Count];
        private readonly bool[] dirty = new bool[Colls.Count];
        private float lastSaveTime = -999f;
        private bool saveScheduled;
        private const float SaveIntervalSec = 5f;

        private ReplicaStore(string ns)
        {
            Namespace = ns;
            for (int i = 0; i < Colls.Count; i++) colls[i] = new ReplicaCollection((Coll)i);
        }

        internal ReplicaCollection this[Coll c] { get { return colls[(int)c]; } }

        internal Rec Get(Coll c, string key) { return colls[(int)c].Get(key); }

        // レコードを取り込む。置き換えたら true (変更通知あり)
        internal bool Apply(Coll c, Rec r)
        {
            if (!RecRules.Acceptable(c, r, Clock.NowMs())) return false;
            // マイホームは tag = 中身のハッシュ (メモリに中身を持たないので、ここで一致を保証する)
            if (c == Coll.Home && !r.Deleted && r.Tag != HomeBlobs.Tag(r.Payload)) return false;
            var col = colls[(int)c];
            Rec cur = col.Get(r.Key);
            if (!RecRules.IsNewer(c, cur, r)) return false;

            // 件数上限に達していて、手元の最古より古い新規は受け取らない (受け取ってもすぐ破棄されるため)
            if (cur == null && col.Count >= Colls.Cap(c) && IsOlderThanAll(col, r)) return false;

            Rec old = col.Put(Stored(c, r));
            MarkDirty(c);
            if (col.Count > Colls.Cap(c)) Prune(c);
            try { if (Changed != null) Changed(c, old, r); }
            catch (Exception ex) { LogHelper.LogError("[ReplicaStore] 変更通知で例外: " + ex); }
            return true;
        }

        // 本人が自分のレコードを書き換える (version は max(前回+1, 現在時刻))。
        // 戻り値は中身付きのレコード (即時配信にそのまま使える)
        // minVersion: 版をこれ以上にする (ギルド追放後の再加入で、追放時刻より新しい版にするため)
        internal Rec WriteOwn(Coll c, string key, string owner, bool deleted, string tag, string payload, long minVersion = 0)
        {
            Rec cur = Get(c, key);
            bool mustBump = cur != null && minVersion > cur.Version;
            if (!mustBump && cur != null && !cur.Deleted && !deleted && cur.Owner == owner && cur.Tag == (tag ?? "")
                && (c == Coll.Home || cur.Payload == (payload ?? "")))
                return cur; // 内容が同じなら版を上げない (マイホームは tag = 中身のハッシュで比べる)
            long ver = Math.Max(Clock.NextVersion(cur != null ? cur.Version : 0), minVersion);
            var r = new Rec(key, owner, ver, deleted, tag, payload);
            colls[(int)c].Put(Stored(c, r));
            MarkDirty(c);
            try { if (Changed != null) Changed(c, cur, r); }
            catch (Exception ex) { LogHelper.LogError("[ReplicaStore] 変更通知で例外: " + ex); }
            return r;
        }

        // ストアに入れる形: マイホームは中身をディスク (HomeBlobs) へ書き、メモリには見出しだけ置く
        private Rec Stored(Coll c, Rec r)
        {
            if (c != Coll.Home) return r;
            if (r.Deleted) HomeBlobs.DeleteAsync(Dir, r.Key);
            else HomeBlobs.WriteAsync(Dir, r.Key, r.Payload);
            return r.Payload.Length == 0 ? r : r.WithPayload("");
        }

        private void Removed(Coll c, string key)
        {
            if (c == Coll.Home) HomeBlobs.DeleteAsync(Dir, key);
        }

        private static bool IsOlderThanAll(ReplicaCollection col, Rec r)
        {
            foreach (var x in col.All()) if (x.Version <= r.Version) return false;
            return true;
        }

        // 破棄規則 (5.5): 期限切れの削除印と、上限超過分 (version の古い順)
        private void Prune(Coll c)
        {
            var col = colls[(int)c];
            long cutoff = Clock.NowMs() - RecRules.TombstoneRetentionMs;
            var all = col.Snapshot();
            int removed = 0;
            foreach (var r in all)
            {
                if (r.Deleted && r.Version < cutoff) { col.Remove(r.Key); Removed(c, r.Key); removed++; }
            }
            int cap = Colls.Cap(c);
            if (col.Count > cap)
            {
                all = col.Snapshot();
                all.Sort((a, b) => a.Version != b.Version ? a.Version.CompareTo(b.Version) : string.CompareOrdinal(a.Key, b.Key));
                for (int i = 0; i < all.Count && col.Count > cap; i++) { col.Remove(all[i].Key); Removed(c, all[i].Key); removed++; }
            }
            if (removed > 0)
            {
                MarkDirty(c);
                LogHelper.LogInfo("[ReplicaStore] " + Colls.FileName(c) + " を " + removed + " 件破棄 (計 " + col.Count + ")");
            }
        }

        // 要約の指紋 (BkDig): コレクションごとに16進16桁を "." で連結
        internal string DigestString()
        {
            var sb = new StringBuilder(Colls.Count * 17);
            for (int i = 0; i < Colls.Count; i++)
            {
                if (i > 0) sb.Append('.');
                sb.Append(colls[i].Digest().ToString("x16"));
            }
            return sb.ToString();
        }

        // ---- 永続化 ----

        private string dirCache;
        internal string Dir { get { return dirCache ?? (dirCache = DirOf(Namespace)); } }

        // メインスレッドで呼ぶこと (Application.persistentDataPath は Unity API)
        private static string DirOf(string ns)
        {
            string d = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            d = Path.Combine(d, "social");
            return Path.Combine(d, "v2_" + ns);
        }

        private void MarkDirty(Coll c)
        {
            dirty[(int)c] = true;
            if (saveScheduled) return;
            saveScheduled = true;
            MainPump.Ensure();
            MainPump.Tick += SaveTick;
        }

        private void SaveTick()
        {
            if (Time.realtimeSinceStartup - lastSaveTime < SaveIntervalSec) return;
            MainPump.Tick -= SaveTick;
            saveScheduled = false;
            FlushNow(false);
        }

        // 保留中の変更を書き出す。sync=true なら書き終えるまで待つ (切断・終了時)
        internal void FlushNow(bool sync)
        {
            lastSaveTime = Time.realtimeSinceStartup;
            string dir = Dir;
            for (int i = 0; i < Colls.Count; i++)
            {
                if (!dirty[i]) continue;
                dirty[i] = false;
                List<Rec> snap = colls[i].Snapshot();
                string path = Path.Combine(dir, Colls.FileName((Coll)i) + ".txt");
                BgWorker.Post(() => WriteFile(path, snap));
            }
            if (sync) BgWorker.Drain(3000);
        }

        private static void WriteFile(string path, List<Rec> recs)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                using (var w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
                {
                    w.WriteLine("BKSOC2");
                    foreach (var r in recs) w.WriteLine(r.ToLine());
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[ReplicaStore] 書き込み失敗 " + path + ": " + ex.Message);
            }
        }

        // ファイルを読んで解析する (どのスレッドからでも呼べる。Unity API を使わない)
        private static List<Rec>[] ParseAll(string dir)
        {
            var result = new List<Rec>[Colls.Count];
            long now = Clock.NowMs();
            for (int i = 0; i < Colls.Count; i++)
            {
                var c = (Coll)i;
                var map = new Dictionary<string, Rec>();
                string path = Path.Combine(dir, Colls.FileName(c) + ".txt");
                if (File.Exists(path))
                {
                    try
                    {
                        using (var rd = new StreamReader(path, Encoding.UTF8))
                        {
                            string header = rd.ReadLine();
                            if (header != "BKSOC2") throw new InvalidDataException("unknown header");
                            string line;
                            while ((line = rd.ReadLine()) != null)
                            {
                                Rec r = null;
                                try { r = Rec.FromLine(line); } catch { }
                                if (r == null || !RecRules.Acceptable(c, r, now)) continue;
                                // マイホームは中身のファイルが無ければ読まない (同期で取り直す)
                                if (c == Coll.Home && !r.Deleted && !HomeBlobs.Exists(dir, r.Key)) continue;
                                Rec cur;
                                map.TryGetValue(r.Key, out cur);
                                if (RecRules.IsNewer(c, cur, r)) map[r.Key] = r;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHelper.LogError("[ReplicaStore] 読み込み失敗 " + path + ": " + ex.Message);
                        StoreFileUtil.BackupCorruptFile(path, "[ReplicaStore]");
                    }
                }
                result[i] = new List<Rec>(map.Values);
            }
            return result;
        }

        private void Load()
        {
            string dir = Dir;
            bool existed = Directory.Exists(dir);

            // 先読み済みならその結果を使う (まだ途中なら待つ)。無ければここで読む
            List<Rec>[] data = null;
            if (preNs == Namespace && preDone != null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                preDone.WaitOne(15000);
                data = preData;
                if (sw.ElapsedMilliseconds > 5) LogHelper.LogInfo("[ReplicaStore] 先読みの完了を " + sw.ElapsedMilliseconds + "ms 待ちました");
            }
            preNs = null; preDone = null; preData = null;
            if (data == null) data = ParseAll(dir);

            int total = 0;
            for (int i = 0; i < Colls.Count; i++)
            {
                foreach (var r in data[i]) colls[i].Put(r);
                if (colls[i].Count > Colls.Cap((Coll)i)) Prune((Coll)i);
                total += colls[i].Count;
            }
            LogHelper.LogInfo("[ReplicaStore] loaded " + Namespace + " (" + total + " records"
                + ", card=" + colls[(int)Coll.Card].Count + ", guild=" + colls[(int)Coll.Guild].Count
                + ", mail=" + colls[(int)Coll.Mail].Count + ", home=" + colls[(int)Coll.Home].Count + ")");

            if (!existed || !File.Exists(Path.Combine(dir, "migrated.flag")))
            {
                try
                {
                    SocialMigration.Run(this);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "migrated.flag"), DateTime.UtcNow.ToString("o"));
                }
                catch (Exception ex) { LogHelper.LogError("[ReplicaStore] 旧データの移行に失敗: " + ex); }
            }
        }

        // 移行用: 変更通知を出さずに取り込む
        internal bool ImportQuiet(Coll c, Rec r)
        {
            if (!RecRules.Acceptable(c, r, Clock.NowMs())) return false;
            var col = colls[(int)c];
            if (!RecRules.IsNewer(c, col.Get(r.Key), r)) return false;
            col.Put(r);
            MarkDirty(c);
            return true;
        }
    }
}
