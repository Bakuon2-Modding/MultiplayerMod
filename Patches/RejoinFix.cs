using HarmonyLib;
using BakuonOfflinePatch;

namespace BakuonPrivateServerMod
{
    // ==========================================
    // PUNController.RejoinCurrentRoom: MMOルーム再入室の修正
    // ==========================================
    // 元のコードは MMO ルームへの再入室に joinType.JOIN を使う。
    // 一人でいる場合、LeaveRoom() でルームが空になると Photon がルームを即削除するため、
    // 削除済みルームに JOIN → Error 32758「ルームが存在しない」が発生する。
    // （複数人いる場合はルームが残るので問題ない）
    //
    // オンラインMOD時は JOIN_OR_CREATE に変更し、存在しない場合は新規作成させる。

    [HarmonyPatch(typeof(PUNController), "RejoinCurrentRoom")]
    public static class PUNController_RejoinCurrentRoom_Patch
    {
        static bool Prefix(PUNController __instance)
        {
            if (!OnlineMode.IsActive) return true;

            __instance.punReconnectDialog.SetActive(false);

            if (__instance.currentRoomName.Length < 1)
            {
                LogHelper.LogInfo("[RejoinFix] currentRoomName が空のためマイホームへ");
                __instance.StartJoinMyHome();
                return false;
            }

            __instance.joinRoomName = __instance.currentRoomName;
            __instance.loadSceneName = __instance.currentSceneName;
            __instance.joinRoomMaxPlayerCount = __instance.currentRoomMaxPlayerCount;

            if (__instance.isRejoined)
            {
                LogHelper.LogInfo("[RejoinFix] isRejoined=true のためマイホームへ");
                __instance.StartJoinMyHome();
                __instance.isRejoined = false;
                return false;
            }

            if (__instance.joinedRoomType == PUNController.roomType.MYHOME)
            {
                __instance.isRestoreMyPlayerPosition = true;
                __instance.StartJoinMyHome();
                return false;
            }

            if (__instance.joinedRoomType == PUNController.roomType.MMO)
            {
                __instance.isRestoreMyPlayerPosition = true;
                // JOIN → JOIN_OR_CREATE: 一人の場合ルームが消えても新規作成できる
                __instance.joinRoomJoinType = PUNController.joinType.JOIN_OR_CREATE;
                __instance.StartPhotonProcess();
                __instance.isRejoined = true;
                LogHelper.LogInfo("[RejoinFix] MMOルーム再入室: JOIN_OR_CREATE で再接続");
                return false;
            }

            // その他（INSTANCE, WAR 等）は元の処理に委ねる
            return true;
        }
    }
}
