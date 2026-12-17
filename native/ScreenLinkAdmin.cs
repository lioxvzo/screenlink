// ScreenLinkAdmin – Helfer für Admin-Abfragen (UAC) während einer Fernsteuerung.
//
// launch  : (normaler Nutzer) startet sich selbst per UAC als "elevate". Exit 0 = ok, 2 = abgelehnt.
// elevate : (Admin) kopiert sich nach Program Files, startet einen temporären Dienst, räumt danach auf.
// Dienst  : (SYSTEM) startet "worker" in der Sitzung des Nutzers.
// worker  : (SYSTEM, Nutzersitzung) überträgt den UAC-Desktop und führt Eingaben aus.
//           Endet, sobald ScreenLink die Pipe schließt. Sperr- und Anmeldebildschirm sind ausgenommen.
//
// Muss mit csc.exe aus .NET Framework 4 (C# 5) übersetzbar bleiben.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

[assembly: AssemblyTitle("ScreenLink Admin-Helfer")]
[assembly: AssemblyProduct("ScreenLink")]
[assembly: AssemblyVersion("1.2.0.0")]

static class Program
{
    internal const string ServiceId = "ScreenLinkAdmin";

    static int Main(string[] args)
    {
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        if (args.Length == 1 && args[0] == "service") { ServiceBase.Run(new HelperService()); return 0; }
        if (args.Length < 3 || !Valid(args[1]) || !Valid(args[2])) return 64;
        try
        {
            switch (args[0])
            {
                case "launch": return Launch(args[1], args[2]);
                case "elevate": return Elevated.Run(args[1], args[2]);
                case "worker": return new Worker(args[1], args[2], args.Length > 3 && args[3] == "test").Run();
            }
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        return 64;
    }

    internal static bool Valid(string s) { return Regex.IsMatch(s, "^[a-z0-9-]{16,80}$"); }
    internal static string Self { get { return Assembly.GetExecutingAssembly().Location; } }

    static int Launch(string pipe, string token)
    {
        var psi = new ProcessStartInfo(Self, "elevate " + pipe + " " + token);
        psi.UseShellExecute = true;
        psi.Verb = "runas";
        try { Process.Start(psi); return 0; }
        catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode == 1223 ? 2 : 1; }
    }
}

// ---------- Admin: temporären Dienst einrichten und wieder entfernen ----------
static class Elevated
{
    public static int Run(string pipe, string token)
    {
        bool first;
        using (new Mutex(true, "Global\\ScreenLinkAdminSetup-" + pipe, out first))
        {
            if (!first) return 1;
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ScreenLink Admin");
            string exe = Path.Combine(dir, "ScreenLinkAdmin.exe");
            IntPtr scm = Native.OpenSCManager(null, null, 0xF003F);
            if (scm == IntPtr.Zero) return 5;
            IntPtr svc = IntPtr.Zero;
            try
            {
                RemoveOld(scm);
                Directory.CreateDirectory(dir);
                Retry(delegate { File.Copy(Program.Self, exe, true); });
                svc = Native.CreateService(scm, Program.ServiceId, "ScreenLink Admin-Abfragen (temporär)", 0xF01FF,
                    0x10, 3, 1, "\"" + exe + "\" service", null, IntPtr.Zero, null, null, null);
                if (svc == IntPtr.Zero) return 6;
                int session = Process.GetCurrentProcess().SessionId;
                using (var sc = new ServiceController(Program.ServiceId))
                {
                    sc.Start(new string[] { pipe, token, session.ToString() });
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
                    sc.WaitForStatus(ServiceControllerStatus.Stopped);
                }
                return 0;
            }
            finally
            {
                if (svc != IntPtr.Zero) { Native.DeleteService(svc); Native.CloseServiceHandle(svc); }
                Native.CloseServiceHandle(scm);
                try { Retry(delegate { if (File.Exists(exe)) File.Delete(exe); }); Directory.Delete(dir); } catch { }
            }
        }
    }

