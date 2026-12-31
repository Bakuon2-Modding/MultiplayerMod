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
    // 全員承認の判定は各クライアントで走るため、GotoNextLoop は人数分だけ重複して届く
    // (バニラも同じ)。階の移動は GotoNextFloor の isFloorMoved ガードで1回になるが、
    // シードの加算はその手前にあるため、2回目以降は下の GotoNextLoop パッチで無視する。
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

    // 重複して届いた「次の周へ」の合図を無視する。
    // バニラは1回目で currentFloor が 0 になるため、2回目以降は加算階は増えないのに
    // シードだけ加算階ぶん余分に進む (実測: 本来 +26 が +52/+78)。すると途中参加の
    // 1周目シード逆算 (LateJoinPatches の RestoreFirstLoopRoute2Waves) が外れる。
    // currentFloor も見るのは、次の周のシーンへ移った後に遅れて届いた合図も弾くため。
    // 各自の PC で処理されるので、全員がこの修正入りである必要がある
    // (混在すると部屋主と抽選結果が食い違う)。
    [HarmonyPatch(typeof(SuteageIsekiController), "GotoNextLoop")]
    public static class SuteageIsekiController_GotoNextLoop_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(SuteageIsekiController __instance, bool ___isFloorMoved)
        {
            if (!OnlineMode.IsActive) return true; // オフライン(ソロ)はバニラのまま
            if (__instance.playerData == null) return true;
            if (!___isFloorMoved && __instance.playerData.currentFloor > 0) return true;
            LogHelper.LogInfo("[SuteageNextLoop] 重複した次周回の合図を無視しました");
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
