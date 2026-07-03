using System;
using BakuonOfflinePatch;
using HarmonyLib;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // マイホーム内装の共有パッチ（PrivateServer モード）
    // ==========================================
    //
    // OfflinePatch の NCMBManager_GetAnotherMyHomeMapEditData_Patch は
    // 「他人の家データは取得できません」と返すだけ。PrivateServer では HomeSync を使って
    // 所有者本人へオンデマンドに内装を要求し、本人が同室に居れば描画する。
    //
    // OfflinePatch の Prefix より先に走らせるため [HarmonyPriority(Priority.High)] を付け、
    // OnlineMode 時は return false で OfflinePatch 側 (取得不可メッセージ) をスキップする。
    [HarmonyPatch(typeof(NCMBManager), "GetAnotherMyHomeMapEditData")]
    public static class NCMBManager_GetAnotherMyHomeMapEditData_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(string _userName)
        {
            if (!OnlineMode.IsActive) return true; // 純オフラインは OfflinePatch に委譲

            try
            {
                // 所有者は訪問先ルーム名から表示名で識別する (引数 _userName は ID/表示名が曖昧なため使わない)。
                string ownerName = HomeSync.ExtractOwnerName(
                    PhotonNetwork.room != null ? PhotonNetwork.room.Name : "");
                if (string.IsNullOrEmpty(ownerName)) ownerName = _userName; // 念のためのフォールバック

                SingletonMonoBehaviour<GameManager>.Instance?.ShowSystemMessage("ハウジングデータ取得開始");
                HomeSync.RequestHome(ownerName);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomePatches] GetAnotherMyHomeMapEditData failed: " + ex.Message);
            }
            return false;
        }
    }
}
