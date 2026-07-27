using System;
using BakuonOfflinePatch;
using HarmonyLib;

namespace PrivateServerMod
{
    // ==========================================
    // シティ追放提案ダイアログの固着対策 + 診断ログ (Multiplayer モード)
    // ==========================================
    //
    // 報告症状: マルチプレイ中にシティ追放提案を行うと、はい/いいえ/× の
    // どれを押してもダイアログが閉じない。
    //
    // GameManager.OpenYesNoDialog はコルーチンで、ボタンクリック後に
    // delegateOnClickYesNoDialog (= EnterKickPlayer) を呼んでから
    // yesNoDialog.SetActive(false) で閉じる。デリゲート内で例外が出ると
    // コルーチンがそこで死に、ダイアログが閉じず購読も消えるため
    // 以後どのボタンも反応しなくなる (報告症状と一致)。
    //
    // 特に提案者自身が MasterClient の場合、RPC("KickPlayerRPC",
    // PhotonTargets.MasterClient, ...) はクリック処理内で同期実行されるため、
    // KickPlayerRPC 内の例外がそのままコルーチンを殺す。
    //
    // 原因箇所を断定できていないため、ここでは
    //   1. EnterKickPlayer を try/catch で置換 (例外でもダイアログは必ず閉じる)
    //   2. KickPlayerRPC の例外を Finalizer で捕捉しログへ (マスター側処理の可視化)
    //   3. 各段階の診断ログ
    // を行い、次回再現時のログで真因を特定する。

    [HarmonyPatch(typeof(MenuScreenManager), "PressedKickButton")]
    public static class MenuScreenManager_PressedKickButton_Diag_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            var orc = SingletonMonoBehaviour<OnlineRoomController>.Instance;
            LogHelper.LogInfo("[KickDialog] 提案ダイアログ表示要求 (OnlineRoomController="
                + (orc != null ? "あり" : "なし")
                + ", isMasterClient=" + PhotonNetwork.isMasterClient + ")");
        }
    }

    [HarmonyPatch(typeof(MenuScreenManager), "EnterKickPlayer")]
    public static class MenuScreenManager_EnterKickPlayer_Guard_Patch
    {
        static bool Prefix(MenuScreenManager __instance, bool _result)
        {
            if (!OnlineMode.IsActive) return true;

            LogHelper.LogInfo("[KickDialog] EnterKickPlayer(" + _result + ") 対象="
                + __instance.myCardUserID);
            if (!_result) return false;

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            try
            {
                var orc = SingletonMonoBehaviour<OnlineRoomController>.Instance;
                if (orc == null)
                {
                    LogHelper.LogWarning("[KickDialog] OnlineRoomController が無いため提案を中止");
                    return false;
                }
                orc.myPhotonView.RPC("KickPlayerRPC", PhotonTargets.MasterClient,
                    0, __instance.myCardUserID, __instance.myCardPlayerName, gm.userID);
                gm.ShowAlartWindow("確認", "シティ追放提案が完了しました");
            }
            catch (Exception ex)
            {
                // 例外を握りつぶすことで OpenYesNoDialog コルーチンを生かし、
                // ダイアログが固まるのを防ぐ
                LogHelper.LogError("[KickDialog] 提案処理で例外: " + ex);
                if (gm != null)
                {
                    gm.ShowAlartWindow("確認", "シティ追放提案に失敗しました");
                }
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(OnlineRoomController), "KickPlayerRPC")]
    public static class OnlineRoomController_KickPlayerRPC_Guard_Patch
    {
        static void Prefix(int _type, string _userID)
        {
            if (!OnlineMode.IsActive) return;
            LogHelper.LogInfo("[KickDialog] KickPlayerRPC type=" + _type + " 対象=" + _userID
                + " isMasterClient=" + PhotonNetwork.isMasterClient);
        }

        static Exception Finalizer(Exception __exception)
        {
            if (!OnlineMode.IsActive) return __exception;
            if (__exception != null)
            {
                // マスター側の集計処理 (FindGameObjectsWithTag("Player") 由来の
                // NullReference 等) が疑わしい。ログに残して例外は伝播させない。
                LogHelper.LogError("[KickDialog] KickPlayerRPC で例外: " + __exception);
            }
            return null;
        }
    }
}
