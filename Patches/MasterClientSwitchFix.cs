using HarmonyLib;
using System;
using BakuonOfflinePatch;

namespace BakuonPrivateServerMod
{
    // ==========================================
    // ホスト退出時に全員マイホームへ飛ばされるバグの修正
    // ==========================================
    // Photon Cloud ではホスト退出時に OnMasterClientSwitched が発火する。
    // 以下の2クラスがこれを処理して StartJoinMyHome() を呼んでしまう:
    //
    // 1. MMORoomCommonController（シティ・MMOフィールド）
    //    isServerMode/isBotMode でない場合に全員をマイホームへ送る
    //
    // 2. PUNController（防衛戦 DefenseGameController が存在する場合）
    //    DefenseGameController が存在すると全員をマイホームへ送る
    //
    // オンラインMOD時はいずれもスキップして残留させる。

    [HarmonyPatch(typeof(MMORoomCommonController), "OnMasterClientSwitched")]
    public static class MMORoomCommonController_OnMasterClientSwitched_Patch
    {
        static bool Prefix(PhotonPlayer newMasterClient)
        {
            if (!OnlineMode.IsActive) return true;

            try
            {
                // 新ホストになった場合はルームを閉じない（他プレイヤーが参加できなくなるため）
                // 元コードは新ホストが room.IsVisible = false / IsOpen = false するが、
                // プライベートサーバーでは引き続き参加を受け付けたい場合はそのままにする
                if (PhotonNetwork.isMasterClient)
                {
                    // ルームは開いたままにする
                    LogHelper.LogInfo($"[MasterClientFix] MMORoomCommonController: マスタークライアント交代 → {newMasterClient.NickName}、ルーム維持");
                }
                else
                {
                    LogHelper.LogInfo($"[MasterClientFix] MMORoomCommonController: マスタークライアント交代 → {newMasterClient.NickName}、残留");
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[MasterClientFix] MMORoomCommonController error: {ex}");
            }

            return false; // StartJoinMyHome() をスキップ
        }
    }

    [HarmonyPatch(typeof(PUNController), "OnMasterClientSwitched")]
    public static class PUNController_OnMasterClientSwitched_Patch
    {
        static bool Prefix(PhotonPlayer newMasterClient)
        {
            if (!OnlineMode.IsActive) return true;

            try
            {
                // isMasterClient フラグの更新だけ行い、StartJoinMyHome は呼ばない
                if ((bool)SingletonMonoBehaviour<GameManager>.Instance.myPlayerObject)
                {
                    var fc = SingletonMonoBehaviour<GameManager>.Instance.myPlayerFieldCharacterController;
                    if (fc != null)
                        fc.isMasterClient = PhotonNetwork.isMasterClient;
                }

                LogHelper.LogInfo($"[MasterClientFix] PUNController: マスタークライアント交代 → {newMasterClient.NickName}、残留");
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[MasterClientFix] PUNController error: {ex}");
            }

            return false; // DefenseGameController 判定による StartJoinMyHome をスキップ
        }
    }
}
