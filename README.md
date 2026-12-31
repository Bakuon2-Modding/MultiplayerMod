# 幕オン2 マルチプレイMOD

Photon Cloud に登録した接続先を参加者で共有し、少人数でのマルチプレイを可能にするMODです。

10人程度のマルチプレイを想定しています。

> ⚠️ 本MODは基盤MOD **[BakuonOfflinePatch](https://github.com/Bakuon2-Modding/OfflinePatch)（オフライン化パッチ）の導入が必須**です。単体では動作しません。

---

## インストール

[Releases](../../releases) から最新の `PrivateServerMod.zip` をダウンロードして解凍し、`PrivateServerMod.dll` をゲームフォルダの `BepInEx/plugins/` に配置してください。

```
bakuon2/
  BepInEx/
    plugins/
      BakuonOfflinePatch.dll   ← 依存MOD（別途導入）
      PrivateServerMod.dll       ← ここに置く
```
