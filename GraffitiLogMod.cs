using MelonLoader;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

[assembly: MelonInfo(typeof(GraffitiLog.GraffitiLogMod), "Graffiti Log", "1.0.14", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace GraffitiLog
{
    public class GraffitiLogMod : MelonMod
    {
        private const string HARMONY_ID = "com.graffitilog";
        private const string HARMONY_ID_OWN = "com.graffitilog.own";   // 自己资料专用 owner（常驻，退出房间不卸载）
        private static HarmonyLib.Harmony _harmony;
        private static HarmonyLib.Harmony _harmonyOwn;

        private static List<EntryRecord> _timeline = new List<EntryRecord>();
        private static readonly object _lock = new object();
        private static Dictionary<string, UserProfileCache> _profileCache = new Dictionary<string, UserProfileCache>();
        private struct UserProfileCache { public string userName; public byte[] iconBytes; public Texture2D avatarTexture; }
        private struct EntryRecord { public string userId; public string userName; public bool isJoin; public DateTime time; }

        private static bool _inMultiRoom, _patchSucceeded, _profileHooked, _uiCreated, _showPanel, _ownProfileHooked;
        private static float _lastPatchAttempt, _lastCheckTime;
        private static int _patchAttempts;
        private static string _myId;      // 自己的房间 uid（NetworkSessionManager.GetMyId()）
        private static int _ownSlot = -1; // 自己当前头像槽位（本地缩略图 <slot>_at.png）
        private static Dictionary<string, string> _localAvatarPaths = new Dictionary<string, string>();
        private static MethodInfo _envGetFrom, _envGetMessageType, _envGetPayload;
        private static GameObject _panelRoot, _overlay, _listContent, _emptyText;
        private static Canvas _uiCanvas;
        private static bool _assembliesPreloaded;
        private static int _patchMaskLogged = -1;
        private static Font _font;
        // 1.0.14: own name/avatar without sending a chat message
        private static string _mySteamId;
        private static string _ownName;
        private static object _nameReader;
        private static UnityEngine.Object _nameReaderOwner;
        private static float _nextOwnSync, _nextSlotTry;
        private static readonly Dictionary<string, Type> _typeCache = new Dictionary<string, Type>();
        private static readonly Dictionary<string, float> _typeFailAt = new Dictionary<string, float>();
        private static Type[] _tSlotInst;

        private static readonly string SAVE_DIR = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GraffitiLog");
        private static readonly string SAVE_FILE = "graffiti_log.json";

        public override void OnInitializeMelon()
        {
            Directory.CreateDirectory(SAVE_DIR);
            lock (_lock) { _timeline.Clear(); }
            SaveLog();
            InitLocalAvatars();
            FindFont();
            // 启动即尝试挂补丁：自己的资料在进房瞬间就广播，晚挂会漏掉；失败会在 OnUpdate 里重试
            PreloadGameAssemblies();
            try { TryPatchOwnProfile(); } catch { }
            try { TryPatchGraffitiNotifier(); } catch { }
            try { TryPatchProfileSender(); } catch { }
        }

        public override void OnApplicationQuit()
        {
            try { lock (_lock) { _timeline.Clear(); } SaveLog(); } catch { }
        }

        public override void OnDeinitializeMelon()
        {
            try { lock (_lock) { _timeline.Clear(); } SaveLog(); } catch { }
        }

        private static void PreloadGameAssemblies()
        {
            if (_assembliesPreloaded) return;
            _assembliesPreloaded = true;
            string[] names = {
                "Il2CppDomainAssemblyDefinition", "Il2CppViewAssemblyDefinition",
                "Il2CppBehaviourAssemblyDefinition", "Il2CppPresenterAssemblyDefinition",
                "Il2CppSequenceAssemblyDefinition", "Il2CppInstallerAssemblyDefinition"
            };
            for (int i = 0; i < names.Length; i++)
            {
                try { Assembly.Load(names[i]); } catch { }
            }
        }

        private static void FindFont()
        {
            try
            {
                var fonts = Resources.FindObjectsOfTypeAll<Font>();
                if (fonts == null || fonts.Length == 0) return;
                foreach (var f in fonts)
                {
                    string n = f.name.ToLower();
                    if (n.Contains("noto") || n.Contains("cjk") || n.Contains("yahei") || n.Contains("simhei") || n.Contains("msyh"))
                    { _font = f; return; }
                }
                _font = fonts[0];
            }
            catch { }
        }

        private static Font FNT => _font ?? Font.CreateDynamicFontFromOSFont("Arial", 14);

        private static void InitLocalAvatars()
        {
            try
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low", "gogh Japan", "gogh", "SteamCloudSynced");
                if (!Directory.Exists(p)) return;
                foreach (string d in Directory.GetDirectories(p))
                {
                    string a = Path.Combine(d, "AvatarSlotThumbnailImage");
                    if (!Directory.Exists(a)) continue;
                    string sid = Path.GetFileName(d);
                    foreach (string f in Directory.GetFiles(a, "*_at.png"))
                        if (!_localAvatarPaths.ContainsKey(sid)) _localAvatarPaths[sid] = f;
                }
            }
            catch { }
        }

        // ================================================================
        //  Update
        // ================================================================

        public override void OnUpdate()
        {
            bool was = _inMultiRoom;
            _inMultiRoom = IsInMultiRoom();
            bool inGr = IsGraffiti();

            // 1.0.14: keep retrying every second until all three patches are in place. The generated
            // Il2Cpp assemblies are usually not loaded yet when OnInitializeMelon runs, so the old
            // 5s/8s/3s timers could leave one of them unpatched for a long time.
            if (!_ownProfileHooked || !_patchSucceeded || !_profileHooked)
            {
                if (Time.realtimeSinceStartup - _lastPatchAttempt > 1f)
                {
                    _lastPatchAttempt = Time.realtimeSinceStartup;
                    _patchAttempts++;
                    PreloadGameAssemblies();
                    if (!_ownProfileHooked) { try { TryPatchOwnProfile(); } catch { } }
                    if (!_patchSucceeded) { try { TryPatchGraffitiNotifier(); } catch { } }
                    if (!_profileHooked) { try { TryPatchProfileSender(); } catch { } }
                    int mask = (_ownProfileHooked ? 1 : 0) | (_patchSucceeded ? 2 : 0) | (_profileHooked ? 4 : 0);
                    if (mask != _patchMaskLogged) _patchMaskLogged = mask;
                }
            }

            // 1.0.14: own name / SteamID64 / avatar slot read from the game itself (no chat needed).
            if (_inMultiRoom && Time.realtimeSinceStartup >= _nextOwnSync)
            { _nextOwnSync = Time.realtimeSinceStartup + 0.7f; SyncOwnInfo(); }

            if (!_uiCreated && inGr && Time.realtimeSinceStartup - _lastCheckTime > 1f)
            { _lastCheckTime = Time.realtimeSinceStartup; TryCreateUI(); }

            if (_uiCreated && !inGr) DestroyUI();

            // 退出整个房间时清空记录并卸载补丁（A+B 双保险：卸载防残留，挂前查重防叠加）
            if (was && !_inMultiRoom)
            {
                DestroyUI();
                // 1.0.14: room-scoped own info; re-resolve on next room.
                _myId = null; _mySteamId = null; _ownName = null; _ownSlot = -1;
                _nameReader = null; _nameReaderOwner = null;
                lock (_lock) { _timeline.Clear(); }
                SaveLog();
                UnpatchOurPatches();
                _profileHooked = false;
                _patchSucceeded = false;
                _patchMaskLogged = -1;
            }
        }

        private static bool IsInMultiRoom()
        {
            try
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var s = SceneManager.GetSceneAt(i);
                    if (!s.IsValid() || !s.isLoaded) continue;
                    string n = s.name;
                    if (n == "S_GraffitiModeScene") return true;
                    if (!string.IsNullOrEmpty(n) && n.IndexOf("MultiRoom", StringComparison.Ordinal) >= 0) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsGraffiti()
        {
            try { for (int i = 0; i < SceneManager.sceneCount; i++) { var s = SceneManager.GetSceneAt(i); if (s.IsValid() && s.isLoaded && s.name == "S_GraffitiModeScene") return true; } } catch { }
            return false;
        }

        // ================================================================
        //  Harmony
        // ================================================================

        private static Type[] SafeGetTypes(Assembly a) { try { return a.GetTypes(); } catch (ReflectionTypeLoadException ex) { var l = new List<Type>(); foreach (var t in ex.Types) if (t != null) l.Add(t); return l.ToArray(); } catch { return Array.Empty<Type>(); } }

        private static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                try { foreach (var t in SafeGetTypes(asm)) if (t != null && t.Name == name && !t.IsInterface && !t.IsAbstract) return t; } catch { }
            return null;
        }

        private void TryPatchGraffitiNotifier()
        {
            if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID);
            var tt = FindType("GraffitiUserPresenceNotifier"); if (tt == null) return;
            var j = tt.GetMethod("NotifyJoined", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var l = tt.GetMethod("NotifyLeft", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (j != null && !IsPatchedByUs(j, HARMONY_ID)) _harmony.Patch(j, prefix: new HarmonyMethod(typeof(GraffitiLogMod).GetMethod(nameof(OnJoined), BindingFlags.Static | BindingFlags.NonPublic)));
            if (l != null && !IsPatchedByUs(l, HARMONY_ID)) _harmony.Patch(l, prefix: new HarmonyMethod(typeof(GraffitiLogMod).GetMethod(nameof(OnLeft), BindingFlags.Static | BindingFlags.NonPublic)));
            _patchSucceeded = true;
        }

        private void TryPatchProfileSender()
        {
            if (_harmony == null) _harmony = new HarmonyLib.Harmony(HARMONY_ID);
            var st = FindType("RoomMultiUserProfileMessageEnvelopeSender"); if (st == null) return;
            MethodInfo tm = null;
            foreach (var m in st.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (m.GetParameters().Length == 2 && m.Name.Contains("Send")) { tm = m; break; }
            if (tm == null) return;
            if (!IsPatchedByUs(tm, HARMONY_ID)) _harmony.Patch(tm, postfix: new HarmonyMethod(typeof(GraffitiLogMod).GetMethod(nameof(OnSend), BindingFlags.Static | BindingFlags.NonPublic)));
            var et = FindType("MessageEnvelope");
            if (et != null) { _envGetFrom = et.GetProperty("From", BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod(); _envGetMessageType = et.GetProperty("MessageType", BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod(); _envGetPayload = et.GetProperty("Payload", BindingFlags.Instance | BindingFlags.Public)?.GetGetMethod(); }
            _profileHooked = true;
        }

        // 自己资料钩子：MyRoomMultiUserProfileSynchronizer.CreatePayload（出站组装"我的资料"的地方）。
        // 用自己的 owner、常驻不卸载：进房瞬间的资料广播必须第一时间抓到，且与退出卸载逻辑隔离。
        private void TryPatchOwnProfile()
        {
            if (_harmonyOwn == null) _harmonyOwn = new HarmonyLib.Harmony(HARMONY_ID_OWN);
            var tt = FindType("MyRoomMultiUserProfileSynchronizer"); if (tt == null) return;
            MethodInfo pm = null;
            foreach (var m in tt.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (m.Name == "CreatePayload" && m.GetParameters().Length == 0) { pm = m; break; }
            if (pm == null) return;
            if (!IsPatchedByUs(pm, HARMONY_ID_OWN)) _harmonyOwn.Patch(pm, postfix: new HarmonyMethod(typeof(GraffitiLogMod).GetMethod(nameof(OnMyProfileCreated), BindingFlags.Static | BindingFlags.NonPublic)));
            _ownProfileHooked = true;
        }

        // A：挂补丁前查重 —— 本 owner 已挂过则跳过，杜绝叠加（Harmony PatchInfo.Add 是纯追加无去重）
        private static bool IsPatchedByUs(MethodBase m, string owner)
        {
            try
            {
                var pi = HarmonyLib.Harmony.GetPatchInfo(m);
                if (pi == null) return false;
                for (int i = 0; i < pi.Prefixes.Count; i++) if (pi.Prefixes[i].owner == owner) return true;
                for (int i = 0; i < pi.Postfixes.Count; i++) if (pi.Postfixes[i].owner == owner) return true;
            }
            catch { }
            return false;
        }

        // B：退出房间时卸载本 mod 全部补丁，下次进房干净重挂
        private void UnpatchOurPatches()
        {
            try { if (_harmony != null) _harmony.UnpatchSelf(); } catch { }
        }

        // 入站分发钩子（Router 的 IMessageEnvelopeSender.Send）：抓"别人"发来的资料。__0 = 发送者 BaseId，__1 = 信封
        private static void OnSend(object __0, object __1)
        {
            try
            {
                if (__1 == null) return;
                long mt = 0; string pl = null, fr = null;
                if (_envGetMessageType != null) mt = Convert.ToInt64(_envGetMessageType.Invoke(__1, null));
                if (_envGetPayload != null) pl = _envGetPayload.Invoke(__1, null) as string;
                if (_envGetFrom != null) fr = _envGetFrom.Invoke(__1, null) as string;
                if (mt == 3 && !string.IsNullOrEmpty(pl)) { ParseProfile(pl, ExtUid(__0), fr); RefreshUI(); }
            }
            catch { }
        }

        private static bool OnJoined(object __0, object __1) { try { string u = ExtUid(__0); if (!string.IsNullOrEmpty(u)) { Record(u, GetCachedName(u), true); RefreshUI(); } } catch { } return true; }
        private static bool OnLeft(object __0, object __1) { try { string u = ExtUid(__0); if (!string.IsNullOrEmpty(u)) { Record(u, GetCachedName(u), false); RefreshUI(); } } catch { } return true; }

        // 出站钩子：游戏组装"我的资料"时捕获。自己的资料不会回传给自己（入站钩子收不到），只能在出站侧拿
        private static void OnMyProfileCreated(string __result, object __instance)
        {
            try
            {
                string json = __result;
                if (string.IsNullOrEmpty(json)) return;
                string uid = GetMyIdFromInstance(__instance);
                if (!string.IsNullOrEmpty(uid)) _myId = uid; else uid = _myId;
                if (string.IsNullOrEmpty(uid)) return;
                string un = EJS(json, "UserName");
                if (string.IsNullOrEmpty(un)) un = GetMemberValue(InvokeNoArg(GetMemberValue(__instance, "CustomAvatarNameVariableReader"), "Read"), "AvatarName") as string;
                if (string.IsNullOrEmpty(un)) return;
                _ownName = un;
                ReadOwnSlot(__instance);
                Cache(uid, un, DecodeIcon(EJS(json, "UserIconBytes")));
                RefreshUI();
            }
            catch { }
        }

        // ================================================================
        //  1.0.14: own name / avatar without sending a chat message
        //   - name: GraffitiCursorSender._customAvatarNameVariableReader (the game's own
        //     CustomAvatarNameVariable, same one the cursor/nameplate uses)
        //   - steam id: SteamNetworkSessionManager.GetMyId() -> SteamCloudSynced\<SteamID64>
        //   - slot: room installers' CurrentAvatarSlotDataReader (fallback: newest *_at.png)
        // ================================================================

        private static Type FindTypeCached(string name)
        {
            Type t;
            if (_typeCache.TryGetValue(name, out t) && t != null) return t;
            float na;
            if (_typeFailAt.TryGetValue(name, out na) && Time.realtimeSinceStartup < na) return null;
            t = FindType(name);
            if (t != null) _typeCache[name] = t; else _typeFailAt[name] = Time.realtimeSinceStartup + 3f;
            return t;
        }

        private static object TypedWrapper(Type t, UnityEngine.Object o)
        {
            try
            {
                if (t == null || o == null) return null;
                IntPtr p = ((Il2CppObjectBase)o).Pointer;
                if (p == IntPtr.Zero) return null;
                return Activator.CreateInstance(t, new object[] { p });
            }
            catch { return null; }
        }

        private static string TryReadOwnNameFromGame()
        {
            try
            {
                if (_nameReader == null || _nameReaderOwner == null)
                {
                    _nameReader = null; _nameReaderOwner = null;
                    Type tt = FindTypeCached("GraffitiCursorSender");
                    if (tt == null) return null;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(tt));
                    int cnt = arr == null ? 0 : arr.Length;
                    for (int i = 0; i < cnt; i++)
                    {
                        UnityEngine.Object o; try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        object typed = TypedWrapper(tt, o);
                        if (typed == null) continue;
                        object r = GetMemberValue(typed, "_customAvatarNameVariableReader");
                        Il2CppObjectBase rb = r as Il2CppObjectBase;
                        if (rb == null || rb.Pointer == IntPtr.Zero) continue;
                        _nameReader = r; _nameReaderOwner = o;
                        break;
                    }
                }
                if (_nameReader == null) return null;
                object v = InvokeNoArg(_nameReader, "Read");
                if (v == null) return null;
                string nm = GetMemberValue(v, "AvatarName") as string;
                if (string.IsNullOrEmpty(nm)) return null;
                if (!string.IsNullOrEmpty(_myId) && nm == _myId) return null;
                return nm;
            }
            catch
            {
                _nameReader = null; _nameReaderOwner = null;
                return null;
            }
        }

        private static string ResolveMyRoomUserId()
        {
            try
            {
                if (!string.IsNullOrEmpty(_myId)) return _myId;
                Type t = FindTypeCached("RoomMultiUserId");
                if (t != null)
                {
                    PropertyInfo p = t.GetProperty("MyId", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    object v = p != null ? p.GetValue(null) : null;
                    string id = GetMemberValue(v, "Id") as string;
                    if (!string.IsNullOrEmpty(id)) _myId = id;
                }
            }
            catch { }
            return _myId;
        }

        private static string ResolveSteamId()
        {
            try
            {
                if (!string.IsNullOrEmpty(_mySteamId)) return _mySteamId;
                Type t = FindTypeCached("SteamNetworkSessionManager");
                if (t == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                for (int i = 0; arr != null && i < arr.Length; i++)
                {
                    UnityEngine.Object o; try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object w = TypedWrapper(t, o);
                    if (w == null) continue;
                    string id = InvokeNoArg(w, "GetMyId") as string;
                    if (!string.IsNullOrEmpty(id)) { _mySteamId = id; return id; }
                }
            }
            catch { }
            return null;
        }

        private static bool TryReadOwnSlotFromScene()
        {
            try
            {
                string[] names = { "RoomMultiSceneInstaller", "RoomSceneInstaller", "RoomViewingSceneInstaller", "SelectRoomStyleSceneInstaller", "AvatarCustomSceneInstaller" };
                if (_tSlotInst == null) _tSlotInst = new Type[names.Length];
                for (int n = 0; n < names.Length; n++)
                {
                    if (_tSlotInst[n] == null) _tSlotInst[n] = FindTypeCached(names[n]);
                    Type t = _tSlotInst[n];
                    if (t == null) continue;
                    var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(t));
                    for (int i = 0; arr != null && i < arr.Length; i++)
                    {
                        UnityEngine.Object o; try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        object w = TypedWrapper(t, o);
                        if (w == null) continue;
                        object r = GetMemberValue(w, "_currentAvatarSlotDataVariableReader");
                        if (r == null) r = GetMemberValue(w, "_currentAvatarSlotDataReader");
                        Il2CppObjectBase rb = r as Il2CppObjectBase;
                        if (rb == null || rb.Pointer == IntPtr.Zero) continue;
                        object data = InvokeNoArg(r, "Read");
                        if (data == null) continue;
                        object slot = GetMemberValue(data, "SlotId");
                        object id = GetMemberValue(slot, "SlotId");
                        if (id == null) id = GetMemberValue(slot, "Value");
                        if (id == null) continue;
                        int sid = Convert.ToInt32(id);
                        if (sid >= 0)
                        {
                            _ownSlot = sid;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static void SyncOwnInfo()
        {
            try
            {
                bool changed = false;
                if (string.IsNullOrEmpty(_myId)) { if (!string.IsNullOrEmpty(ResolveMyRoomUserId())) changed = true; }
                if (string.IsNullOrEmpty(_mySteamId)) { if (!string.IsNullOrEmpty(ResolveSteamId())) changed = true; }
                if (string.IsNullOrEmpty(_ownName))
                {
                    string nm = TryReadOwnNameFromGame();
                    if (!string.IsNullOrEmpty(nm))
                    {
                        _ownName = nm; changed = true;
                    }
                }
                if (!string.IsNullOrEmpty(_myId) && !string.IsNullOrEmpty(_ownName))
                {
                    string cn = GetCachedName(_myId);
                    if (string.IsNullOrEmpty(cn) || cn == _myId) { Cache(_myId, _ownName, null); changed = true; }
                }
                if (_ownSlot < 0 && !string.IsNullOrEmpty(_mySteamId) && Time.realtimeSinceStartup >= _nextSlotTry)
                {
                    _nextSlotTry = Time.realtimeSinceStartup + 2f;
                    if (TryReadOwnSlotFromScene())
                    {
                        changed = true;
                        // drop a previously cached "newest file" fallback so GetSpr reloads the real slot
                        UserProfileCache oc;
                        if (!string.IsNullOrEmpty(_myId) && _profileCache.TryGetValue(_myId, out oc)) { oc.avatarTexture = null; _profileCache[_myId] = oc; }
                    }
                }
                if (changed && _listContent != null) RefreshUI();
            }
            catch { }
        }

        private static string GetMyIdFromInstance(object inst)
        {
            try { return InvokeNoArg(GetMemberValue(inst, "NetworkSessionManager"), "GetMyId") as string; }
            catch { return null; }
        }

        // 当前头像槽位：CurrentAvatarSlotDataReader.Read().SlotId(SlotId) → 本地 <slot>_at.png 兜底用
        private static void ReadOwnSlot(object inst)
        {
            try
            {
                object v = GetMemberValue(InvokeNoArg(GetMemberValue(inst, "CurrentAvatarSlotDataReader"), "Read"), "SlotId");
                v = GetMemberValue(v, "SlotId");
                if (v != null) _ownSlot = Convert.ToInt32(v);
            }
            catch { }
        }

        // 在对象上找并调用无参方法（先具体类型后接口，兼容显式接口实现）
        private static object InvokeNoArg(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            MethodInfo m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (m == null)
                foreach (var it in t.GetInterfaces())
                { m = it.GetMethod(name); if (m != null) break; }
            return m != null ? m.Invoke(o, null) : null;
        }

        // 取字段/属性值：字段名优先 Il2Cpp 结构体形态（_<N>_k__BackingField / <N>k__BackingField），再属性
        private static object GetMemberValue(object o, string name)
        {
            if (o == null || string.IsNullOrEmpty(name)) return null;
            var t = o.GetType();
            try
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var f = t.GetField("_" + name + "_k__BackingField", F); if (f != null) return f.GetValue(o);
                f = t.GetField("<" + name + ">k__BackingField", F); if (f != null) return f.GetValue(o);
                f = t.GetField(name, F); if (f != null) return f.GetValue(o);
                var p = t.GetProperty(name, F); if (p != null) return p.GetValue(o);
                p = t.GetProperty("_" + name + "_k__BackingField", F); if (p != null) return p.GetValue(o);
            }
            catch { }
            return null;
        }

        // 头像字节解码：JSON 里 byte[] 可能是 base64 字符串，也可能是数字数组
        private static byte[] DecodeIcon(string v)
        {
            if (string.IsNullOrEmpty(v)) return null;
            try { return Convert.FromBase64String(v); } catch { }
            try
            {
                string s = v.Trim();
                if (s.Length > 2 && s[0] == '[' && s[s.Length - 1] == ']')
                {
                    var parts = s.Substring(1, s.Length - 2).Split(',');
                    var ms = new List<byte>(parts.Length);
                    foreach (var q in parts) { int n; if (!int.TryParse(q.Trim(), out n)) return null; ms.Add((byte)n); }
                    if (ms.Count > 0) return ms.ToArray();
                }
            }
            catch { }
            return null;
        }

        // json 资料；senderId = 路由分发时的发送者 BaseId；envFrom = 信封 From
        private static void ParseProfile(string json, string senderId, string envFrom)
        {
            try
            {
                string tid = EJS(json, "TargetId");
                string un = EJS(json, "UserName");
                string ib = EJS(json, "UserIconBytes");
                string key = null;
                if (!string.IsNullOrEmpty(senderId) && senderId == _myId) key = _myId;  // 发送者=我 → 这其实是我自己的资料
                if (string.IsNullOrEmpty(key)) key = tid;
                if (string.IsNullOrEmpty(key)) key = senderId;
                if (string.IsNullOrEmpty(key)) key = envFrom;
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(un)) Cache(key, un, DecodeIcon(ib));
            }
            catch { }
        }
        private static string EJS(string j, string k) { if (string.IsNullOrEmpty(j)) return null; int i = j.IndexOf($"\"{k}\"", StringComparison.OrdinalIgnoreCase); if (i < 0) return null; int c = j.IndexOf(':', i + k.Length + 2); if (c < 0) return null; int v = c + 1; while (v < j.Length && j[v] == ' ') v++; if (v >= j.Length || j[v] != '"') return null; int e = v + 1; while (e < j.Length) { if (j[e] == '\\') { e += 2; continue; } if (j[e] == '"') break; e++; } return e > v + 1 ? j.Substring(v + 1, e - v - 1) : null; }

        private static string ExtUid(object o) { if (o == null) return null; var t = o.GetType(); var p = t.GetProperty("Id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic); if (p != null) { string v = p.GetValue(o) as string; if (!string.IsNullOrEmpty(v)) return v; } var f = t.GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic); if (f != null) { string v = f.GetValue(o) as string; if (!string.IsNullOrEmpty(v)) return v; } foreach (var fi in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (fi.FieldType == typeof(string)) { string v = fi.GetValue(o) as string; if (!string.IsNullOrEmpty(v) && v.Length >= 4) return v; } return o.ToString(); }
        private static string ExtUid(object o, Type t, string pn) { var p = t.GetProperty(pn, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic); return p != null ? ExtUid(p.GetValue(o)) : null; }
        private static object GPV(object o, Type t, string pn) { return t.GetProperty(pn, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(o); }
        private static string GetCachedName(string u) { return _profileCache.ContainsKey(u) ? _profileCache[u].userName : null; }
        private static void Cache(string u, string n, byte[] b) { bool nw = !_profileCache.ContainsKey(u); var c = nw ? new UserProfileCache() : _profileCache[u]; if (string.IsNullOrEmpty(c.userName) || c.userName == u) c.userName = n; if ((c.iconBytes == null || c.iconBytes.Length == 0) && b != null && b.Length > 0) c.iconBytes = b; _profileCache[u] = c; UpdateTimelineName(u, n); }
        private static void Record(string u, string n, bool j) { string name = GetCachedName(u) ?? n ?? u; lock (_lock) { _timeline.Add(new EntryRecord { userId = u, userName = name, isJoin = j, time = DateTime.Now }); SaveLog(); } }
        private static void UpdateTimelineName(string u, string n) { if (string.IsNullOrEmpty(u) || string.IsNullOrEmpty(n) || n == u) return; lock (_lock) { bool changed = false; for (int i = 0; i < _timeline.Count; i++) { var e = _timeline[i]; if (e.userId == u && (e.userName == u || e.userName == null)) { e.userName = n; _timeline[i] = e; changed = true; } } if (changed) SaveLog(); } }

        // ================================================================
        //  程序化贴图（圆角矩形/胶囊/圆/四角星）— 仿游戏内置 UI 样式
        // ================================================================

        private static readonly Dictionary<string, Sprite> _sprCache = new Dictionary<string, Sprite>();

        private static Sprite Cached(string key, Func<Sprite> gen)
        {
            Sprite s; if (_sprCache.TryGetValue(key, out s) && s != null) return s;
            s = gen(); _sprCache[key] = s; return s;
        }

        // 圆角矩形（r=短边一半时为胶囊/圆），可选烘焙描边；带 0.5px 抗锯齿
        private static Sprite GenRect(int w, int h, int r, Color fill, Color? border, int bw)
        {
            float hw = w * 0.5f, hh = h * 0.5f;
            int maxR = (int)Mathf.Min(hw, hh); if (r > maxR) r = maxR;
            float oW = hw - r, oH = hh - r;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            Color bd = border.HasValue ? border.Value : fill;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float pxf = x + 0.5f - hw, pyf = y + 0.5f - hh;
                    float qx = Mathf.Max(Mathf.Abs(pxf) - oW, 0f);
                    float qy = Mathf.Max(Mathf.Abs(pyf) - oH, 0f);
                    float sd = Mathf.Sqrt(qx * qx + qy * qy) + Mathf.Min(Mathf.Max(Mathf.Abs(pxf) - oW, Mathf.Abs(pyf) - oH), 0f) - r;
                    float a = Mathf.Clamp01(0.5f - sd);
                    Color c = (border.HasValue && sd >= -bw) ? bd : fill;
                    px[y * w + x] = new Color32((byte)(c.r * 255f), (byte)(c.g * 255f), (byte)(c.b * 255f), (byte)(c.a * a * 255f));
                }
            tex.SetPixels32(px); tex.Apply(false);
            return Sprite.Create(tex, new Rect(0, 0, w, h), new Vector2(0.5f, 0.5f), 1f);
        }

        // 四角星 ✦（白色烘焙，用 Image.color 上色），2x2 子采样抗锯齿
        private static Sprite GenStar(int size)
        {
            float a = 0.30f;
            var vx = new float[] { 0f, a, 1f, a, 0f, -a, -1f, -a };
            var vy = new float[] { 1f, a, 0f, -a, -1f, -a, 0f, a };
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int hit = 0;
                    for (int sy = 0; sy < 2; sy++)
                        for (int sx = 0; sx < 2; sx++)
                        {
                            float nx = ((x + (sx == 0 ? 0.25f : 0.75f)) / size) * 2f - 1f;
                            float ny = ((y + (sy == 0 ? 0.25f : 0.75f)) / size) * 2f - 1f;
                            if (InPoly(vx, vy, nx, ny)) hit++;
                        }
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(hit * 63.75f));
                }
            tex.SetPixels32(px); tex.Apply(false);
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 1f);
        }

        private static bool InPoly(float[] vx, float[] vy, float x, float y)
        {
            bool ins = false;
            for (int i = 0, j = vx.Length - 1; i < vx.Length; j = i++)
                if ((vy[i] > y) != (vy[j] > y) && x < (vx[j] - vx[i]) * (y - vy[i]) / (vy[j] - vy[i]) + vx[i]) ins = !ins;
            return ins;
        }

        private static Sprite SpPanel() => Cached("panel", () => GenRect(480, 560, 16, new Color(0.045f, 0.06f, 0.085f, 0.95f), new Color(1, 1, 1, 0.14f), 1));
        private static Sprite SpX() => Cached("xb", () => GenRect(30, 30, 7, new Color(1, 1, 1, 0.09f), new Color(1, 1, 1, 0.30f), 1));
        private static Sprite SpPill(int w, int h) => Cached("pill" + w + "x" + h, () => GenRect(w, h, h / 2, new Color(0.96f, 0.96f, 0.97f, 1f), null, 0));
        private static Sprite SpCircle(int d) => Cached("circ" + d, () => GenRect(d, d, d / 2, Color.white, null, 0));
        private static Sprite SpStar(int s) => Cached("star" + s, () => GenStar(s));

        // ================================================================
        //  UI 创建 — 仿游戏内置风格：深色圆角面板 + 白字 + 胶囊按钮
        // ================================================================

        private void TryCreateUI()
        {
            try
            {
                if (_uiCanvas != null) return;
                // 1.0.14: use our own ScreenSpaceOverlay canvas instead of grabbing the game's first
                // active Canvas in S_GraffitiModeScene. After the 12-21 UI update the old lookup could
                // pick an inactive / wrong canvas, so the "画布使用记录" entry never showed up.
                var cgo = new GameObject("GraffitiLogCanvas");
                var canvas = cgo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 32100;
                var scaler = cgo.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 0.5f;
                cgo.AddComponent<GraphicRaycaster>();
                _uiCanvas = canvas;
                CreateButton(canvas);
                CreatePanel(canvas);
                _uiCreated = true;
            }
            catch { }
        }

        private void DestroyUI()
        {
            if (_panelRoot != null) { try { GameObject.Destroy(_panelRoot); } catch { } _panelRoot = null; }
            if (_overlay != null) { try { GameObject.Destroy(_overlay); } catch { } _overlay = null; }
            if (_uiCanvas != null) { try { GameObject.Destroy(_uiCanvas.gameObject); } catch { } _uiCanvas = null; }
            var b = GameObject.Find("GraffitiHistoryBtn"); if (b != null) { try { GameObject.Destroy(b); } catch { } }
            _uiCreated = false; _showPanel = false;
            // 1.0.14: the name reader belongs to the graffiti scene; drop it when the canvas UI goes away.
            _nameReader = null; _nameReaderOwner = null;
        }

        private void SetVisible(bool v)
        {
            _showPanel = v;
            if (_overlay != null) _overlay.SetActive(v);
            if (_panelRoot != null) _panelRoot.SetActive(v);
        }

        // ================================================================
        //  按钮 — 左下角
        // ================================================================

        private void CreateButton(Canvas c)
        {
            if (GameObject.Find("GraffitiHistoryBtn") != null) return;

            var go = new GameObject("GraffitiHistoryBtn");
            go.transform.SetParent(c.transform, false);
            var r = go.AddComponent<RectTransform>();
            r.anchorMin = r.anchorMax = new Vector2(0, 0);
            r.pivot = new Vector2(0, 0.5f);
            r.anchoredPosition = new Vector2(20, 100);
            r.sizeDelta = new Vector2(160, 34);

            // 白色胶囊按钮（游戏按钮风格）
            var img = go.AddComponent<Image>();
            img.sprite = SpPill(160, 34); img.type = Image.Type.Simple;

            var btn = go.AddComponent<Button>();
            var cb = btn.colors; cb.normalColor = Color.white; cb.highlightedColor = new Color(0.90f, 0.90f, 0.92f); cb.pressedColor = new Color(0.82f, 0.82f, 0.85f); cb.fadeDuration = 0.08f; btn.colors = cb;
            btn.targetGraphic = img;
            btn.onClick.AddListener(new Action(() => { SetVisible(!_showPanel); if (_showPanel) RefreshUI(); }));

            var to = new GameObject("T"); to.transform.SetParent(go.transform, false);
            var tr = to.AddComponent<RectTransform>(); tr.anchorMin = Vector2.zero; tr.anchorMax = Vector2.one; tr.offsetMin = new Vector2(6, 0); tr.offsetMax = new Vector2(-6, 0);
            var tx = to.AddComponent<Text>(); tx.text = "画布使用记录"; tx.font = FNT; tx.fontSize = 13; tx.fontStyle = FontStyle.Normal; tx.alignment = TextAnchor.MiddleCenter; tx.color = new Color(0.12f, 0.13f, 0.15f);
        }

        // ================================================================
        //  面板
        // ================================================================

        private void CreatePanel(Canvas c)
        {
            if (_panelRoot != null) return;

            // --- 半透明遮罩 ---
            _overlay = new GameObject("Overlay");
            _overlay.transform.SetParent(c.transform, false);
            var ovR = _overlay.AddComponent<RectTransform>(); ovR.anchorMin = Vector2.zero; ovR.anchorMax = Vector2.one; ovR.offsetMin = ovR.offsetMax = Vector2.zero;
            var ovBg = _overlay.AddComponent<Image>(); ovBg.color = new Color(0, 0, 0, 0.5f);
            var ovBtn = _overlay.AddComponent<Button>(); ovBtn.targetGraphic = ovBg;
            ovBtn.onClick.AddListener(new Action(() => SetVisible(false)));

            // --- 面板（游戏风格：深色圆角 + 细描边，无标题栏底色） ---
            _panelRoot = new GameObject("Panel");
            _panelRoot.transform.SetParent(c.transform, false);
            var pr = _panelRoot.AddComponent<RectTransform>();
            pr.anchorMin = pr.anchorMax = new Vector2(0.5f, 0.5f);
            pr.pivot = new Vector2(0.5f, 0.5f);
            pr.anchoredPosition = Vector2.zero;
            pr.sizeDelta = new Vector2(480, 560);

            var pBg = _panelRoot.AddComponent<Image>();
            pBg.sprite = SpPanel(); pBg.type = Image.Type.Simple;

            // 标题 ✦ + 文字
            var st = new GameObject("St"); st.transform.SetParent(_panelRoot.transform, false);
            var stR = st.AddComponent<RectTransform>(); stR.anchorMin = stR.anchorMax = new Vector2(0, 1); stR.pivot = new Vector2(0, 0.5f); stR.anchoredPosition = new Vector2(16, -24); stR.sizeDelta = new Vector2(15, 15);
            var stI = st.AddComponent<Image>(); stI.sprite = SpStar(15); stI.type = Image.Type.Simple; stI.color = Color.white;

            var tt = new GameObject("Title"); tt.transform.SetParent(_panelRoot.transform, false);
            var ttR = tt.AddComponent<RectTransform>(); ttR.anchorMin = new Vector2(0, 1); ttR.anchorMax = new Vector2(1, 1); ttR.pivot = new Vector2(0, 1); ttR.anchoredPosition = new Vector2(38, -11); ttR.sizeDelta = new Vector2(-90, 34);
            var ttTx = tt.AddComponent<Text>(); ttTx.text = "画布使用记录"; ttTx.font = FNT; ttTx.fontSize = 17; ttTx.fontStyle = FontStyle.Normal; ttTx.alignment = TextAnchor.MiddleLeft; ttTx.color = Color.white;

            // X 关闭（右上圆角小方钮）
            var xb = new GameObject("X"); xb.transform.SetParent(_panelRoot.transform, false);
            var xbR = xb.AddComponent<RectTransform>(); xbR.anchorMin = xbR.anchorMax = new Vector2(1, 1); xbR.pivot = new Vector2(1, 1); xbR.anchoredPosition = new Vector2(-12, -9); xbR.sizeDelta = new Vector2(30, 30);
            var xBg = xb.AddComponent<Image>(); xBg.sprite = SpX(); xBg.type = Image.Type.Simple;
            var xBt = xb.AddComponent<Button>(); xBt.targetGraphic = xBg;
            xBt.onClick.AddListener(new Action(() => SetVisible(false)));
            var xt = new GameObject("Xt"); xt.transform.SetParent(xb.transform, false);
            var xtR = xt.AddComponent<RectTransform>(); xtR.anchorMin = Vector2.zero; xtR.anchorMax = Vector2.one; xtR.offsetMin = xtR.offsetMax = Vector2.zero;
            var xtTx = xt.AddComponent<Text>(); xtTx.text = "×"; xtTx.font = FNT; xtTx.fontSize = 17; xtTx.fontStyle = FontStyle.Normal; xtTx.alignment = TextAnchor.MiddleCenter; xtTx.color = Color.white;

            // 标题下分隔线
            Sep(_panelRoot.transform, 46);

            // --- 滚动列表 ---
            var so = new GameObject("Scroll"); so.transform.SetParent(_panelRoot.transform, false);
            var soR = so.AddComponent<RectTransform>(); soR.anchorMin = Vector2.zero; soR.anchorMax = Vector2.one; soR.offsetMin = new Vector2(0, 56); soR.offsetMax = new Vector2(0, -52);
            var sr = so.AddComponent<ScrollRect>(); sr.horizontal = false; sr.vertical = true; sr.movementType = ScrollRect.MovementType.Clamped; sr.scrollSensitivity = 30f;

            var vp = new GameObject("VP"); vp.transform.SetParent(so.transform, false);
            var vpR = vp.AddComponent<RectTransform>(); vpR.anchorMin = Vector2.zero; vpR.anchorMax = Vector2.one; vpR.offsetMin = vpR.offsetMax = Vector2.zero;
            vp.AddComponent<Image>().color = new Color(0, 0, 0, 0.01f);
            vp.AddComponent<Mask>().showMaskGraphic = false;
            sr.viewport = vpR;

            var ct = new GameObject("CT"); ct.transform.SetParent(vp.transform, false);
            var ctR = ct.AddComponent<RectTransform>(); ctR.anchorMin = new Vector2(0, 1); ctR.anchorMax = new Vector2(1, 1); ctR.pivot = new Vector2(0.5f, 1); ctR.offsetMin = ctR.offsetMax = Vector2.zero;
            ct.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var lg = ct.AddComponent<VerticalLayoutGroup>(); lg.childForceExpandWidth = true; lg.childForceExpandHeight = false; lg.childControlWidth = true; lg.childControlHeight = true; lg.spacing = 2; lg.padding = new RectOffset(6, 6, 4, 4);
            sr.content = ctR;
            _listContent = ct;

            // 右侧细滚动条（常驻，游戏风格）
            var sbGo = new GameObject("SB"); sbGo.transform.SetParent(so.transform, false);
            var sbR2 = sbGo.AddComponent<RectTransform>(); sbR2.anchorMin = new Vector2(1, 0); sbR2.anchorMax = Vector2.one; sbR2.offsetMin = new Vector2(-9, 8); sbR2.offsetMax = new Vector2(-3, -8);
            var sb = sbGo.AddComponent<Scrollbar>(); sb.direction = Scrollbar.Direction.BottomToTop;
            var sld = new GameObject("Sliding"); sld.transform.SetParent(sbGo.transform, false);
            var sldR = sld.AddComponent<RectTransform>(); sldR.anchorMin = Vector2.zero; sldR.anchorMax = Vector2.one; sldR.offsetMin = sldR.offsetMax = Vector2.zero;
            var hd = new GameObject("Handle"); hd.transform.SetParent(sld.transform, false);
            var hdR = hd.AddComponent<RectTransform>(); hdR.anchorMin = Vector2.zero; hdR.anchorMax = Vector2.one; hdR.offsetMin = hdR.offsetMax = Vector2.zero;
            var hdI = hd.AddComponent<Image>(); hdI.color = new Color(1, 1, 1, 0.35f);
            sb.handleRect = hdR; sb.targetGraphic = hdI;
            sr.verticalScrollbar = sb; sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.Permanent;

            // 空提示
            _emptyText = new GameObject("Empty"); _emptyText.transform.SetParent(ct.transform, false);
            var er = _emptyText.AddComponent<RectTransform>(); er.sizeDelta = new Vector2(0, 40);
            _emptyText.AddComponent<LayoutElement>().preferredHeight = 40;
            var et = _emptyText.AddComponent<Text>(); et.text = "暂无画布使用记录"; et.font = FNT; et.fontSize = 13; et.alignment = TextAnchor.MiddleCenter; et.color = new Color(0.62f, 0.64f, 0.68f);

            // --- 底部：白色胶囊 ✦ 关闭 ✦（不再显示"仅房主可查看"提示） ---
            var cb2 = new GameObject("CloseBtn"); cb2.transform.SetParent(_panelRoot.transform, false);
            var cb2R = cb2.AddComponent<RectTransform>(); cb2R.anchorMin = cb2R.anchorMax = new Vector2(1, 0); cb2R.pivot = new Vector2(1, 0); cb2R.anchoredPosition = new Vector2(-14, 14); cb2R.sizeDelta = new Vector2(110, 36);
            var cb2Bg = cb2.AddComponent<Image>(); cb2Bg.sprite = SpPill(110, 36); cb2Bg.type = Image.Type.Simple;
            var cb2Bt = cb2.AddComponent<Button>(); cb2Bt.targetGraphic = cb2Bg;
            var cbCol = cb2Bt.colors; cbCol.normalColor = Color.white; cbCol.highlightedColor = new Color(0.90f, 0.90f, 0.92f); cbCol.pressedColor = new Color(0.82f, 0.82f, 0.85f); cbCol.fadeDuration = 0.08f; cb2Bt.colors = cbCol;
            cb2Bt.onClick.AddListener(new Action(() => SetVisible(false)));
            StarAt(cb2.transform, new Vector2(16, 18));
            StarAt(cb2.transform, new Vector2(94, 18));
            var cb2Tx = new GameObject("L"); cb2Tx.transform.SetParent(cb2.transform, false);
            var cb2TxR = cb2Tx.AddComponent<RectTransform>(); cb2TxR.anchorMin = Vector2.zero; cb2TxR.anchorMax = Vector2.one; cb2TxR.offsetMin = cb2TxR.offsetMax = Vector2.zero;
            var cb2TxT = cb2Tx.AddComponent<Text>(); cb2TxT.text = "关闭"; cb2TxT.font = FNT; cb2TxT.fontSize = 14; cb2TxT.fontStyle = FontStyle.Normal; cb2TxT.alignment = TextAnchor.MiddleCenter; cb2TxT.color = new Color(0.10f, 0.11f, 0.13f);

            _panelRoot.SetActive(false);
            _overlay.SetActive(false);
        }

        // 胶囊按钮上的 ✦ 装饰
        private static void StarAt(Transform p, Vector2 pos)
        {
            var g = new GameObject("St"); g.transform.SetParent(p, false);
            var r = g.AddComponent<RectTransform>(); r.anchorMin = r.anchorMax = Vector2.zero; r.pivot = new Vector2(0.5f, 0.5f); r.anchoredPosition = pos; r.sizeDelta = new Vector2(10, 10);
            var i = g.AddComponent<Image>(); i.sprite = SpStar(10); i.type = Image.Type.Simple; i.color = new Color(0.55f, 0.55f, 0.60f);
        }

        private static void Sep(Transform p, float y)
        {
            var s = new GameObject("S"); s.transform.SetParent(p, false);
            var r = s.AddComponent<RectTransform>(); r.anchorMin = new Vector2(0, 1); r.anchorMax = new Vector2(1, 1); r.pivot = new Vector2(0.5f, 1); r.anchoredPosition = new Vector2(0, -y); r.sizeDelta = new Vector2(0, 1);
            s.AddComponent<Image>().color = new Color(1, 1, 1, 0.10f);
        }

        // ================================================================
        //  刷新列表
        // ================================================================

        private static void RefreshUI()
        {
            if (_listContent == null) return;
            for (int i = _listContent.transform.childCount - 1; i >= 0; i--)
            { var ch = _listContent.transform.GetChild(i); if (ch != null && ch.gameObject != _emptyText) GameObject.Destroy(ch.gameObject); }
            lock (_lock)
            {
                if (_timeline.Count == 0) { if (_emptyText != null) _emptyText.SetActive(true); return; }
                if (_emptyText != null) _emptyText.SetActive(false);
                int idx = 0;
                for (int i = _timeline.Count - 1; i >= 0; i--) AddItem(_timeline[i], idx++);
            }
        }

        private static void AddItem(EntryRecord r, int idx)
        {
            if (_listContent == null) return;
            float h = 62f;

            var go = new GameObject("I"); go.transform.SetParent(_listContent.transform, false);
            var gr = go.AddComponent<RectTransform>();
            gr.anchorMin = new Vector2(0, 1); gr.anchorMax = new Vector2(1, 1); gr.pivot = new Vector2(0.5f, 1);
            gr.sizeDelta = new Vector2(0, h);
            go.AddComponent<LayoutElement>().preferredHeight = h;

            // 头像 — 左侧圆形（游戏风格）
            var av = new GameObject("A"); av.transform.SetParent(go.transform, false);
            var ar = av.AddComponent<RectTransform>();
            ar.anchorMin = ar.anchorMax = new Vector2(0, 0.5f); ar.pivot = new Vector2(0, 0.5f);
            ar.anchoredPosition = new Vector2(14, 0); ar.sizeDelta = new Vector2(40, 40);
            var avI = av.AddComponent<Image>();
            avI.sprite = SpCircle(40); avI.type = Image.Type.Simple;
            av.AddComponent<Mask>().showMaskGraphic = false;
            var avC = new GameObject("C"); avC.transform.SetParent(av.transform, false);
            var avCR = avC.AddComponent<RectTransform>(); avCR.anchorMin = Vector2.zero; avCR.anchorMax = Vector2.one; avCR.offsetMin = avCR.offsetMax = Vector2.zero;
            var avCI = avC.AddComponent<Image>(); avCI.type = Image.Type.Simple; avCI.preserveAspect = true;
            var spr = GetSpr(r.userId);
            if (spr != null) { avCI.sprite = spr; avCI.color = Color.white; } else avCI.color = new Color(0.16f, 0.24f, 0.35f);

            // 用户名 — 白色常规字重
            var nm = new GameObject("N"); nm.transform.SetParent(go.transform, false);
            var nr = nm.AddComponent<RectTransform>();
            nr.anchorMin = new Vector2(0, 0.5f); nr.anchorMax = new Vector2(1, 0.5f); nr.pivot = new Vector2(0, 1);
            nr.anchoredPosition = new Vector2(66, 16); nr.sizeDelta = new Vector2(-80, 24);
            var nmT = nm.AddComponent<Text>(); nmT.text = r.userName ?? r.userId; nmT.font = FNT; nmT.fontSize = 15; nmT.fontStyle = FontStyle.Normal; nmT.alignment = TextAnchor.MiddleLeft; nmT.color = Color.white;

            // 状态 — IN/OUT 时间（标签红绿上色：IN 绿 / OUT 红，时间保持白字）
            var st = new GameObject("S"); st.transform.SetParent(go.transform, false);
            var sr2 = st.AddComponent<RectTransform>();
            sr2.anchorMin = new Vector2(0, 0.5f); sr2.anchorMax = new Vector2(1, 0.5f); sr2.pivot = new Vector2(0, 1);
            sr2.anchoredPosition = new Vector2(66, -8); sr2.sizeDelta = new Vector2(-80, 20);
            var stT = st.AddComponent<Text>();
            stT.text = r.isJoin ? $"<color=#61D97A>IN:</color> {r.time:HH:mm}" : $"<color=#FF7A7A>OUT:</color> {r.time:HH:mm}";
            stT.font = FNT; stT.fontSize = 13; stT.alignment = TextAnchor.MiddleLeft; stT.supportRichText = true;
            stT.color = new Color(1, 1, 1, 0.92f);

            // 行分隔线
            var sp = new GameObject("Sp"); sp.transform.SetParent(go.transform, false);
            var spR = sp.AddComponent<RectTransform>(); spR.anchorMin = new Vector2(0, 0); spR.anchorMax = new Vector2(1, 0); spR.pivot = new Vector2(0.5f, 0); spR.anchoredPosition = Vector2.zero; spR.sizeDelta = new Vector2(0, 1);
            sp.AddComponent<Image>().color = new Color(1, 1, 1, 0.16f);
        }

        // ================================================================
        //  头像
        // ================================================================

        private static Sprite GetSpr(string u)
        {
            bool own = !string.IsNullOrEmpty(_myId) && u == _myId;
            if (!_profileCache.ContainsKey(u))
            {
                if (!own) return null;
                _profileCache[u] = new UserProfileCache();   // 1.0.14: 自己还没收到资料消息时也允许走本地缩略图
            }
            var c = _profileCache[u];
            if (c.avatarTexture != null) return Sprite.Create(c.avatarTexture, new Rect(0, 0, c.avatarTexture.width, c.avatarTexture.height), new Vector2(0.5f, 0.5f));
            if (c.iconBytes != null && c.iconBytes.Length > 0)
            {
                try { var t = new Texture2D(2, 2, TextureFormat.RGBA32, false); if (ImageConversion.LoadImage(t, c.iconBytes)) { var nc = c; nc.avatarTexture = t; _profileCache[u] = nc; return Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f)); } } catch { }
            }
            try
            {
                // 1.0.14: 自己的本地缩略图目录按 SteamID64 命名（SteamCloudSynced\<SteamID64>\AvatarSlotThumbnailImage），
                // 不是房间 32 位 uid；别人仍按 uid 兜底（通常目录不存在）。
                if (!own || !string.IsNullOrEmpty(_mySteamId))
                {
                    string folder = own ? _mySteamId : u;
                    string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low", "gogh Japan", "gogh", "SteamCloudSynced", folder, "AvatarSlotThumbnailImage");
                    if (Directory.Exists(p))
                    {
                        string pick = null;
                        if (own && _ownSlot >= 0) { string fp = Path.Combine(p, _ownSlot + "_at.png"); if (File.Exists(fp)) pick = fp; }   // 自己：优先当前槽位缩略图
                        if (pick == null)
                        {
                            var fs = Directory.GetFiles(p, "*_at.png");
                            if (fs.Length > 0)
                            {
                                if (own) Array.Sort(fs, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                                pick = fs[0];
                            }
                        }
                        if (pick != null) { var b = File.ReadAllBytes(pick); var t = new Texture2D(2, 2, TextureFormat.RGBA32, false); if (ImageConversion.LoadImage(t, b)) { var nc = c; nc.avatarTexture = t; _profileCache[u] = nc; return Sprite.Create(t, new Rect(0, 0, t.width, t.height), new Vector2(0.5f, 0.5f)); } }
                    }
                }
            }
            catch { }
            return null;
        }

        // ================================================================
        //  存档
        // ================================================================

        private static void SaveLog()
        {
            try
            {
                var l = new List<string> { "{", "  \"entries\": [" };
                lock (_lock) { for (int i = 0; i < _timeline.Count; i++) { var r = _timeline[i]; if (i > 0) l.Add(","); l.Add($"    {{\"id\":\"{Esc(r.userId)}\",\"name\":\"{Esc(r.userName)}\",\"join\":{(r.isJoin ? "true" : "false")},\"time\":\"{r.time:O}\"}}"); } }
                l.Add("  ]"); l.Add("}");
                File.WriteAllText(Path.Combine(SAVE_DIR, SAVE_FILE), string.Join("\n", l));
            }
            catch { }
        }

        private static void LoadLog()
        {
            try
            {
                string p = Path.Combine(SAVE_DIR, SAVE_FILE); if (!File.Exists(p)) return;
                string j = File.ReadAllText(p); lock (_lock) { _timeline.Clear(); int idx = 0; while (true) { int si = j.IndexOf("\"id\":", idx); if (si < 0) break; string uid = EJ(j, si); string nm = EJ(j, j.IndexOf("\"name\":", si)); bool ij = true; int ji = j.IndexOf("\"join\":", si); if (ji > 0) ij = j.Substring(ji + 7).Trim().Split(',')[0].Trim() == "true"; string ts = EJ(j, j.IndexOf("\"time\":", si)); DateTime.TryParse(ts, out DateTime t); if (!string.IsNullOrEmpty(uid)) _timeline.Add(new EntryRecord { userId = uid, userName = nm ?? uid, isJoin = ij, time = t }); idx = si + 10; } }
            }
            catch { }
        }

        private static string EJ(string j, int k) { if (k < 0) return null; int c = j.IndexOf(':', k); if (c < 0) return null; int s = j.IndexOf('"', c + 1); if (s < 0) return null; int e = j.IndexOf('"', s + 1); return e > s ? j.Substring(s + 1, e - s - 1) : null; }
        private static string Esc(string s) => s == null ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
