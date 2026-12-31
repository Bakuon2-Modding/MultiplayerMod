using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: スレッド分担 (設計書 7章)
    //
    // BgWorker  … 優先度 BelowNormal の専用スレッド1本。圧縮・展開・符号化・ディスク書き込み・暗号処理。
    //             Unity API (JsonUtility 含む) はここでは使わない。
    // MainPump  … 別スレッドの結果をメインスレッドで受け取る窓口。1フレームの持ち時間 (2ms) を超えたら
    //             次のフレームへ回し、HitchMonitor が重いと判定したフレームは何もしない。
    // ==========================================
    internal static class BgWorker
    {
        private static readonly BlockingCollection<Action> queue = new BlockingCollection<Action>();
        private static Thread thread;
        private static readonly object startLock = new object();

        internal static void Post(Action job)
        {
            if (job == null) return;
            EnsureStarted();
            queue.Add(job);
        }

        // 終了時など、投入済みの仕事が終わるのを待つ (最大 timeoutMs)
        internal static void Drain(int timeoutMs)
        {
            if (thread == null) return;
            var done = new ManualResetEvent(false);
            queue.Add(() => done.Set());
            done.WaitOne(timeoutMs);
        }

        private static void EnsureStarted()
        {
            if (thread != null) return;
            lock (startLock)
            {
                if (thread != null) return;
                thread = new Thread(Run)
                {
                    IsBackground = true,
                    Priority = System.Threading.ThreadPriority.BelowNormal,
                    Name = "PrivateServerMod.SocialSync"
                };
                thread.Start();
            }
        }

        private static void Run()
        {
            foreach (var job in queue.GetConsumingEnumerable())
            {
                try { job(); }
                catch (Exception ex) { LogHelper.LogError("[SocialSync] 別スレッドの処理で例外: " + ex); }
            }
        }
    }

    internal class MainPump : MonoBehaviour
    {
        private static readonly ConcurrentQueue<Action> queue = new ConcurrentQueue<Action>();
        private static MainPump instance;
        private const double BudgetMs = 2.0;
        private readonly Stopwatch sw = new Stopwatch();

        // 毎フレーム呼ばれる処理 (送信キューの送出など)
        internal static event Action Tick;

        internal static void Ensure()
        {
            if (instance != null) return;
            var go = new GameObject("PrivateServerMod_SocialSync");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<MainPump>();
        }

        // 別スレッドからメインスレッドへ仕事を渡す
        internal static void Post(Action job)
        {
            if (job != null) queue.Enqueue(job);
        }

        private void Update()
        {
            FrameLoad.Sample(Time.unscaledDeltaTime);

            try { if (Tick != null) Tick(); }
            catch (Exception ex) { LogHelper.LogError("[SocialSync] Tick で例外: " + ex); }

            if (queue.IsEmpty) return;

            // 重いフレームでも最低1件は進める (常時フレームレートが低い PC で永久に止まらないように)。
            // 軽いフレームでは持ち時間いっぱいまで処理する
            bool heavy = FrameLoad.IsHeavyNow;
            sw.Reset();
            sw.Start();
            Action job;
            do
            {
                if (!queue.TryDequeue(out job)) break;
                try { job(); }
                catch (Exception ex) { LogHelper.LogError("[SocialSync] メインスレッドの処理で例外: " + ex); }
            }
            while (!heavy && sw.Elapsed.TotalMilliseconds < BudgetMs);
            sw.Stop();
        }
    }

    // フレームの重さを「その PC の平常時」と比べて判定する。
    // OfflinePatch の HitchMonitor.IsFrameLight は 37.5ms 固定 (約27fps) のため、
    // 常時それより遅い PC では永久に「重い」になり同期が進まなくなる。ここでは移動平均との比で見る。
    internal static class FrameLoad
    {
        private static float avg = 1f / 60f;
        private static float last = 1f / 60f;

        internal static void Sample(float dt)
        {
            last = dt;
            // 突発的な長いフレーム (ロード等) で平常値が跳ね上がらないよう上限を付けて追従する
            float clamped = Mathf.Min(dt, avg * 3f);
            avg = avg * 0.95f + clamped * 0.05f;
        }

        // 平常時の 1.5 倍 + 4ms を超えたら「重いフレーム」
        internal static bool IsHeavyNow { get { return last > avg * 1.5f + 0.004f; } }
    }
}