    static void RemoveOld(IntPtr scm)
    {
        IntPtr old = Native.OpenService(scm, Program.ServiceId, 0xF01FF);
        if (old == IntPtr.Zero) return;
        try
        {
            using (var sc = new ServiceController(Program.ServiceId))
            {
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    try { sc.Stop(); } catch { }
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                }
            }
        }
        catch { }
        Native.DeleteService(old);
        Native.CloseServiceHandle(old);
        Thread.Sleep(1500); // der alte Setup-Prozess gibt seine Handles frei
    }

    static void Retry(Action a)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return; }
            catch (Exception) { if (i >= 15) throw; Thread.Sleep(200); }
        }
    }
}

// ---------- Dienst (SYSTEM): Worker in der Nutzersitzung starten ----------
class HelperService : ServiceBase
{
    Process worker;

    public HelperService() { ServiceName = Program.ServiceId; CanStop = true; }

    protected override void OnStart(string[] args)
    {
        if (args.Length != 3 || !Program.Valid(args[0]) || !Program.Valid(args[1])) throw new ArgumentException("args");
        int session = int.Parse(args[2]);
        worker = StartInSession(session, "worker " + args[0] + " " + args[1]);
        var t = new Thread(delegate() { worker.WaitForExit(); Stop(); });
        t.IsBackground = true;
        t.Start();
    }

    protected override void OnStop()
    {
        try { if (worker != null && !worker.HasExited) worker.Kill(); } catch { }
    }

    static Process StartInSession(int session, string arguments)
    {
        IntPtr own, dup;
        if (!Native.OpenProcessToken(Native.GetCurrentProcess(), 0xF01FF, out own)) throw new System.ComponentModel.Win32Exception();
        if (!Native.DuplicateTokenEx(own, 0x02000000, IntPtr.Zero, 2, 1, out dup)) throw new System.ComponentModel.Win32Exception();
        if (!Native.SetTokenInformation(dup, 12, ref session, 4)) throw new System.ComponentModel.Win32Exception();
        var si = new Native.STARTUPINFO();
        si.cb = Marshal.SizeOf(si);
        si.lpDesktop = "winsta0\\default";
        Native.PROCESS_INFORMATION pi;
        var cmd = new StringBuilder("\"" + Program.Self + "\" " + arguments);
        bool ok = Native.CreateProcessAsUser(dup, Program.Self, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, null, ref si, out pi);
        int err = Marshal.GetLastWin32Error();
        Native.CloseHandle(own);
        Native.CloseHandle(dup);
        if (!ok) throw new System.ComponentModel.Win32Exception(err);
        var p = Process.GetProcessById(pi.dwProcessId);
        IntPtr keep = p.Handle; // hält den Prozess für WaitForExit fest
        Native.CloseHandle(pi.hThread);
        Native.CloseHandle(pi.hProcess);
        return p;
    }
}

// ---------- Worker: Bild des UAC-Desktops + Eingaben ----------
// Nachrichten: [Typ 1 Byte][Länge 4 Byte LE][Daten]
//  an ScreenLink: H=Token, S=Zustand (normal|uac|locked), F=JPEG, X=Notaus gedrückt
//  vom ScreenLink: M=Maus (int x, int y, double nx, double ny), B=Maustaste/Rad (uint flags, int data),
//                  K=Taste (ushort scan, uint flags)
class Worker
{
    const int Fps = 10;
    readonly string token;
    readonly bool test;
    readonly NamedPipeClientStream pipe;
    readonly object writeLock = new object();
    readonly int session = Process.GetCurrentProcess().SessionId;
    volatile string state = "";
    volatile bool done;

    public Worker(string pipeName, string token, bool test)
    {
        this.token = token;
        this.test = test;
        // Identification: der Server darf unsere SYSTEM-Identität nicht annehmen
        pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    }

