using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;

namespace BakuonPrivateServerMod
{
    // PrivateServer 接続中、自分のマイカード公開項目を Photon の Player CustomProperties
    // に乗せて全クライアントへ配信する。他プレイヤーのカードを表示する際は
    // PhotonNetwork.playerList から NickName==userID で引き、CustomProperties から
    // UserInformation を再構築する。
    //
    // Photon Player CustomProperties は SetCustomProperties() でマージされるため、
    // AnonymousMode が使う "IsAnon" / "AnonName" などとはキーが衝突しなければ共存可能。
    // 本クラスでは "Bk" プレフィックス付きのキーのみを使用する。
    //
    // 他プレイヤーの userID と PhotonPlayer.NickName の対応は、TitleSceneManager が
    // ログイン時に PhotonNetwork.playerName = GameManager.userID と設定することで成立。
    // (匿名モード中も AnonymousMode は gm.playerName のみ書き換え、Photon NickName は
    //  触らないので NickName == userID は維持される)
    internal static class MyCardBroadcast
    {
        // Photon CustomProperties キー（短く保つことで容量節約）
        private const string KEY_SUB_NAME       = "BkSub";   // string  subPlayerName
        private const string KEY_COMMENT        = "BkCom";   // string  comment
        private const string KEY_TAP_WORD       = "BkTap";   // string  tapWord
        private const string KEY_TAP_EMOTION    = "BkEmo";   // string  tapEmotionID
        private const string KEY_AVATER_UNIT    = "BkAva";   // string  avaterUnitID
        private const string KEY_AVATER_ACC     = "BkAcc";   // string  CSV joined accessory IDs
        private const string KEY_GUILD_NAME     = "BkGld";   // string  guildName
        private const string KEY_COUNTRY        = "BkCty";   // int     countryID
        private const string KEY_PLAYER_NAME    = "BkPnm";   // string  playerName (匿名でなければ本来の名前)
        private const string KEY_FOLLOW_LIST    = "BkFol";   // string  CSV joined userIDs this player follows

        // 自分の現在の MyCard 状態（SocialStore + GameManager の合成）を Photon に公開する。
        // 失敗してもゲーム本体には影響を出さない（ログのみ）。
        internal static void PublishSelf(GameManager gm)
        {
            try
            {
                if (gm == null) return;
                if (PhotonNetwork.player == null) return;

                var card = SocialStore.Current.myCard;
                string avaterUnit = !string.IsNullOrEmpty(card.avaterUnitID)
                    ? card.avaterUnitID
                    : (gm.primaryUnitData != null
                        ? ((int)gm.primaryUnitData.unitID).ToString()
                        : "0");

                List<string> accList;
                if (card.avaterEquipAccessoryList != null && card.avaterEquipAccessoryList.Count > 0)
                {
                    accList = card.avaterEquipAccessoryList;
                }
                else if (gm.primaryUnitData != null && gm.primaryUnitData.equipAccessoryList != null)
                {
                    accList = gm.primaryUnitData.equipAccessoryList;
                }
                else
                {
                    accList = new List<string>();
                }

                var props = new Hashtable();
                props[KEY_SUB_NAME]    = card.subPlayerName ?? "";
                props[KEY_COMMENT]     = card.comment ?? "";
                props[KEY_TAP_WORD]    = card.tapWord ?? "";
                props[KEY_TAP_EMOTION] = string.IsNullOrEmpty(card.tapEmotionID) ? "0" : card.tapEmotionID;
                props[KEY_AVATER_UNIT] = avaterUnit;
                props[KEY_AVATER_ACC]  = string.Join(",", accList.ToArray());
                props[KEY_GUILD_NAME]  = gm.myGuildName ?? "";
                props[KEY_COUNTRY]     = gm.myCountry;
                props[KEY_PLAYER_NAME] = gm.playerName ?? "";
                // 自分がフォローしているプレイヤーのリストを公開する。
                // 他クライアントが「自分のフォロワー」を知る (= 誰が自分をフォローしているか)
                // ためには、ルーム内の各プレイヤーの followList を走査して自分の userID が
                // 含まれているか調べる必要がある。
                List<string> follows = gm.followList ?? new List<string>();
                props[KEY_FOLLOW_LIST] = string.Join(",", follows.ToArray());

                PhotonNetwork.player.SetCustomProperties(props);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MyCardBroadcast] PublishSelf failed: " + ex.Message);
            }
        }

