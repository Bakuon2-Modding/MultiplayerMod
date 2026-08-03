using BakuonOfflinePatch;
using HarmonyLib;
using MBakuon;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ステアゲイル遺跡 26階クリア後の「更に奥へ」全員一致縛りの緩和
    // ==========================================
    //
    // バニラの SyncAppryNextLoop は、リザルト画面のサムネイル全員が
    // 「挑戦」を承認していないと GotoNextLoop を発火しない。しかも
    // 退出済みプレイヤー (leftText 表示) も「未承認」扱いのため、
    // 1人でもマイホームに帰ると残った人は二度と継続できなくなる。
    //
    // 本パッチは判定を「退出者を除いた残存者の全員一致」に変更する:
    //   1. SyncAppryNextLoop の集計から退出済みサムネイルを除外
    //   2. 退出時 (ResultRankingThumbnailButtonController.OnPhotonPlayerDisconnected)
    //      に再判定を行い、「先に挑戦を押した後に他の人が帰った」ケースでも
    //      残存者全員一致になった時点で継続を発火させる
    //
    // GotoNextLoop → GotoNextFloor は isFloorMoved ガードで重複実行を
    // 弾くため、バニラ同様に複数クライアントが同時に RPC を送っても安全。
    // ソロは自分1人の承認で即継続 (バニラと同じ挙動) のため影響なし。

    internal static class SuteageNextLoopHelper
    {
        // 退出者を除いた残存者が全員「挑戦」を承認していれば次周回を開始する。
        public static void JudgeAndStartNextLoop(SuteageIsekiController controller)
        {
            if (controller == null || controller.myPhotonView == null) return;
            if (PhotonNetwork.room == null) return;

            int presentCount = 0;
            bool allApplied = true;
            GameObject[] array = GameObject.FindGameObjectsWithTag("ResultRankingThumbnailButton");
            for (int i = 0; i < array.Length; i++)
            {
                var thumb = array[i].GetComponent<ResultRankingThumbnailButtonController>();
                if (thumb == null) continue;
                if (thumb.leftText.gameObject.activeSelf) continue; // 退出者は判定から除外
                presentCount++;
                if (!thumb.isAppryChallenge) allApplied = false;
            }
            if (presentCount > 0 && allApplied)
            {
                LogHelper.LogInfo("[SuteageNextLoop] 残存者" + presentCount + "人が全員承認 → 次周回を開始");
                controller.myPhotonView.RPC("GotoNextLoop", PhotonTargets.All);
            }
        }
    }

    [HarmonyPatch(typeof(SuteageIsekiController), "SyncAppryNextLoop")]
    public static class SuteageIsekiController_SyncAppryNextLoop_Patch
    {
        static bool Prefix(SuteageIsekiController __instance, string _userID, string _playerName)
        {
            if (!OnlineMode.IsActive) return true; // オフライン(ソロ)はバニラのまま

            // 承認者のサムネイル表示更新 (バニラと同じ)
            GameObject[] array = GameObject.FindGameObjectsWithTag("ResultRankingThumbnailButton");
            for (int i = 0; i < array.Length; i++)
            {
                var thumb = array[i].GetComponent<ResultRankingThumbnailButtonController>();
                if (thumb != null && _userID == thumb.userID)
                {
                    thumb.isAppryChallenge = true;
                    thumb.mainText.text = "【挑戦!】" + _playerName;
                }
            }
            SuteageNextLoopHelper.JudgeAndStartNextLoop(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(ResultRankingThumbnailButtonController), "OnPhotonPlayerDisconnected")]
    public static class ResultRankingThumbnailButtonController_OnPhotonPlayerDisconnected_Patch
    {
        static void Postfix(ResultRankingThumbnailButtonController __instance, PhotonPlayer _disconnectPlayer)
        {
            if (!OnlineMode.IsActive) return;
            // 退出したのがこのサムネイルの持ち主のときだけ1回再判定する
            if (_disconnectPlayer == null || __instance.userID != _disconnectPlayer.NickName) return;

            var controller = SuteageIsekiController.Instance;
            if (controller == null) return;
            if (controller.currentState != controller.suteageIsekiState_Result) return;

            LogHelper.LogInfo("[SuteageNextLoop] " + __instance.userID + " が退出 → 残存者で継続可否を再判定");
            SuteageNextLoopHelper.JudgeAndStartNextLoop(controller);
        }
    }
}
