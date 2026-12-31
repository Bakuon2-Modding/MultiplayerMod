using System;
using System.Reflection;
using BakuonOfflinePatch;
using HarmonyLib;
using MBakuon;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 同期ゲート (設計書 6章)
    //
    // 重い送受信 (入室時同期の ③④ と低速コレクションの転送) は、次の3つがすべて満たされる
    // ときだけ1歩進める。小さい要約 (①②) と1件の即時配信はゲートを通さない。
    //   6.1 戦闘していない (場所ではなく状態で判定)
    //   6.2 通信が詰まっていない (Photon の送信待ちキュー・ping)
    //   6.3 フレームが重くない (HitchMonitor)
    // ==========================================
    internal static class SyncGate
    {
        private const float CombatHoldSec = 10f;
        private const int MaxQueuedOutgoing = 4;

        private static float lastCombatTime = -999f;
        private static float pingBaseline = -1f;
        private static string lastReason = "";

        // 自分のキャラが被弾した/技を使った (Harmony フックから呼ぶ。時刻を書くだけ)
        internal static void MarkCombat() { lastCombatTime = Time.realtimeSinceStartup; }

        internal static bool IsOpen()
        {
            string reason = ClosedReason();
            if (reason != lastReason)
            {
                if (reason.Length > 0) LogHelper.LogInfo("[SyncGate] 同期を一時停止: " + reason);
                else if (lastReason.Length > 0) LogHelper.LogInfo("[SyncGate] 同期を再開");
                lastReason = reason;
            }
            return reason.Length == 0;
        }

        // 閉じている理由 (開いていれば空文字)
        private static string ClosedReason()
        {
            if (!PhotonNetwork.inRoom) return "ルーム外";
            // フレームの重さ (6.3) は1フレーム単位で変わるので CanSendNow で別に見る (ログに出さない)
            if (InBattleRoom()) return "バトル系のルーム";
            if (ArenaInMatch()) return "闘技場の試合中";
            if (Time.realtimeSinceStartup - lastCombatTime < CombatHoldSec) return "戦闘中";
            if (NetworkBusy()) return "通信混雑";
            return "";
        }

        // 1フレームの重さも含めた最終判定 (送信の直前に使う)
        internal static bool CanSendNow()
        {
            // フレームの重さはその PC の平常時との比で見る (固定値だと低スペック PC で永久に止まる)
            return IsOpen() && !FrameLoad.IsHeavyNow;
        }

        // ---- 6.1 戦闘判定 ----

        // バトル系のルーム: 遺跡・チームバトル・タイマン・防衛戦・ストーリー戦闘など (INSTANCE / WAR)。
        // 待合所 (MatchingRoom シーン) は戦闘なしなので除外。
        private static bool InBattleRoom()
        {
            try
            {
                var pun = SingletonMonoBehaviour<PUNController>.Instance;
                if (pun == null) return false;
                var t = pun.joinedRoomType;
                if (t != PUNController.roomType.INSTANCE && t != PUNController.roomType.WAR) return false;
                if (SceneManager.GetSceneByName("MatchingRoom").isLoaded) return false;
                return true;
            }
            catch { return false; }
        }

        private static BattleArenaController arena;
        private static int arenaSceneSerial = -1;
        private static int sceneSerial;

        internal static void OnSceneLoaded() { sceneSerial++; }

        private static bool ArenaInMatch()
        {
            try
            {
                if (arenaSceneSerial != sceneSerial)
                {
                    arenaSceneSerial = sceneSerial;
                    arena = UnityEngine.Object.FindObjectOfType<BattleArenaController>();
                }
                if (arena == null) return false;
                var s = arena.currentState;
                return s != null && (s == arena.battleArenaState_Ready || s == arena.battleArenaState_Maingame);
            }
            catch { return false; }
        }

        // ---- 6.2 通信 ----

        private static FieldInfo peerField;
        private static bool peerLookedUp;

        private static bool NetworkBusy()
        {
            try
            {
                if (!peerLookedUp)
                {
                    peerLookedUp = true;
                    peerField = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer");
                }
                var peer = peerField != null ? peerField.GetValue(null) as ExitGames.Client.Photon.PhotonPeer : null;
                if (peer != null && peer.QueuedOutgoingCommands > MaxQueuedOutgoing) return true;

                int ping = PhotonNetwork.GetPing();
                if (ping <= 0) return false;
                if (pingBaseline < 0) pingBaseline = ping;
                bool spike = ping > Math.Max(pingBaseline * 2f, pingBaseline + 100f);
                if (!spike) pingBaseline = pingBaseline * 0.95f + ping * 0.05f; // 平常時だけ基準値を追従
                return spike;
            }
            catch { return false; }
        }
    }

    // ---- 戦闘の検知フック (自分のキャラだけ。時刻を1つ書くだけの軽い処理) ----

    // 蓄積ダメージが変化した (被弾・回復)
    [HarmonyPatch(typeof(BakuonCharacterStatus), "CurrentBrawlDamage", MethodType.Setter)]
    public static class BakuonCharacterStatus_CurrentBrawlDamage_SyncGate_Patch
    {
        static void Prefix(BakuonCharacterStatus __instance, int value)
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (__instance.CurrentBrawlDamage == value) return;
                var pv = __instance.photonView;
                if (pv != null && pv.isMine) SyncGate.MarkCombat();
            }
            catch { }
        }
    }

    // 技を使った (AP 消費)
    [HarmonyPatch(typeof(BakuonCharacterStatus), "ConsumeMP")]
    public static class BakuonCharacterStatus_ConsumeMP_SyncGate_Patch
    {
        static void Postfix(BakuonCharacterStatus __instance, bool __result)
        {
            try
            {
                if (!__result || !OnlineMode.IsActive) return;
                var pv = __instance.photonView;
                if (pv != null && pv.isMine) SyncGate.MarkCombat();
            }
            catch { }
        }
    }
}
