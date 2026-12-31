using System;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // 入室後に起きるプレイヤー変化を疑似DB (KnownPlayersStore) へ取り込む常駐オブジェクト。
    //
    // OnJoinedRoom の SweepRoom は「入室した時点で既にいた人」しか拾えないため、
    //   ・自分より後に同じルームへ入ってきた相手
    //   ・同室中に名前変更/マイカード編集した相手 (PublishSelf → プロパティ変更)
    // が疑似DBに入らず、退室後に名前検索できなかった。
    //
    // PUN classic は SendMonoMessage で全 MonoBehaviour を持つ GameObject に
    // OnPhotonPlayerConnected / OnPhotonPlayerPropertiesChanged を SendMessage するため、
    // DontDestroyOnLoad の GameObject に置くだけで受け取れる。
    // Upsert は内容が変わったときだけディスクへ書く (デバウンス付き) ので負荷は小さい。
    internal class KnownPlayersObserver : MonoBehaviour
    {
        private static KnownPlayersObserver instance;

        internal static void Ensure()
        {
            if (instance != null) return;
            var go = new GameObject("PrivateServerMod_KnownPlayersObserver");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<KnownPlayersObserver>();
        }

        private void OnPhotonPlayerConnected(PhotonPlayer newPlayer)
        {
            Observe(newPlayer);
            if (OnlineMode.IsActive) HomeSync.OnPlayerConnected(newPlayer); // 自分の家への訪問者へ内装を渡す
        }

        // 引数は [PhotonPlayer, Hashtable(変更されたプロパティ)]
        private void OnPhotonPlayerPropertiesChanged(object[] playerAndUpdatedProps)
        {
            if (playerAndUpdatedProps == null || playerAndUpdatedProps.Length < 1) return;
            // 要約の指紋 (BkDig) だけの更新ならカードは変わっていない
            var changed = playerAndUpdatedProps.Length > 1 ? playerAndUpdatedProps[1] as ExitGames.Client.Photon.Hashtable : null;
            if (changed != null && changed.Count == 1 && changed.ContainsKey(ReplicaSync.PropDigest)) return;
            Observe(playerAndUpdatedProps[0] as PhotonPlayer);
        }

        // 同期相手が退室したら、その相手との同期を打ち切る
        private void OnPhotonPlayerDisconnected(PhotonPlayer otherPlayer)
        {
            try
            {
                if (otherPlayer != null) ReplicaSync.OnPlayerLeft(otherPlayer.ID);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersObserver] player left handling failed: " + ex.Message);
            }
        }

        private static void Observe(PhotonPlayer p)
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (p == null || p == PhotonNetwork.player) return;
                string uid = p.NickName;
                if (string.IsNullOrEmpty(uid)) return;
                MyCardBroadcast.TryReadFor(uid); // カードが公開されていれば内部で Upsert される
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[KnownPlayersObserver] observe failed: " + ex.Message);
            }
        }
    }
}
