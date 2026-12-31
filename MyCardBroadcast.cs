using System;
using System.Collections.Generic;
using ExitGames.Client.Photon;

namespace PrivateServerMod
{
    // Multiplayer 接続中、自分のマイカード公開項目を Photon の Player CustomProperties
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
        private const string KEY_BLOCK_LIST     = "BkBlk";   // string  CSV joined userIDs this player blocks
        private const string KEY_CARD_VERSION   = "BkVer";   // long    カードの版 (ソーシャル同期 v2。本人が書き換えるたびに増える)

        // avaterEquipAccessoryList の各要素は "slot,id,bone,x,y,z,rx,ry,rz,sx,sy,sz" の
        // 12 フィールド CSV。要素間を "," で連結すると境界が消えて MenuScreenManager.
        // ShowMyCardFront の array[1..11] アクセスが IndexOutOfRange で落ちるため、
        // 要素間はカンマと衝突しないレコード区切り "|" で連結する。
        private const char ACC_RECORD_SEP = '|';
        // 1 アクセサリ要素として成立する最小フィールド数 (array[11] まで参照される)
        private const int ACC_MIN_FIELDS = 12;

        // 外部由来の accessory リストから、フィールド不足で ShowMyCardFront を
        // クラッシュさせる不正要素を除去する。旧バージョンが残した破損データや
        // 旧フォーマットのブロードキャストに対する防御。
        internal static List<string> SanitizeAccessoryList(IEnumerable<string> src)
        {
            var result = new List<string>();
            if (src == null) return result;
            foreach (var entry in src)
            {
                if (string.IsNullOrEmpty(entry)) continue;
                if (entry.Split(',').Length < ACC_MIN_FIELDS) continue;
                result.Add(entry);
            }
            return result;
        }

