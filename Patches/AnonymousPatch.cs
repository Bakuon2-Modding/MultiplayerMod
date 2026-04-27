using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;

namespace BakuonPrivateServerMod
{
    // ルーム参加時: 匿名名を確定し、GameManager.playerName を書き換える。
    // 全匿名名が使用中で確保できなかった場合はユーザーに通知して接続を中止する。
    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_Anonymous_Patch
    {
        static void Postfix()
        {
            if (!AnonymousMode.IsActive) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || !PhotonNetwork.inRoom) return;

            bool ok = AnonymousMode.OnJoinedRoom(gm);
            if (ok) return;

            // すべての匿名名が使用中 → 接続を中止
            gm.ShowAlartWindow("匿名モード",
                "すべての匿名名が使用中です。\n別の名前バリエーションを追加するか、\n時間をおいてからお試しください。");

            AnonymousMode.OnDisconnected(gm);
            AnonymousMode.Deactivate();
            OnlineMode.IsActive = false;
            PhotonNetwork.Disconnect();
        }
    }

    // Photon 切断時: playerName を復元する
    [HarmonyPatch(typeof(PUNController), "OnDisconnectedFromPhoton")]
    public static class PUNController_OnDisconnectedFromPhoton_Anonymous_Patch
    {
        static void Postfix()
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                AnonymousMode.OnDisconnected(gm);
        }
    }

    // マイカード画面のアクセサリ非表示
    //   - 表示対象が匿名プレイヤー（相手が匿名なら見せない）
    //   - 自分が匿名（自分が匿名なら相手のアクセサリも見せない）
    //   - 自分自身のマイカードは常に通常表示
    // データは永続変更せず Prefix で退避 → Postfix で復元する
    [HarmonyPatch(typeof(MyCardScreenController), "ShowMyCardFront")]
    public static class MyCardScreenController_ShowMyCardFront_Anonymous_Patch
    {
        private static List<string> backupList = null;
        private static string backupUserId = null;

        static void Prefix(UserInformation userInformation)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || userInformation == null) return;
            if (userInformation.userID == gm.userID) return;

            bool targetIsAnon = AnonymousMode.IsAnonymousPlayer(userInformation.userID);
            bool selfIsAnon = AnonymousMode.IsActive;

            if (targetIsAnon || selfIsAnon)
            {
                backupList = userInformation.avaterEquipAccessoryList;
                backupUserId = userInformation.userID;
                userInformation.avaterEquipAccessoryList = new List<string>();
            }
        }

        static void Postfix(UserInformation userInformation)
        {
            if (backupUserId != null && userInformation != null && backupUserId == userInformation.userID && backupList != null)
            {
                userInformation.avaterEquipAccessoryList = backupList;
                backupList = null;
                backupUserId = null;
            }
        }
    }

    // ===== 自分のアクセサリ RPC 送信を止める =====
    //
    // 匿名者の syncMyAccessory / OnPhotonPlayerConnected が呼ぶ
    //   myPhotonView.RPC("generateAccessoryPrefab", ...)
    // だけを阻止する。ローカル表示や他の RPC 呼び出しには一切影響しない。

    // PhotonView.RPC(string, PhotonTargets, params object[]) をパッチ
    [HarmonyPatch(typeof(PhotonView), "RPC", new Type[] { typeof(string), typeof(PhotonTargets), typeof(object[]) })]
    public static class PhotonView_RPC_Targets_Anonymous_Patch
    {
        static bool Prefix(string methodName)
        {
            if (AnonymousMode.IsActive && methodName == "generateAccessoryPrefab")
                return false;
            return true;
        }
    }

    // PhotonView.RPC(string, PhotonPlayer, params object[]) をパッチ
    [HarmonyPatch(typeof(PhotonView), "RPC", new Type[] { typeof(string), typeof(PhotonPlayer), typeof(object[]) })]
    public static class PhotonView_RPC_Player_Anonymous_Patch
    {
        static bool Prefix(string methodName)
        {
            if (AnonymousMode.IsActive && methodName == "generateAccessoryPrefab")
                return false;
            return true;
        }
    }

    // ===== 他人のアクセサリを匿名者に表示しない =====
    //
    // 設定値 gm.isAccessoryEnabled を書き換える方式は、不慮のセーブ処理で値が
    // 永続化される危険があるため採用しない。代わりに表示処理そのものを乗っ取る。
    // gm.isAccessoryEnabled は一切触らないので、ユーザー本来の設定値が常に保たれる。
    [HarmonyPatch(typeof(FieldCharacterAccessoryController), "generateAccessoryPrefab")]
    public static class FieldCharacterAccessoryController_generateAccessoryPrefab_Anonymous_Patch
    {
        static bool Prefix()
        {
            if (AnonymousMode.IsActive) return false; // 受信したアクセサリを表示しない
            return true;
        }
    }

    // ===== セーブデータ保護 =====

    // OfflinePatch の SaveAllData が匿名名を ES2 に保存してしまうのを防ぐ。
    // 匿名モード中のみ、セーブ直前に gm.playerName を OriginalPlayerName に差し替え、
    // セーブ後に匿名名へ戻す。これで再起動後も本来のプレイヤー名が入力欄に出る。
    [HarmonyPatch(typeof(OfflineSaveDataManager), "SaveAllData")]
    [HarmonyPriority(Priority.First)]
    public static class OfflineSaveDataManager_SaveAllData_Anonymous_Patch
    {
        static void Prefix()
        {
            if (!AnonymousMode.IsActive) return;
            if (AnonymousMode.OriginalPlayerName == null) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                gm.playerName = AnonymousMode.OriginalPlayerName;
        }

        static void Postfix()
        {
            if (!AnonymousMode.IsActive) return;
            if (AnonymousMode.AssignedName == null) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                gm.playerName = AnonymousMode.AssignedName;
        }
    }

    // OfflinePatch の SavePlayerName が匿名中に直接呼ばれた場合も念のため保護する。
    // 匿名名が引数に渡された場合のみスキップ、本来の名前なら通す。
    [HarmonyPatch(typeof(OfflineSaveDataManager), "SavePlayerName")]
    public static class OfflineSaveDataManager_SavePlayerName_Anonymous_Patch
    {
        static bool Prefix(string name)
        {
            if (!AnonymousMode.IsActive) return true;
            if (name == AnonymousMode.AssignedName)
            {
                LogHelper.LogInfo("[AnonymousMode] SavePlayerName(匿名名) をスキップ");
                return false;
            }
            return true;
        }
    }
}
