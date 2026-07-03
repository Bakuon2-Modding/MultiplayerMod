using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace PrivateServerMod
{
    // プライベートサーバー接続先プロファイルを persistentDataPath/PrivateServerMod/servers.json に永続化する。
    internal static class ServerProfileStore
    {
        private static ServerProfilesData data = new ServerProfilesData();
        private static bool initialized = false;

        internal static List<ServerProfile> Profiles
        {
            get { return data.profiles; }
        }

        internal static string SelectedId
        {
            get { return data.selectedId; }
        }

        internal static ServerProfile Selected
        {
            get
            {
                if (string.IsNullOrEmpty(data.selectedId)) return null;
                for (int i = 0; i < data.profiles.Count; i++)
                {
                    if (data.profiles[i].Id == data.selectedId) return data.profiles[i];
                }
                return null;
            }
        }

        internal static void Initialize()
        {
            if (initialized) return;
            initialized = true;

            Load();

            // SelectedId が壊れていたら先頭プロファイルを採用
            if (Selected == null && data.profiles.Count > 0)
            {
                data.selectedId = data.profiles[0].Id;
                Save();
            }
        }

        internal static ServerProfile GetById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < data.profiles.Count; i++)
            {
                if (data.profiles[i].Id == id) return data.profiles[i];
            }
            return null;
        }

        internal static ServerProfile Add(string name, string appId, string chatAppId)
        {
            var p = new ServerProfile
            {
                Id = NewId(),
                Name = string.IsNullOrEmpty(name) ? "新規サーバー" : name,
                AppId = appId ?? "",
                ChatAppId = chatAppId ?? ""
            };
            data.profiles.Add(p);
            if (string.IsNullOrEmpty(data.selectedId)) data.selectedId = p.Id;
            Save();
            return p;
        }

        internal static void Update(string id, string name, string appId, string chatAppId)
        {
            var p = GetById(id);
            if (p == null) return;
            p.Name = string.IsNullOrEmpty(name) ? p.Name : name;
            p.AppId = appId ?? "";
            p.ChatAppId = chatAppId ?? "";
            Save();
        }

        internal static void Remove(string id)
        {
            for (int i = 0; i < data.profiles.Count; i++)
            {
                if (data.profiles[i].Id == id)
                {
                    data.profiles.RemoveAt(i);
                    break;
                }
            }
            if (data.selectedId == id)
            {
                data.selectedId = data.profiles.Count > 0 ? data.profiles[0].Id : "";
            }
            Save();
        }

        internal static void SetSelected(string id)
        {
            if (GetById(id) == null) return;
            data.selectedId = id;
            Save();
        }

        private static string NewId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 12);
        }

        private static string GetFilePath()
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            return Path.Combine(dir, "servers.json");
        }

        private static void Load()
        {
            string path = GetFilePath();
            try
            {
                if (!File.Exists(path))
                {
                    data = new ServerProfilesData();
                    return;
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                var file = JsonUtility.FromJson<ServerProfileSaveFile>(json);
                data = new ServerProfilesData();
                if (file != null)
                {
                    data.selectedId = file.selectedId ?? "";
                    if (file.profileJsons != null)
                    {
                        for (int i = 0; i < file.profileJsons.Count; i++)
                        {
                            var p = JsonUtility.FromJson<ServerProfile>(file.profileJsons[i]);
                            if (p != null) data.profiles.Add(p);
                        }
                    }
                }
                LogHelper.LogInfo("[ServerProfileStore] loaded " + data.profiles.Count + " profiles");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[ServerProfileStore] load failed: " + ex.Message);
                data = new ServerProfilesData();
            }
        }

        internal static void Save()
        {
            string path = GetFilePath();
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // Unity 2019 の JsonUtility は List<CustomClass> のシリアライズが安定しないため、
                // 各 ServerProfile を JSON 文字列化し List<string> として保存する。
                // (List<string> と単一クラスの ToJson は確実に動くので、その組み合わせで回避)
                var file = new ServerProfileSaveFile();
                file.selectedId = data.selectedId ?? "";
                for (int i = 0; i < data.profiles.Count; i++)
                {
                    file.profileJsons.Add(JsonUtility.ToJson(data.profiles[i]));
                }
                string json = JsonUtility.ToJson(file, true);
                File.WriteAllText(path, json, Encoding.UTF8);
                LogHelper.LogInfo("[ServerProfileStore] saved " + data.profiles.Count + " profiles");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[ServerProfileStore] save failed: " + ex.Message);
            }
        }
    }

    [Serializable]
    public class ServerProfile
    {
        public string Id = "";
        public string Name = "";
        public string AppId = "";
        public string ChatAppId = "";
    }

    // 実行時用の状態 (UI から見える形)
    internal class ServerProfilesData
    {
        public List<ServerProfile> profiles = new List<ServerProfile>();
        public string selectedId = "";
    }

    // ディスク保存用フォーマット。List<string> は JsonUtility が確実に扱えるので、
    // 各 ServerProfile を JSON 文字列化したものをここに格納する。
    [Serializable]
    public class ServerProfileSaveFile
    {
        public string selectedId = "";
        public List<string> profileJsons = new List<string>();
    }
}