        // userID (= PhotonPlayer.NickName) が示す他プレイヤーの CustomProperties から
        // UserInformation を再構築する。見つからなければ null を返す。
        internal static UserInformation TryReadFor(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return null;
            if (PhotonNetwork.playerList == null) return null;

            try
            {
                foreach (PhotonPlayer p in PhotonNetwork.playerList)
                {
                    if (p == null) continue;
                    if (p.NickName != userId) continue;
                    if (p.CustomProperties == null) return null;

                    // 必須キーが 1 つもなければ「まだ公開していない」とみなして null
                    if (!p.CustomProperties.ContainsKey(KEY_AVATER_UNIT)
                        && !p.CustomProperties.ContainsKey(KEY_PLAYER_NAME)
                        && !p.CustomProperties.ContainsKey(KEY_COMMENT))
                    {
                        return null;
                    }

                    var ui = new UserInformation();
                    ui.userID = userId;
                    ui.playerName = AsString(p.CustomProperties, KEY_PLAYER_NAME, p.NickName ?? userId);
                    ui.subPlayerName = AsString(p.CustomProperties, KEY_SUB_NAME, "");
                    ui.comment = AsString(p.CustomProperties, KEY_COMMENT, "");
                    ui.tapWord = AsString(p.CustomProperties, KEY_TAP_WORD, "");
                    ui.tapEmotionID = AsString(p.CustomProperties, KEY_TAP_EMOTION, "0");
                    ui.guildName = AsString(p.CustomProperties, KEY_GUILD_NAME, "");
                    ui.countryID = AsInt(p.CustomProperties, KEY_COUNTRY, 0);
                    ui.goodCount = 0;
                    ui.avaterUnitID = AsString(p.CustomProperties, KEY_AVATER_UNIT, "0");

                    string accCsv = AsString(p.CustomProperties, KEY_AVATER_ACC, "");
                    if (!string.IsNullOrEmpty(accCsv))
                    {
                        ui.avaterEquipAccessoryList = new List<string>(accCsv.Split(','));
                    }
                    else
                    {
                        ui.avaterEquipAccessoryList = new List<string>();
                    }

                    return ui;
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MyCardBroadcast] TryReadFor(" + userId + ") failed: " + ex.Message);
            }
            return null;
        }

        // 指定された playerName と完全一致するプレイヤーを同一ルーム内から検索し、
        // 該当するすべての UserInformation を返す（同名プレイヤーが複数いれば複数返す）。
        // FriendScreenManager.OutputSearchResult_PlayerName が playerName で照合するため、
        // ここで完全一致以外をヒット扱いしない。
        internal static List<UserInformation> FindByPlayerName(string playerName)
        {
            var result = new List<UserInformation>();
            if (string.IsNullOrEmpty(playerName)) return result;
            if (PhotonNetwork.playerList == null) return result;

            try
            {
                foreach (PhotonPlayer p in PhotonNetwork.playerList)
                {
                    if (p == null) continue;
                    if (p.CustomProperties == null) continue;
                    if (!p.CustomProperties.ContainsKey(KEY_PLAYER_NAME)) continue;

                    string pubName = AsString(p.CustomProperties, KEY_PLAYER_NAME, "");
                    if (pubName != playerName) continue;

                    string userId = p.NickName;
                    if (string.IsNullOrEmpty(userId)) continue;

                    UserInformation ui = TryReadFor(userId);
                    if (ui != null) result.Add(ui);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MyCardBroadcast] FindByPlayerName(" + playerName + ") failed: " + ex.Message);
            }
            return result;
        }

        // 同一ルーム内のプレイヤーで、follow リストに myUserId を含む者の userID を集める。
        // 他人をフォローしているリスト (KEY_FOLLOW_LIST) を逆引きすることで「自分のフォロワー」を求める。
        // ルームをまたいだフォロワー (今オフラインのフォロワー) は再現できないが、
        // 同部屋にいる人については正確に集計できる。
        internal static List<string> FindFollowersFor(string myUserId)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(myUserId)) return result;
            if (PhotonNetwork.playerList == null) return result;

            try
            {
                foreach (PhotonPlayer p in PhotonNetwork.playerList)
                {
                    if (p == null) continue;
                    if (p == PhotonNetwork.player) continue; // 自分は除外
                    if (p.CustomProperties == null) continue;

                    string csv = AsString(p.CustomProperties, KEY_FOLLOW_LIST, "");
                    if (string.IsNullOrEmpty(csv)) continue;

                    string[] parts = csv.Split(',');
                    foreach (string fu in parts)
                    {
                        if (fu == myUserId)
                        {
                            string nick = p.NickName;
                            if (!string.IsNullOrEmpty(nick) && !result.Contains(nick))
                                result.Add(nick);
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MyCardBroadcast] FindFollowersFor failed: " + ex.Message);
            }
            return result;
        }

        private static string AsString(Hashtable props, string key, string fallback)
        {
            object v;
            if (props.TryGetValue(key, out v) && v is string) return (string)v;
            return fallback;
        }

        private static int AsInt(Hashtable props, string key, int fallback)
        {
            object v;
            if (props.TryGetValue(key, out v))
            {
                if (v is int) return (int)v;
                if (v is long) return (int)(long)v;
                if (v is byte) return (byte)v;
                if (v is short) return (short)v;
            }
            return fallback;
        }
    }
}
