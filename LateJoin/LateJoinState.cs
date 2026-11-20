using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace PrivateServerMod
{
    // ステアゲ遺跡マルチ「途中参加」で共有する軽量データ。
    // ルーム一覧の RoomInfo 配信 (空きスロット添字7) に載せたマーカーを
    // 受信側でパースしてここに蓄積する (バニラの RoomData はスロット7を無視する)。
    internal class LateJoinRoomInfo
    {
        public string roomNameFull = "";   // ":gameVersion" 付きの Photon ルーム名
        public string passHash = "";       // "" = パスワードなし
        public int floor;                  // playerData.currentFloor (生値)
        public int displayFloor;           // currentFloor + appendSuteageFloor (表示用)
        public int stateIndex;             // SuteageIsekiController.currentStateIndex
        public string sceneName = "";
        public int seed;
        public string dungeonName = "";
        public int goalID;
        public int append;
        public bool isBoss; // 現在フロアがボスフロアか (戦闘中の合流可否判定に使う)
        public int currentPlayers;
        public int maxPlayers;
        public string ownerPlayerName = "";
        public float lastSeenRealtime;
    }

    internal static class LateJoinState
    {
        // ---- Photon Room CustomProperties のキー ----
        // (MyCardBroadcast の "Bk*" は Player プロパティなので衝突しない)
        internal const string PropAllow   = "BkLJAllow";   // string "1"/"0"
        internal const string PropPass    = "BkLJPass";    // string SHA1 hex or ""
        internal const string PropFloor   = "BkLJFloor";   // int  現在フロア (生値)
        internal const string PropGoal    = "BkLJGoal";    // int  currentSelectGoalID
        internal const string PropAppend  = "BkLJAppend";  // int  appendSuteageFloor (周回)
        internal const string PropSeed    = "BkLJSeed";    // int  currentSuteageSeed
        internal const string PropDungeon = "BkLJDungeon"; // string ダンジョンマスタのResourcesパス

        // ---- ホスト側 (ゲーム開始ダイアログの結果) ----
        internal static bool HostAllow;
        internal static string HostPassHash = "";
        // GotoNextScene をダイアログ確定後に再入させるための一回限りの素通しフラグ
        internal static bool StartConfirmed;

        // ---- 参加側 (合流時のシーンロード後補正) ----
        internal static bool PendingActive;
        internal static int PendingFloor;
        internal static int PendingGoalID;
        // 抽選データを持たない新規合流 (切断復帰のアイテム温存ではない)。
        // 周回中なら扉ID1側の敵リストを1周目の値へ復元する判定に使う。
        internal static bool PendingFresh;

        // 観測した「プレイ中(途中参加可)」ルームのレジストリ (key = roomNameFull)
        internal static readonly Dictionary<string, LateJoinRoomInfo> Registry =
            new Dictionary<string, LateJoinRoomInfo>();

        // ---- アイテム温存復帰の判定用: 手元の遺跡データを作ったルーム ----
        // 復帰 (アイテム温存) は「同じルームへ戻る」場合に限る。ダンジョンマスタ名だけで
        // 判定すると、別ルーム (例: バニラ遺跡 ⇔ Bakuon2Plus カスタムダンジョン。どちらも
        // FirstDungeon) の手持ちを持ち込めてしまうため。アプリ再起動後の復帰にも使うので PlayerPrefs に保存。
        private const string PrefLastRunRoom = "BkLJLastRunRoom";

        internal static string LastRunRoom
        {
            get { return UnityEngine.PlayerPrefs.GetString(PrefLastRunRoom, ""); }
        }

        internal static void RecordRunRoom(string roomNameFull)
        {
            if (string.IsNullOrEmpty(roomNameFull) || roomNameFull == LastRunRoom) return;
            UnityEngine.PlayerPrefs.SetString(PrefLastRunRoom, roomNameFull);
            UnityEngine.PlayerPrefs.Save();
        }

        internal static LateJoinRoomInfo FindByStrippedName(string strippedName, string gameVersion)
        {
            foreach (KeyValuePair<string, LateJoinRoomInfo> kv in Registry)
            {
                if (kv.Key.Replace(":" + gameVersion, "") == strippedName) return kv.Value;
            }
            return null;
        }

        internal static void PruneRegistry(float now)
        {
            List<string> dead = null;
            foreach (KeyValuePair<string, LateJoinRoomInfo> kv in Registry)
            {
                if (now - kv.Value.lastSeenRealtime > 90f)
                {
                    if (dead == null) dead = new List<string>();
                    dead.Add(kv.Key);
                }
            }
            if (dead != null)
            {
                foreach (string k in dead) Registry.Remove(k);
            }
        }

        // ルームプロパティで途中参加が許可されているか (全クライアント共通の判定)
        internal static bool IsAllowedByRoomProps()
        {
            if (PhotonNetwork.room == null || PhotonNetwork.room.customProperties == null) return false;
            return (PhotonNetwork.room.customProperties[PropAllow] as string) == "1";
        }

        internal static string Hash(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            using (SHA1 sha = SHA1.Create())
            {
                byte[] b = sha.ComputeHash(Encoding.UTF8.GetBytes("BkLJ:" + password));
                var sb = new StringBuilder(b.Length * 2);
                for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // ---- RoomInfo 添字7 マーカー ("BKLJ1|k=v|k=v|...") ----

        internal static string BuildMarker(string passHash, int floor, int displayFloor, int stateIndex,
            string sceneName, int seed, string dungeonName, int goalID, int append, bool isBoss)
        {
            var sb = new StringBuilder();
            sb.Append("BKLJ1");
            sb.Append("|p=").Append(passHash ?? "");
            sb.Append("|f=").Append(floor);
            sb.Append("|d=").Append(displayFloor);
            sb.Append("|st=").Append(stateIndex);
            sb.Append("|sc=").Append(sceneName ?? "");
            sb.Append("|sd=").Append(seed);
            sb.Append("|dg=").Append(dungeonName ?? "");
            sb.Append("|g=").Append(goalID);
            sb.Append("|a=").Append(append);
            sb.Append("|b=").Append(isBoss ? 1 : 0);
            return sb.ToString();
        }

        internal static bool TryParseMarker(string marker, LateJoinRoomInfo info)
        {
            if (string.IsNullOrEmpty(marker) || !marker.StartsWith("BKLJ1|")) return false;
            string[] parts = marker.Split('|');
            for (int i = 1; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                if (eq <= 0) continue;
                string key = parts[i].Substring(0, eq);
                string val = parts[i].Substring(eq + 1);
                switch (key)
                {
                    case "p": info.passHash = val; break;
                    case "f": int.TryParse(val, out info.floor); break;
                    case "d": int.TryParse(val, out info.displayFloor); break;
                    case "st": int.TryParse(val, out info.stateIndex); break;
                    case "sc": info.sceneName = val; break;
                    case "sd": int.TryParse(val, out info.seed); break;
                    case "dg": info.dungeonName = val; break;
                    case "g": int.TryParse(val, out info.goalID); break;
                    case "a": int.TryParse(val, out info.append); break;
                    case "b": info.isBoss = val == "1"; break;
                }
            }
            return true;
        }
    }
}