    public int Run()
    {
        pipe.Connect(10000);
        Send('H', Encoding.ASCII.GetBytes(token));
        var t = new Thread(CaptureLoop);
        t.IsBackground = true;
        t.Start();
        try
        {
            var head = new byte[5];
            while (!done && ReadFull(head, 5))
            {
                int len = BitConverter.ToInt32(head, 1);
                if (len < 0 || len > 64) break;
                var data = new byte[len];
                if (!ReadFull(data, len)) break;
                HandleInput((char)head[0], data);
            }
        }
        catch (IOException) { }
        done = true;
        return 0;
    }

    bool ReadFull(byte[] buf, int n)
    {
        int off = 0;
        while (off < n)
        {
            int r = pipe.Read(buf, off, n - off);
            if (r <= 0) return false;
            off += r;
        }
        return true;
    }

    void Send(char type, byte[] data)
    {
        var msg = new byte[5 + data.Length];
        msg[0] = (byte)type;
        BitConverter.GetBytes(data.Length).CopyTo(msg, 1);
        data.CopyTo(msg, 5);
        lock (writeLock) pipe.Write(msg, 0, msg.Length);
    }

    // Hängt den aktuellen Thread an den gerade sichtbaren Desktop. Liefert dessen Namen oder null.
    class DesktopLink
    {
        IntPtr current = IntPtr.Zero;
        string name;

        public string Attach()
        {
            IntPtr h = Native.OpenInputDesktop(0, false, 0x10000000);
            if (h == IntPtr.Zero) return null;
            var sb = new StringBuilder(128);
            int need;
            Native.GetUserObjectInformation(h, 2, sb, sb.Capacity, out need);
            string n = sb.ToString();
            if (current != IntPtr.Zero && n == name) { Native.CloseDesktop(h); return n; }
            if (!Native.SetThreadDesktop(h)) { Native.CloseDesktop(h); return null; }
            if (current != IntPtr.Zero) Native.CloseDesktop(current);
            current = h;
            name = n;
            return n;
        }
    }

    bool Running(string process)
    {
        bool found = false;
        foreach (var p in Process.GetProcessesByName(process))
        {
            try { if (p.SessionId == session) found = true; } catch { }
            p.Dispose();
        }
        return found;
    }

    string DetectState(string desktop)
    {
        if (test) return desktop == null ? "locked" : "uac";
        if (desktop == "Default") return "normal";
        // Auf dem sicheren Desktop nur die UAC-Abfrage freigeben, nie Sperr-/Anmeldebildschirm
        if (desktop == "Winlogon" && Running("consent") && !Running("LogonUI")) return "uac";
        return "locked";
    }

    void CaptureLoop()
    {
        var link = new DesktopLink();
        bool hotkeySent = false;
        try
        {
            while (!done)
            {
                var sw = Stopwatch.StartNew();
                string s = DetectState(link.Attach());
                if (s != state) { state = s; Send('S', Encoding.ASCII.GetBytes(s)); }
                if (s == "uac")
                {
                    try
                    {
                        byte[] jpg = Capture();
                        // Erst senden, wenn der Desktop während der Aufnahme nicht gewechselt hat
                        if (DetectState(link.Attach()) == "uac") Send('F', jpg);
                    }
                    catch (ExternalException) { }
                    catch (ArgumentException) { }
                    // ScreenLinks eigener Hotkey wirkt auf diesem Desktop nicht
                    bool hot = Down(0x11) && Down(0x12) && Down(0x10) && Down(0x53);
                    if (hot && !hotkeySent) Send('X', new byte[0]);
                    hotkeySent = hot;
                }
                Thread.Sleep(Math.Max(10, 1000 / Fps - (int)sw.ElapsedMilliseconds));
            }
        }
        catch (Exception) { }
        done = true;
        try { pipe.Dispose(); } catch { }
    }

