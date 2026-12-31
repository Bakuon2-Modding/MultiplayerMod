using System;
using BakuonOfflinePatch;
using HarmonyLib;

namespace PrivateServerMod
{
    // ==========================================
    // マイホーム内装の共有パッチ (マルチプレイ中)
    // ==========================================
    //
    // 内装はソーシャル同期 v2 の home コレクションとして複製する (HomeSync)。
    //  ・他人の家の訪問: OfflinePatch の NCMBManager_GetAnotherMyHomeMapEditData_Patch は
    //    「他人の家データは取得できません」と返すだけなので、[HarmonyPriority(Priority.High)] で先取りし、
    //    手元の複製から表示する (持ち主がオフラインでも最終同期時点の内装が見られる)。
    //  ・自分の家の保存: OfflinePatch が myroom.json へ保存した後 (Postfix) に複製へ反映して同室者へ配る。

    [HarmonyPatch(typeof(NCMBManager), "GetAnotherMyHomeMapEditData")]
    public static class NCMBManager_GetAnotherMyHomeMapEditData_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(string _userName)
        {
            if (!OnlineMode.IsActive) return true; // 純オフラインは OfflinePatch に委譲

            try
            {
                // 所有者は訪問先ルーム名から表示名で識別する (引数 _userName は ID/表示名が曖昧なため予備)。
                HomeSync.OnVisit(PhotonNetwork.room != null ? PhotonNetwork.room.Name : "", _userName);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomePatches] GetAnotherMyHomeMapEditData failed: " + ex.Message);
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(NCMBManager), "SaveEditMapData")]
    public static class NCMBManager_SaveEditMapData_Online_Patch
    {
        // OfflinePatch の Prefix (myroom.json へ保存して元メソッドを止める) の後でも Postfix は走る
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                HomeSync.OnSaved(SingletonMonoBehaviour<GameManager>.Instance);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomePatches] SaveEditMapData failed: " + ex.Message);
            }
        }
    }
}
