using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

// xlzHost —— 小栗子 C# 插件宿主
// 只做三件事：加载插件 dll / 把框架事件送进插件回调 / 把插件 API 调用翻译成 stdio 消息。
// 插件需要 SDK.dll、Unity、Newtonsoft，启动前从本目录 lib 预加载。
namespace XlzHost
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct PrivateEvent
    {
        public long SenderQQ;
        public long ThisQQ;
        public uint MessageReq;
        public long MessageSeq;
        public uint MessageReceiveTime;
        public long MessageGroupQQ;
        public uint MessageSendTime;
        public long MessageRandom;
        public uint MessageClip;
        public uint MessageClipCount;
        public long MessageClipID;
        public IntPtr MessageContent;
        public uint BubbleID;
        public int MessageType;
        public int MessageSubType;
        public int MessageSubTemporaryType;
        public uint RedEnvelopeType;
        public IntPtr SessionToken;
        public long SourceEventQQ;
        public IntPtr SourceEventQQName;
        public IntPtr FileID;
        public IntPtr FileMD5;
        public IntPtr FileName;
        public long MsgGroupId;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct GroupEvent
    {
        public long SenderQQ;
        public long ThisQQ;
        public int MessageReq;
        public int MessageReceiveTime;
        public long MessageGroupQQ;
        public IntPtr SourceGroupName;
        public IntPtr SenderNickname;
        public int MessageSendTime;
        public long MessageRandom;
        public int MessageClip;
        public int MessageClipCount;
        public long MessageClipID;
        public int MessageType;
        public IntPtr SenderTitle;
        public IntPtr MessageContent;
        public IntPtr ReplyMessageContent;
        public int BubbleID;
        public int GroupChatLevel;
        public int PendantID;
        public IntPtr AnonymousNickname;
        public IntPtr AnonymousFalg;
        public IntPtr ReservedParameters;
        public long AnonymousId;
        public int FontId;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DSendPrivate(string pkey, long thisQQ, long senderQQ, [MarshalAs(UnmanagedType.LPStr)] string content, ref long random, ref uint req);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DSendGroup(string pkey, long thisQQ, long groupQQ, [MarshalAs(UnmanagedType.LPStr)] string content, bool anonymous);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DSendTemp(string pkey, long thisQQ, long groupQQ, long otherQQ, [MarshalAs(UnmanagedType.LPStr)] string content, ref long random, ref int req);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DLog(string pkey, [MarshalAs(UnmanagedType.LPStr)] string msg, int textColor, int bgColor);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DDataDir(string pkey);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DNameCache(string pkey, long qq);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DNameForce(string pkey, long thisQQ, [MarshalAs(UnmanagedType.LPStr)] string otherQQ);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr DGroupNick(string pkey, long thisQQ, long groupQQ, long otherQQ);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int DIntCallback(IntPtr data);

    static class Program
    {
        static string pluginPath;
        static string pluginKey = "vanbot";
        static string dataDir;
        static long thisQQ;
        static object writeLock = new object();
        static bool running = true;
        static Dictionary<string, object> apiDelegates = new Dictionary<string, object>();
        static IntPtr dataDirPtr;
        static IntPtr botQQPtr;

        [STAThread]
        static int Main(string[] args)
        {
            pluginPath = Arg(args, "--plugin");
            dataDir = Arg(args, "--data");
            string qq = Arg(args, "--qq");
            if (pluginPath == null || !File.Exists(pluginPath))
            {
                Console.WriteLine(Json("log", "msg", "缺少插件 dll: " + (pluginPath ?? "")));
                return 2;
            }
            long.TryParse(qq ?? "0", out thisQQ);
            pluginKey = "xlz:" + (qq ?? "0");
            if (dataDir == null || dataDir.Length == 0) dataDir = Path.Combine(Path.GetTempPath(), "xlz-" + thisQQ);
            Directory.CreateDirectory(dataDir);
            Directory.SetCurrentDirectory(dataDir);
            dataDirPtr = Marshal.StringToHGlobalAnsi(dataDir);
            // 框架 QQ 全程不变，指针只建一次；每次返回新指针会让插件侧的字符串持续泄漏
            botQQPtr = Marshal.StringToHGlobalAnsi(thisQQ.ToString(CultureInfo.InvariantCulture));

            try
            {
                Preload();
                Assembly asm = Assembly.LoadFrom(Path.GetFullPath(pluginPath));
                MethodInfo entry = FindEntry(asm);
                if (entry == null)
                {
                    Console.WriteLine(Json("log", "msg", "找不到 RobotCore.AppRun.apprun(string,string) 入口"));
                    return 3;
                }
                string apiJson = BuildApiTable();
                string meta = (string)entry.Invoke(null, new object[] { apiJson, pluginKey });
                if (meta == null || meta.IndexOf("groupmsaddres", StringComparison.Ordinal) < 0)
                {
                    Console.WriteLine(Json("log", "msg", "插件 apprun 返回异常: " + (meta ?? "null")));
                    return 4;
                }
                lastMeta = meta;
                string name = Field(meta, "appname");
                string author = Field(meta, "author");
                string ver = Field(meta, "appv");
                Console.WriteLine(Json("ready", "name", name, "desc", (author.Length > 0 ? author + " / " : "") + ver, "qq", thisQQ.ToString()));
                InvokeLong(meta, "useproaddres");
            }
            catch (Exception ex)
            {
                Console.WriteLine(Json("log", "msg", "加载失败: " + Flatten(ex)));
                return 5;
            }

            string line;
            while (running && (line = Console.ReadLine()) != null)
            {
                try
                {
                    if (line.Trim().Length == 0) continue;
                    JObject o = JObject.Parse(line);
                    string cmd = Str(o, "cmd");
                    if (cmd == "exit") break;
                    if (cmd == "group") PushGroup(o);
                    else if (cmd == "private") PushPrivate(o);
                }
                catch (Exception ex)
                {
                    Emit(Json("log", "msg", "事件解析失败: " + Flatten(ex)));
                }
            }
            try { InvokeLong(null, "banproaddres"); } catch { }
            return 0;
        }

        static string Arg(string[] a, string key)
        {
            for (int i = 0; i + 1 < a.Length; i++) if (a[i] == key) return a[i + 1];
            return null;
        }

        static void Preload()
        {
            foreach (string n in new string[] { "Newtonsoft.Json", "Unity.Abstractions", "Unity.Container", "SDK" })
            {
                try { Assembly.Load(n); } catch { }
            }
        }

        static MethodInfo FindEntry(Assembly asm)
        {
            Type t = asm.GetType("RobotCore.AppRun", false);
            if (t != null)
            {
                MethodInfo m = t.GetMethod("apprun", BindingFlags.Public | BindingFlags.Static);
                if (m != null && m.GetParameters().Length == 2) return m;
            }
            foreach (Type ty in asm.GetTypes())
            {
                MethodInfo m = ty.GetMethod("apprun", BindingFlags.Public | BindingFlags.Static);
                if (m != null && m.GetParameters().Length == 2 && m.ReturnType == typeof(string)) return m;
            }
            return null;
        }

        static string Field(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return "";
            string s = Regex.Unescape(m.Groups[1].Value);
            return s;
        }

        static void InvokeLong(string json, string key)
        {
            if (json == null) return;
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(\\d+)");
            if (!m.Success) return;
            long addr = long.Parse(m.Groups[1].Value);
            if (addr == 0) return;
            Delegate cb = Marshal.GetDelegateForFunctionPointer(new IntPtr((int)addr), typeof(DIntCallback));
            if (cb.Method.GetParameters().Length == 0) cb.DynamicInvoke(new object[0]);
            else cb.DynamicInvoke(new object[] { IntPtr.Zero });
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAlloc(IntPtr addr, uint size, uint allocType, uint protect);

        static List<IntPtr> thunks = new List<IntPtr>();

        // 把托管委托包成一段原生 jmp 桩：
        // 插件那边用 GetDelegateForFunctionPointer 取到的就是普通原生函数，
        // 不会撞上 CLR 的“同一地址返回原委托对象”缓存（否则类型对不上）。
        static IntPtr NativeThunk(object d)
        {
            IntPtr target = Marshal.GetFunctionPointerForDelegate((Delegate)d);
            IntPtr mem = VirtualAlloc(IntPtr.Zero, 16, 0x1000 | 0x2000, 0x40);
            if (mem == IntPtr.Zero) throw new InvalidOperationException("VirtualAlloc 失败");
            // mov eax, target ; jmp eax
            byte[] code = new byte[10];
            code[0] = 0xB8;
            int addr = target.ToInt32();
            code[1] = (byte)(addr & 0xFF);
            code[2] = (byte)((addr >> 8) & 0xFF);
            code[3] = (byte)((addr >> 16) & 0xFF);
            code[4] = (byte)((addr >> 24) & 0xFF);
            code[5] = 0xFF;
            code[6] = 0xE0;
            Marshal.Copy(code, 0, mem, code.Length);
            thunks.Add(mem);
            return mem;
        }

        static IntPtr Keep(string key, object d)
        {
            apiDelegates[key] = d;
            return NativeThunk(d);
        }

        static string BuildApiTable()
        {
            Dictionary<string, IntPtr> t = new Dictionary<string, IntPtr>();
            DLog log = delegate(string p, string s, int fg, int bg) { Emit(Json("log", "msg", s)); return Zero(); };
            DSendPrivate sp = delegate(string p, long self, long user, string s, ref long rnd, ref uint req)
            {
                Emit(Json("send_private", "user", user.ToString(), "msg", s));
                return Zero();
            };
            DSendGroup sg = delegate(string p, long self, long group, string s, bool anon)
            {
                Emit(Json("send_group", "group", group.ToString(), "msg", s));
                return Zero();
            };
            DSendTemp st = delegate(string p, long self, long group, long user, string s, ref long rnd, ref int req)
            {
                Emit(Json("send_temp", "group", group.ToString(), "user", user.ToString(), "msg", s));
                return Zero();
            };
            DDataDir dd = delegate(string p) { return dataDirPtr; };
            DDataDir bq = delegate(string p) { return botQQPtr; };
            DNameCache nc = delegate(string p, long q) { return Ansi(""); };
            DNameForce nf = delegate(string p, long self, string q) { return Ansi(""); };
            DGroupNick gn = delegate(string p, long self, long g, long u) { return Ansi(""); };

            t["输出日志"] = Keep("输出日志", log);
            t["发送好友消息"] = Keep("发送好友消息", sp);
            t["发送群消息"] = Keep("发送群消息", sg);
            t["发送群临时消息"] = Keep("发送群临时消息", st);
            t["取插件数据目录"] = Keep("取插件数据目录", dd);
            t["取框架QQ"] = Keep("取框架QQ", bq);
            t["取昵称_从缓存"] = Keep("取昵称_从缓存", nc);
            t["取群名称_从缓存"] = Keep("取群名称_从缓存", nc);
            t["强制取昵称"] = Keep("强制取昵称", nf);
            t["取群名片"] = Keep("取群名片", gn);

            StringBuilder sb = new StringBuilder("{");
            bool first = true;
            foreach (KeyValuePair<string, IntPtr> kv in t)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(Escape(kv.Key)).Append("\":").Append(kv.Value.ToInt32());
            }
            sb.Append('}');
            return sb.ToString();
        }

        static IntPtr Ansi(string s)
        {
            return Marshal.StringToHGlobalAnsi(s ?? "");
        }

        static IntPtr Zero()
        {
            return Ansi("0");
        }

        static void PushPrivate(JObject o)
        {
            string msg = Str(o, "msg");
            IntPtr pMsg = Ansi(msg);
            PrivateEvent e = new PrivateEvent();
            e.SenderQQ = Long(o, "user");
            e.ThisQQ = thisQQ;
            e.MessageReq = (uint)Long(o, "req");
            e.MessageSeq = Long(o, "seq");
            e.MessageReceiveTime = (uint)Now();
            e.MessageGroupQQ = Long(o, "group");
            e.MessageSendTime = (uint)Now();
            e.MessageRandom = Long(o, "random");
            e.MessageClip = 1;
            e.MessageClipCount = 1;
            e.MessageClipID = 0;
            e.MessageContent = pMsg;
            e.BubbleID = 0;
            e.MessageType = (int)Long(o, "mtype");
            if (e.MessageType == 0) e.MessageType = 166;
            e.MessageSubType = (int)Long(o, "msub");
            e.MessageSubTemporaryType = (int)Long(o, "mtemp");
            e.RedEnvelopeType = 0;
            e.SessionToken = IntPtr.Zero;
            e.SourceEventQQ = 0;
            e.SourceEventQQName = IntPtr.Zero;
            e.FileID = IntPtr.Zero;
            e.FileMD5 = IntPtr.Zero;
            e.FileName = IntPtr.Zero;
            e.MsgGroupId = Long(o, "group");

            CallStruct("friendmsaddres", e, typeof(PrivateEvent));
            Marshal.FreeHGlobal(pMsg);
        }

        static void PushGroup(JObject o)
        {
            string msg = Str(o, "msg");
            string card = Str(o, "card");
            string groupName = Str(o, "groupname");
            IntPtr pMsg = Ansi(msg);
            IntPtr pCard = Ansi(card);
            IntPtr pGroupName = Ansi(groupName);
            GroupEvent e = new GroupEvent();
            e.SenderQQ = Long(o, "user");
            e.ThisQQ = thisQQ;
            e.MessageReq = (int)Long(o, "req");
            e.MessageReceiveTime = (int)Now();
            e.MessageGroupQQ = Long(o, "group");
            e.SourceGroupName = pGroupName;
            e.SenderNickname = pCard;
            e.MessageSendTime = (int)Now();
            e.MessageRandom = Long(o, "random");
            e.MessageClip = 1;
            e.MessageClipCount = 1;
            e.MessageClipID = 0;
            e.MessageType = (int)Long(o, "mtype");
            if (e.MessageType == 0) e.MessageType = 134;
            e.SenderTitle = IntPtr.Zero;
            e.MessageContent = pMsg;
            e.ReplyMessageContent = IntPtr.Zero;
            e.BubbleID = 0;
            e.GroupChatLevel = 0;
            e.PendantID = 0;
            e.AnonymousNickname = IntPtr.Zero;
            e.AnonymousFalg = IntPtr.Zero;
            e.ReservedParameters = IntPtr.Zero;
            e.AnonymousId = 0;
            e.FontId = 0;

            CallStruct("groupmsaddres", e, typeof(GroupEvent));
            Marshal.FreeHGlobal(pMsg);
            Marshal.FreeHGlobal(pCard);
            Marshal.FreeHGlobal(pGroupName);
        }

        static void CallStruct(string key, object boxed, Type type)
        {
            Match m = Regex.Match(lastMeta, "\"" + key + "\"\\s*:\\s*(\\d+)");
            if (!m.Success) return;
            long addr = long.Parse(m.Groups[1].Value);
            if (addr == 0) return;
            IntPtr mem = Marshal.AllocHGlobal(Marshal.SizeOf(type));
            try
            {
                Marshal.StructureToPtr(boxed, mem, false);
                Delegate cb = Marshal.GetDelegateForFunctionPointer(new IntPtr((int)addr), typeof(DIntCallback));
                cb.DynamicInvoke(new object[] { mem });            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        static string lastMeta;

        static long Long(JObject o, string k)
        {
            JToken t = o[k];
            if (t == null) return 0;
            try { return Convert.ToInt64(t.ToString(), CultureInfo.InvariantCulture); } catch { return 0; }
        }

        static string Str(JObject o, string k)
        {
            JToken t = o[k];
            return t == null ? "" : t.ToString();
        }

        static long Now()
        {
            return DateTime.Now.Ticks / TimeSpan.TicksPerSecond;
        }

        static void Emit(string line)
        {
            lock (writeLock)
            {
                Console.Out.WriteLine(line);
                Console.Out.Flush();
            }
        }

        static string Json(string type, params string[] kv)
        {
            StringBuilder sb = new StringBuilder("{\"type\":\"").Append(type).Append('"');
            for (int i = 0; i + 1 < kv.Length; i += 2)
            {
                sb.Append(",\"").Append(kv[i]).Append("\":\"").Append(Escape(kv[i + 1])).Append('"');
            }
            sb.Append('}');
            return sb.ToString();
        }

        static string Escape(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string Flatten(Exception ex)
        {
            StringBuilder sb = new StringBuilder();
            Exception e = ex;
            while (e != null)
            {
                if (sb.Length > 0) sb.Append(" <- ");
                sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
                e = e.InnerException;
            }
            return sb.ToString();
        }
    }
}