        // 自分の現在の MyCard 状態（SocialStore + GameManager の合成）を Photon に公開する。
        // 失敗してもゲーム本体には影響を出さない（ログのみ）。
        internal static void PublishSelf(GameManager gm)
        {
            try
            {
                if (gm == null) return;
                if (PhotonNetwork.player == null) return;

                // カードの中身は1か所 (BuildSelfCard) で作り、プレイヤープロパティと
                // 複製 (ソーシャル同期 v2) の両方に同じ値を載せる (受け手が同じ符号化結果になるように)。
                CardData card = BuildSelfCard(gm);

                // 複製へ書く (内容が変わっていれば版が上がり、同室者へ即時配信される)。匿名中は書かない (0)
                long version = SocialV2.WriteOwnCard(gm, card);

                var props = new Hashtable();
                props[KEY_SUB_NAME]    = card.subPlayerName;
                props[KEY_COMMENT]     = card.comment;
                props[KEY_TAP_WORD]    = card.tapWord;
                props[KEY_TAP_EMOTION] = card.tapEmotionID;
                props[KEY_AVATER_UNIT] = card.avaterUnitID;
                // 各要素は 12 フィールド CSV。要素間はカンマではなくレコード区切りで連結する。
                props[KEY_AVATER_ACC]  = string.Join(ACC_RECORD_SEP.ToString(), card.accessories.ToArray());
                props[KEY_GUILD_NAME]  = card.guildName;
                props[KEY_COUNTRY]     = card.countryID;
                // 匿名モード中は匿名名だけを公開する (割り当て前なら空。本名を漏らさない)。
                props[KEY_PLAYER_NAME] = AnonymousMode.IsActive
                    ? (AnonymousMode.AssignedName ?? "")
                    : card.playerName;
                // 自分がフォロー/ブロックしているプレイヤーのリスト (フォロワー・ブロッカーの逆引き用)
                props[KEY_FOLLOW_LIST] = string.Join(",", card.follows.ToArray());
                props[KEY_BLOCK_LIST] = string.Join(",", card.blocks.ToArray());
                if (version > 0) props[KEY_CARD_VERSION] = version;

                PhotonNetwork.player.SetCustomProperties(props);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MyCardBroadcast] PublishSelf failed: " + ex.Message);
            }
        }

        // 自分のカードの中身 (SocialStore の編集内容 + GameManager)。匿名中でも本来の名前で作る
        // (プロパティには匿名名を載せ、複製へは書かない)。
        internal static CardData BuildSelfCard(GameManager gm)
        {
            UserInformation self = MyCardLocal.CreateSelfUserInformation(gm);
            var card = CardData.FromUserInformation(self);
            card.playerName = AnonymousMode.IsActive
                ? (AnonymousMode.OriginalPlayerName ?? "")
                : (gm.playerName ?? "");
            card.guildName = gm.myGuildName ?? "";
            card.countryID = gm.myCountry;
            card.follows = new List<string>(gm.followList ?? new List<string>());
            card.blocks = new List<string>(gm.blockList ?? new List<string>());
            return card;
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
                    // 同室にいる = 今まさにオンライン。未設定のままだと default(DateTime)
                    // (西暦0001年) となり、フレンド一覧が「最終ログイン 30日以上前」になる。
                    ui.lastLoginDateTime = DateTime.Now;

                    string accCsv = AsString(p.CustomProperties, KEY_AVATER_ACC, "");
                    if (!string.IsNullOrEmpty(accCsv))
                    {
                        // レコード区切りで要素分割し、フィールド不足の不正要素は捨てる。
                        ui.avaterEquipAccessoryList = SanitizeAccessoryList(accCsv.Split(ACC_RECORD_SEP));
                    }
                    else
                    {
                        ui.avaterEquipAccessoryList = new List<string>();
                    }

                    // この相手がフォローしているリストも取り込む (フォロワー逆引き・キャッシュ用)。
                    string followCsv = AsString(p.CustomProperties, KEY_FOLLOW_LIST, "");
                    ui.followList = !string.IsNullOrEmpty(followCsv)
                        ? new List<string>(followCsv.Split(','))
                        : new List<string>();

                    // この相手がブロックしているリストも取り込む (ブロッカー逆引き・キャッシュ用)。
                    string blockCsv = AsString(p.CustomProperties, KEY_BLOCK_LIST, "");
                    ui.blockList = !string.IsNullOrEmpty(blockCsv)
                        ? new List<string>(blockCsv.Split(','))
                        : new List<string>();

                    // 観測したカードを疑似DB(read-replica)へ蓄積。
                    // 以後オフライン/別ルームでも最終既知カードを引けるようになる。
                    // 匿名プレイヤーは記録しない (匿名名で本来の既知カードを上書きし、
                    // 本名で検索できなくなる+匿名名がレジストリ同期で拡散するのを防ぐ)。
                    object anon;
                    bool isAnon = p.CustomProperties.TryGetValue("IsAnon", out anon)
                        && anon is bool && (bool)anon;
                    if (!isAnon)
                    {
                        object vo;
                        long ver = 0;
                        if (p.CustomProperties.TryGetValue(KEY_CARD_VERSION, out vo))
                        {
                            if (vo is long) ver = (long)vo;
                            else if (vo is int) ver = (int)vo;
                        }
                        KnownPlayersStore.Upsert(ui, ver);
                    }
                    else
                    {
                        KnownPlayersStore.TouchLastSeen(userId);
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

        // 同一ルーム内のプレイヤーで、block リストに myUserId を含む者の userID を集める。
        // 他人をブロックしているリスト (KEY_BLOCK_LIST) を逆引きすることで「自分をブロックした人」を求める。
        // FindFollowersFor のブロック版。
        internal static List<string> FindBlockersFor(string myUserId)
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

                    string csv = AsString(p.CustomProperties, KEY_BLOCK_LIST, "");
                    if (string.IsNullOrEmpty(csv)) continue;

                    string[] parts = csv.Split(',');
                    foreach (string bu in parts)
                    {
                        if (bu == myUserId)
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
                LogHelper.LogWarning("[MyCardBroadcast] FindBlockersFor failed: " + ex.Message);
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