    static bool Down(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

    static readonly ImageCodecInfo Jpeg = Array.Find(ImageCodecInfo.GetImageEncoders(), delegate(ImageCodecInfo c) { return c.MimeType == "image/jpeg"; });

    // UAC erscheint auf dem Hauptmonitor (Ursprung 0/0)
    static byte[] Capture()
    {
        int w = Native.GetSystemMetrics(0), h = Native.GetSystemMetrics(1);
        double f = Math.Min(1.0, 1920.0 / w);
        int tw = (int)(w * f) & ~1, th = (int)(h * f) & ~1;
        using (var bmp = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                IntPtr src = Native.GetDC(IntPtr.Zero);
                IntPtr dst = g.GetHdc();
                try
                {
                    Native.SetStretchBltMode(dst, 4);
                    if (!Native.StretchBlt(dst, 0, 0, tw, th, src, 0, 0, w, h, 0x00CC0020 | 0x40000000)) throw new ExternalException("StretchBlt");
                    var ci = new Native.CURSORINFO();
                    ci.cbSize = Marshal.SizeOf(ci);
                    if (Native.GetCursorInfo(ref ci) && ci.flags == 1) Native.DrawIcon(dst, (int)(ci.x * f), (int)(ci.y * f), ci.hCursor);
                }
                finally { g.ReleaseHdc(dst); Native.ReleaseDC(IntPtr.Zero, src); }
            }
            using (var ms = new MemoryStream())
            using (var ep = new EncoderParameters(1))
            {
                ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                bmp.Save(ms, Jpeg, ep);
                return ms.ToArray();
            }
        }
    }

    readonly DesktopLink inputLink = new DesktopLink();

    void HandleInput(char type, byte[] d)
    {
        string desktop = inputLink.Attach();
        if (desktop == null) return;
        bool secure = desktop != "Default";
        if (secure && state != "uac") return;
        var i = new Native.INPUT[1];
        if (type == 'M' && d.Length == 24)
        {
            int x = BitConverter.ToInt32(d, 0), y = BitConverter.ToInt32(d, 4);
            if (secure)
            {
                x = (int)Math.Round(BitConverter.ToDouble(d, 8) * (Native.GetSystemMetrics(0) - 1));
                y = (int)Math.Round(BitConverter.ToDouble(d, 16) * (Native.GetSystemMetrics(1) - 1));
            }
            Native.SetCursorPos(x, y);
            return;
        }
        if (type == 'B' && d.Length == 8)
        {
            i[0].type = 0;
            i[0].u.mi.dwFlags = BitConverter.ToUInt32(d, 0);
            i[0].u.mi.mouseData = BitConverter.ToInt32(d, 4);
        }
        else if (type == 'K' && d.Length == 6)
        {
            i[0].type = 1;
            i[0].u.ki.wScan = BitConverter.ToUInt16(d, 0);
            i[0].u.ki.dwFlags = BitConverter.ToUInt32(d, 2);
        }
        else return;
        Native.SendInput(1, i, Marshal.SizeOf(typeof(Native.INPUT)));
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO { public int cbSize, flags; public IntPtr hCursor; public int x, y; }
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT { public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    public struct UNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT { public uint type; public UNION u; }

    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetThreadDesktop(IntPtr h);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetUserObjectInformation(IntPtr h, int index, StringBuilder sb, int len, out int need);
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO ci);
    [DllImport("user32.dll")] public static extern bool DrawIcon(IntPtr dc, int x, int y, IntPtr icon);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, int rop);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DuplicateTokenEx(IntPtr t, uint access, IntPtr attr, int level, int type, out IntPtr dup);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool SetTokenInformation(IntPtr t, int cls, ref int info, int len);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")]
    public static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenSCManagerW")] public static extern IntPtr OpenSCManager(string m, string db, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateServiceW")]
    public static extern IntPtr CreateService(IntPtr scm, string name, string display, uint access, uint type, uint start, uint error, string path, string group, IntPtr tag, string deps, string user, string pw);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenServiceW")] public static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DeleteService(IntPtr s);
    [DllImport("advapi32.dll")] public static extern bool CloseServiceHandle(IntPtr s);
}
