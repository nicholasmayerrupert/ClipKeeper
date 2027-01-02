// ClipKeeper: an always-on replay buffer. One ffmpeg per screen records it and the sound into
// 2-second pieces; this app keeps them alive (forever), deletes old pieces, and joins the last
// few minutes into an mp4 per screen on Alt+F10. It never opens, hooks or injects into a game.
// install.ps1 builds it with the C# compiler that ships with Windows (C# 5); setup.iss makes the installer.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyVersion(Updater.Version)]

static class Native {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
  [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool altTab);
  [DllImport("user32.dll")] public static extern int GetMessageTime();
  [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
  // Our own windows show on screen but not in recordings.
  public static void HideFromCapture(IntPtr h) { SetWindowDisplayAffinity(h, 0x11); }
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
  [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
  [DllImport("kernel32.dll")] public static extern void GetSystemTimePreciseAsFileTime(out long t);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool CreateHardLink(string link, string target, IntPtr sa);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr sa, string name);
  [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, int len);
  [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
  static IntPtr job; static readonly object jl = new object();
  // Children die with us, so a crashed app never leaves a stray ffmpeg recording.
  public static void Tie(Process p) {
    lock (jl) if (job == IntPtr.Zero) {
      job = CreateJobObject(IntPtr.Zero, null);
      int len = IntPtr.Size == 8 ? 144 : 112;              // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
      IntPtr m = Marshal.AllocHGlobal(len);
      for (int i = 0; i < len; i++) Marshal.WriteByte(m, i, 0);
      Marshal.WriteInt32(m, 16, 0x2000);                   // LimitFlags = KILL_ON_JOB_CLOSE
      SetInformationJobObject(job, 9, m, len);
      Marshal.FreeHGlobal(m);
    }
    AssignProcessToJobObject(job, p.Handle);
  }
  public static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
}

static class Clock {   // one clock for picture and sound: the performance counter
  public static long Now100() { return (long)(Stopwatch.GetTimestamp() * (1e7 / Stopwatch.Frequency)); }
  public static long Frame(long t100) { return (long)(t100 * 0.0048); }     // 48 kHz sample number
}

static class Log {
  static readonly object L = new object();
  public static string File;
  public static void Say(string s) {
    lock (L) try {
      var f = new FileInfo(File);
      if (f.Exists && f.Length > 2000000) { System.IO.File.Copy(File, File + ".old", true); System.IO.File.Delete(File); }
      System.IO.File.AppendAllText(File, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + s + "\r\n");
    } catch { }
  }
}

static class Cfg {
  public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
  public static string Clips = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ClipKeeper"), Mic = "ptt", MicDevice = "", PcDevice = "", Encoder = "h264", BufferDir = "";
  // Lines (the short side in pixels) to record each screen at, by its id; 0 = off. A screen not in here gets Height, or its full size if that is 0.
  static Dictionary<string, int> heights = new Dictionary<string, int>();
  public static int HeightOf(string id) { int h; return heights.TryGetValue(id, out h) ? h : Height > 0 ? Height : Full; }
  public const int Full = 10000;      // more than any screen has
  public static void SetHeight(string id, int h) { var n = new Dictionary<string, int>(heights); n[id] = h; heights = n; }     // a new copy, because other threads read it
  static string Heights { get { return string.Join("|", heights.Select(x => x.Key + "=" + x.Value).ToArray()); } }
  public static int Seconds = 1200, Ram = 0, Updates = 1, Quality = 100, Fps = 60, Height = 0, PttKey = 0xC0, SaveKey = 0x79, OverlayKey = 0x5A, Dot = 1, Record = 1, AtSignIn = 1, Revive = 1, PcVolume = 100, MicVolume = 100;
  static string F { get { return Path.Combine(Dir, "settings.txt"); } }
  static DateTime seen;
  static string ffmpeg;
  public static string Ffmpeg { get { return ffmpeg ?? (ffmpeg = FindFfmpeg()); } }
  static string FindFfmpeg() {   // next to the app, or installed for everyone (winget puts it on PATH)
    foreach (var d in new[] { Dir }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))) try { string f = Path.Combine(d.Trim(' ', '"'), "ffmpeg.exe"); if (Path.IsPathRooted(f) && File.Exists(f)) return f; } catch { }
    return null;
  }
  // Where new pieces go: a folder of its own if one was chosen, otherwise inside the clips folder.
  public static string Buffer { get { return BufferDir != "" ? BufferDir : Path.Combine(Clips, "buffer"); } }
  // Every folder that may still hold pieces. After a move the old one stays listed until its
  // pieces are too old to be in a clip, so a save right after moving is still complete.
  static string[] buffers = new string[0]; static readonly object bl = new object();
  public static string[] Buffers { get { return buffers; } }
  static bool Same(string a, string b) { return string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
  public static void UseBuffer(string d) { lock (bl) { if (buffers.Any(b => Same(b, d))) return; buffers = buffers.Concat(new[] { d }).ToArray(); } Save(); }
  public static void DropBuffer(string d) { lock (bl) buffers = buffers.Where(b => !Same(b, d)).ToArray(); Save(); }
  // Pieces can only be joined with others recorded in the same format, so it goes in their names.
  public static string Format(Size z) { return z.Width + "x" + z.Height + "x" + Fps + "x" + Rate(z) + (Encoder == "h264" ? "" : "x" + Encoder) + "x3a"; }      // 3a: three sound tracks
  public static string Place { get { return RamOn ? "memory" : Buffer; } }
  public static string Setup { get { return Fps + " " + Quality + " " + Encoder + " " + Height + " " + Heights + " " + Place; } }   // a change here restarts the ffmpegs it matters to
  // Mbps for a picture of this size: what looks good with this encoder, times the chosen quality.
  static double Good(Size z) { return z.Width * (double)z.Height * Fps * (Encoder == "av1" ? 0.1 : Encoder == "hevc" ? 0.12 : 0.18) / 1e6; }
  public static int Rate(Size z) { return In((int)Math.Round(Good(z) * Quality / 100), 2, 400); }
  public const int MinLength = 10, MaxLength = 7200;
  // Expected size of the buffer, and whether it is kept in memory: only if it fits in half of it.
  public static double Size { get { return Screens.Recorded().Sum(m => Rate(m.Video) + 0.55) * 125000 * Seconds; } }
  public static bool RamOn { get { return Ram == 1 && Size <= Memory.Limit; } }
  static int In(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }
  public static bool Fresh;      // no settings yet: the first start
  public static void Load() {
    Fresh = !File.Exists(F);
    int mbps = 0; bool quality = false;
    if (File.Exists(F)) foreach (var l in File.ReadAllLines(F)) {
      int i = l.IndexOf('='); if (i < 1 || l.StartsWith("#")) continue;
      string k = l.Substring(0, i).Trim(), v = l.Substring(i + 1).Trim(); int n;
      if (k == "clips" && v != "") Clips = v; else if (k == "buffer") BufferDir = v; else if (k == "screensoff") foreach (var x in v.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)) SetHeight(x, 0);      // from version 1.2.0
      else if (k == "screens") {
        var d = new Dictionary<string, int>(); int h, at;
        foreach (var x in v.Split('|')) if ((at = x.LastIndexOf('=')) > 0 && int.TryParse(x.Substring(at + 1), out h)) d[x.Substring(0, at)] = h <= 0 ? 0 : In(h, 240, Full); heights = d;
      }
      else if (k == "encoder" && (v == "h264" || v == "hevc" || v == "av1" || v == "x264")) Encoder = v;
      else if (k == "usedbuffers") { lock (bl) if (buffers.Length == 0) buffers = v.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries); }
      else if (k == "mic" && (v == "ptt" || v == "on" || v == "off")) Mic = v; else if (k == "micdevice") MicDevice = v; else if (k == "pcdevice") PcDevice = v;
      else if (int.TryParse(v, out n)) {
        if (k == "seconds") Seconds = In(n, MinLength, MaxLength); else if (k == "minutes") Seconds = In(n, 1, 120) * 60; else if (k == "ram") Ram = n == 0 ? 0 : 1; else if (k == "updates") Updates = n == 0 ? 0 : 1; else if (k == "record") Record = n == 0 ? 0 : 1; else if (k == "startwithpc") AtSignIn = n == 0 ? 0 : 1; else if (k == "restart") Revive = n == 0 ? 0 : 1; else if (k == "quality") { Quality = In(n, 25, 300); quality = true; } else if (k == "mbps") mbps = In(n, 2, 200); else if (k == "fps") Fps = n <= 30 ? 30 : 60;
        else if (k == "height") Height = n <= 0 ? 0 : In(n, 240, Full);
        else if (k == "pttkey") PttKey = In(n, 1, 254); else if (k == "savekey") SaveKey = In(n, 1, 254); else if (k == "dot") Dot = In(n, 0, 2); else if (k == "overlaykey") OverlayKey = In(n, 1, 254);
        else if (k == "pcvolume") PcVolume = In(n, 0, 400); else if (k == "micvolume") MicVolume = In(n, 0, 400); }
    }
    if (!quality) {      // settings from before version 1.3.0, when 1440 was the highest choice
      int h = Height > 0 ? Height : 1440; if (mbps > 0) Quality = In((int)Math.Round(mbps / Good(new Size(h * 16 / 9, h)) * 20) * 5, 25, 300); if (Height >= 1440) Height = 0;
    }
    if (BufferDir != "" && (!Path.IsPathRooted(BufferDir) || Same(BufferDir, Path.Combine(Clips, "buffer")))) BufferDir = "";
    Save();
  }
  public static void Save() {
    lock (bl) try {
      File.WriteAllText(F, string.Format("# ClipKeeper settings; edits apply within a second or two. mic = ptt, on or off. encoder = h264, hevc, av1 (all NVIDIA) or x264 (software). dot = 1 (dot and messages), 0 (messages only) or 2 (only problems). Volumes are percent.\r\n" +
        "# buffer is empty to keep it inside the clips folder. usedbuffers is kept by the app. screens holds the short side in pixels each screen is recorded at, 0 = off; height is for screens not listed, 0 = full size. quality is percent. ram = 1 keeps the buffer in memory. updates = 0 stops the daily look for a new version. seconds = clip length. record = 0 turns recording off. startwithpc and restart (after a crash) only work while the ClipKeeper task in Windows is on; the overlay takes care of that.\r\n" +
        "# Keys are Windows key codes (121 = F10, 192 = `); saving is Alt + savekey. The overlay is Alt + overlaykey (read at start). micdevice and pcdevice are empty for the Windows default.\r\n" +
        "clips={0}\r\nbuffer={12}\r\nram={18}\r\nseconds={1}\r\nquality={2}\r\nfps={3}\r\nscreens={4}\r\nheight={5}\r\nmic={6}\r\nmicdevice={7}\r\npcvolume={8}\r\nmicvolume={9}\r\npttkey={10}\r\nsavekey={11}\r\noverlaykey={13}\r\ndot={14}\r\npcdevice={15}\r\nencoder={16}\r\nusedbuffers={17}\r\nupdates={19}\r\nrecord={20}\r\nstartwithpc={21}\r\nrestart={22}\r\n",
        Clips, Seconds, Quality, Fps, Heights, Height, Mic, MicDevice, PcVolume, MicVolume, PttKey, SaveKey, BufferDir, OverlayKey, Dot, PcDevice, Encoder, string.Join("|", buffers), Ram, Updates, Record, AtSignIn, Revive));
      seen = File.GetLastWriteTimeUtc(F);
    } catch (Exception ex) { Log.Say("settings not saved: " + ex.Message); }
  }
  public static bool EditedOutside() { return File.Exists(F) && File.GetLastWriteTimeUtc(F) != seen; }
}

// While one of these is open, this thread sees every screen in its real pixels, whatever its scaling.
class RealPixels : IDisposable {
  [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);
  readonly IntPtr was = SetThreadDpiAwarenessContext(new IntPtr(-4));
  public void Dispose() { SetThreadDpiAwarenessContext(was); }
}

class Mon {
  public IntPtr Handle; public Rectangle Box; public bool Main; public int Index; public string Id, Label;      // Label: main, left, right, above, below, left2...
  public string Key { get { return Handle + Label; } }
  public bool On { get { return Cfg.HeightOf(Id) > 0; } }
  public int Full { get { return Math.Min(Box.Width, Box.Height); } }      // the short side, so a screen standing upright counts the same as one lying down
  // The sizes on offer, by their short side: full size, and smaller ones in this screen's own shape that
  // just cover the usual 16:9 sizes. So 1920x1080 on a 16:9 screen, 1920x1200 on a 16:10 one.
  public int[] Choices { get {
    double w = Math.Max(Box.Width, Box.Height), h = Full;
    return new[] { 720, 1080, 1440, 2160 }.Select(x => Math.Max(x * 16 / 9 / w, x / h)).Where(k => k < 0.9).Select(k => (int)Math.Round(h * k / 2) * 2).Concat(new[] { Full }).ToArray();
  } }
  public int Lines { get { int h = Cfg.HeightOf(Id); return h > 0 ? Choices.OrderBy(c => Math.Abs(c - h)).First() : Full; } }      // the nearest one on offer
  static Size Scaled(Rectangle b, double k) { return new Size((int)Math.Round(b.Width * k / 2) * 2, (int)Math.Round(b.Height * k / 2) * 2); }
  public Size At(int lines) { return Scaled(Box, lines / (double)Full); }
  public string Title { get { return char.ToUpper(Label[0]) + Label.Substring(1).Replace("2", " 2").Replace("3", " 3").Replace("4", " 4"); } }
  // The size to record at: the chosen lines in the screen's own shape, within what the encoder can do.
  double Most { get { return (Cfg.Encoder == "h264" ? 4096.0 : 8192.0) / Math.Max(Box.Width, Box.Height); } }
  public bool Shrunk { get { return Lines / (double)Full > Most; } }
  public Size Video { get { return Scaled(Box, Math.Min(Lines / (double)Full, Most)); } }
}

static class Screens {
  delegate bool Each(IntPtr m, IntPtr dc, IntPtr r, IntPtr x);
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Info { public int Size; public Native.RECT Box, Work; public int Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Display { public int Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text; public int Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id, Key; }
  [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, Each f, IntPtr x);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr m, ref Info i);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string device, int n, ref Display d, int flags);
  static readonly object l = new object(); static string seen; static volatile Mon[] all = new Mon[0];

  // Every screen, from left to right.
  public static Mon[] All() {
    lock (l) using (new RealPixels()) {
      var now = new List<Mon>(); var dev = new List<string>(); string sig = "";
      EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (m, dc, r, x) => {
        var i = new Info { Size = Marshal.SizeOf(typeof(Info)) }; if (!GetMonitorInfoW(m, ref i) || i.Box.R <= i.Box.L || i.Box.B <= i.Box.T) return true;
        now.Add(new Mon { Handle = m, Main = (i.Flags & 1) != 0, Index = now.Count, Box = Rectangle.FromLTRB(i.Box.L, i.Box.T, i.Box.R, i.Box.B) }); dev.Add(i.Device); sig += m + " " + i.Device + now[now.Count - 1].Box + i.Flags; return true;
      }, IntPtr.Zero);
      if (sig == seen) return all;
      var main = now.FirstOrDefault(m => m.Main); var used = new HashSet<string>();
      foreach (var m in now.OrderBy(m => m.Box.X).ThenBy(m => m.Box.Y)) {
        var d = new Display { Size = Marshal.SizeOf(typeof(Display)) };      // 1 = the id of the screen itself, which stays the same when Windows renumbers them
        m.Id = EnumDisplayDevicesW(dev[m.Index], 0, ref d, 1) && !string.IsNullOrEmpty(d.Id) ? d.Id : dev[m.Index];
        string n = m.Main || main == null ? "main" : m.Box.Right <= main.Box.Left ? "left" : m.Box.Left >= main.Box.Right ? "right" : m.Box.Bottom <= main.Box.Top ? "above" : "below"; m.Label = n;
        for (int i = 2; !used.Add(m.Label); i++) m.Label = n + i;
      }
      seen = sig; return all = now.OrderBy(m => m.Box.X).ThenBy(m => m.Box.Y).ToArray();
    }
  }
  // The ones to record. If all of those are unplugged, the main one.
  static Mon[] Pick(Mon[] a) { var on = a.Where(m => m.On).ToArray(); return on.Length > 0 ? on : a.Where(m => m.Main).ToArray(); }
  public static Mon[] On() { return Pick(All()); }
  public static Mon[] Recorded() { return Pick(all.Length > 0 ? all : All()); }      // the same without asking Windows again
  // Does the front window cover this whole screen? Checks only its size, not what it is.
  public static bool Fullscreen(Rectangle b) {
    using (new RealPixels()) {
      IntPtr h = Native.GetForegroundWindow(); if (h == IntPtr.Zero) return false;
      var c = new StringBuilder(64); Native.GetClassName(h, c, 64); string cls = c.ToString();
      if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;
      Native.RECT r; if (!Native.GetWindowRect(h, out r) || r.L > b.Left || r.T > b.Top || r.R < b.Right || r.B < b.Bottom) return false;
      if (r.L < b.Left && r.T < b.Top) return false;     // a maximised window hangs over the edges
      return true;
    }
  }
}

// One 2-second piece of footage, in a file or in memory.
class Piece {
  public string Name; public DateTime Made, Written; public FileInfo File; public List<byte[]> Data; public long Length;
}

// The buffer when it is kept in memory. ffmpeg writes each piece to a named pipe instead of a file.
static class Memory {
  const int Chunk = 1 << 20;
  static readonly List<Piece> pieces = new List<Piece>(); static readonly Stack<byte[]> spare = new Stack<byte[]>(); static long used;
  [StructLayout(LayoutKind.Sequential)] struct Status { public uint Len, Load; public ulong Total, B, C, D, E, F, G; }
  [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Status s);
  public static readonly long Total = Ask(), Limit = Total / 2;
  static long Ask() { var s = new Status { Len = 64 }; return GlobalMemoryStatusEx(ref s) ? (long)s.Total : 0; }

  public static Piece[] All() { lock (pieces) return pieces.Where(p => p.Length > 0).ToArray(); }
  // Memory is reused for new pieces, except while a save may still be reading it.
  static void Drop(int i) {
    var p = pieces[i]; pieces.RemoveAt(i); used -= (long)p.Data.Count * Chunk;
    if (Thread.VolatileRead(ref Saver.Gathering) == 0) foreach (var c in p.Data) if (spare.Count < 64) spare.Push(c);
  }
  public static void Sweep(DateTime cut) {
    int n = 0; lock (pieces) for (int i = pieces.Count - 1; i >= 0; i--) if (pieces[i].Written < cut) { n += pieces[i].Data.Count; Drop(i); }
    if (n > 200) GC.Collect();      // the buffer got shorter or was turned off: give the memory back now
  }
  static void Add(Piece p, byte[] b, int n) {
    lock (pieces) for (int at = 0; at < n; ) {
      int off = (int)(p.Length % Chunk);
      if (off == 0) {
        while (used + Chunk > Limit && pieces.Count > 1 && pieces[0] != p) Drop(0);
        p.Data.Add(spare.Count > 0 ? spare.Pop() : new byte[Chunk]); used += Chunk;
      }
      int k = Math.Min(n - at, Chunk - off); System.Buffer.BlockCopy(b, at, p.Data[p.Data.Count - 1], off, k); at += k; p.Length += k; p.Written = DateTime.UtcNow;
    }
  }
  public static void WriteTo(Piece p, string file) {
    long left = p.Length; using (var f = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read, Chunk)) for (int i = 0; left > 0; i++) { int k = (int)Math.Min(left, Chunk); f.Write(p.Data[i], 0, k); left -= k; }
  }

  // Receives the pieces of one ffmpeg run. A few pipes are always waiting, so the next piece never has to.
  public class Feed : IDisposable {
    public const string Root = @"\\.\pipe\";
    readonly string stem, ext; int next; bool over; readonly List<NamedPipeServerStream> waiting = new List<NamedPipeServerStream>();
    public Feed(string stem, string ext) { this.stem = stem; this.ext = ext; for (int i = 0; i < 4; i++) Offer(); }
    void Offer() {
      lock (waiting) {
        if (over) return;
        string name = stem + (next++).ToString("000000") + ext;
        var s = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, Chunk, 0); waiting.Add(s);
        s.BeginWaitForConnection(a => {
          try { s.EndWaitForConnection(a); } catch { return; }       // closed unused at the end of the run
          lock (waiting) waiting.Remove(s);
          new Thread(() => {
            try {
              Offer(); var p = new Piece { Name = name, Made = DateTime.UtcNow, Written = DateTime.UtcNow, Data = new List<byte[]>() }; lock (pieces) pieces.Add(p);
              var b = new byte[65536]; int n; while ((n = s.Read(b, 0, b.Length)) > 0) Add(p, b, n);
            } catch (Exception ex) { Log.Say("memory buffer: " + ex.Message); }    // ffmpeg then fails and is started again
            finally { s.Dispose(); }
          }) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
        }, null);
      }
    }
    public void Dispose() { lock (waiting) { over = true; foreach (var s in waiting) s.Dispose(); waiting.Clear(); } }
  }
}

// Which encoders this PC has, found by trying each one on a few black frames.
static class Encoders {
  static readonly HashSet<string> missing = new HashSet<string>();
  public static bool Has(string e) { lock (missing) return !missing.Contains(e); }     // assumed yes until tried
  public static void Try() {
    foreach (var e in new[] { "h264", "hevc", "av1" }) try {
      using (var p = Process.Start(new ProcessStartInfo(Cfg.Ffmpeg, "-nostdin -loglevel quiet -f lavfi -i color=black:s=640x360:r=30 -frames:v 3 -c:v " + e + "_nvenc -f null -") { UseShellExecute = false, CreateNoWindow = true })) {
        Native.Tie(p); if (!p.WaitForExit(15000)) { p.Kill(); continue; }
        if (p.ExitCode != 0) { lock (missing) missing.Add(e); Log.Say("this PC can't encode " + e + " with NVIDIA"); }
      }
    } catch (Exception ex) { Log.Say("trying encoders: " + ex.Message); }
  }
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }
[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator {
  [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection list);
  [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice dev);
  [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice dev);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection {
  [PreserveSig] int GetCount(out uint n);
  [PreserveSig] int Item(uint i, out IMMDevice dev);
}
[StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid Id; public int Pid; }
[StructLayout(LayoutKind.Sequential)] struct PropVar { public short Vt, A, B, C; public IntPtr P, Q; }
[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyStore {
  [PreserveSig] int GetCount(out uint n);
  [PreserveSig] int GetAt(uint i, out PropKey k);
  [PreserveSig] int GetValue(ref PropKey k, out PropVar v);
}
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice {
  [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
  [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
  [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
  [PreserveSig] int GetState(out int state);
}
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEndpointVolume {      // only GetMute is used; the others hold its place
  [PreserveSig] int A(); [PreserveSig] int B(); [PreserveSig] int C(); [PreserveSig] int D(); [PreserveSig] int E(); [PreserveSig] int F();
  [PreserveSig] int G(); [PreserveSig] int H(); [PreserveSig] int I(); [PreserveSig] int J(); [PreserveSig] int K(); [PreserveSig] int L();
  [PreserveSig] int GetMute(out int muted);
}
[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient {
  [PreserveSig] int Initialize(int mode, uint flags, long dur, long period, IntPtr fmt, IntPtr session);
  [PreserveSig] int GetBufferSize(out uint n);
  [PreserveSig] int GetStreamLatency(out long l);
  [PreserveSig] int GetCurrentPadding(out uint n);
  [PreserveSig] int IsFormatSupported(int mode, IntPtr fmt, out IntPtr closest);
  [PreserveSig] int GetMixFormat(out IntPtr fmt);
  [PreserveSig] int GetDevicePeriod(out long a, out long b);
  [PreserveSig] int Start();
  [PreserveSig] int Stop();
  [PreserveSig] int Reset();
  [PreserveSig] int SetEventHandle(IntPtr h);
  [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
}
[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient {
  [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devPos, out ulong qpc);
  [PreserveSig] int ReleaseBuffer(uint frames);
  [PreserveSig] int GetNextPacketSize(out uint frames);
}

// Records the default speakers (what you hear) or the default mic into a ring indexed by
// clock time, and reopens the device whenever it changes or fails.
class Sound {
  public const int N = 48000 * 30;
  readonly short[] ring = new short[N * 2];
  readonly bool mic; readonly string name;
  public Func<bool> Open = () => true;      // mic gate
  float gain;
  public volatile float Peak;               // loudest input since last read, 0..1, before volume
  public Sound(bool mic) {
    this.mic = mic; name = mic ? "microphone" : "speakers";
    new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
  }
  // Takes the sound out of the ring, leaving silence for when the device stops sending.
  public void Take(short[] o, long pos, int n) {
    lock (ring) for (int i = 0; i < n; i++) {
      int r = (int)((pos + i) % N) * 2; o[i * 2] = ring[r]; o[i * 2 + 1] = ring[r + 1]; ring[r] = ring[r + 1] = 0;
    }
  }
  // Why this sound is missing from the recording, or null if all is well.
  long failedAt; volatile string failure, problem, heard;
  public string Trouble { get {
    if (mic && Cfg.Mic == "off") return null;
    long f = Interlocked.Read(ref failedAt); return f != 0 && Clock.Now100() - f > 30000000 ? failure : problem;
  } }
  string Problem(string id, IAudioEndpointVolume vol, long since) {
    string want = mic ? Cfg.MicDevice : Cfg.PcDevice; int muted;
    if (want != "" && id != want) return (mic ? "Your microphone" : "Your sound device") + " is unplugged, using the Windows default";
    if (!mic) return null;      // silence is normal when nothing is playing
    if (vol != null && vol.GetMute(out muted) >= 0 && muted != 0) return "Your microphone is muted in Windows";
    // A working microphone always picks up a little noise. Noise removal can hide that, so this is only about one that never made a sound.
    return heard != id && Clock.Now100() - since > 600000000 ? "Your microphone is completely silent" : null;
  }
  static void Chk(int hr, string what) { if (hr < 0) throw new Exception(what + " 0x" + hr.ToString("X8")); }
  static string DefaultId(IMMDeviceEnumerator e, int flow, out IMMDevice d) {
    Chk(e.GetDefaultAudioEndpoint(flow, 0, out d), "no default device");
    string id; Chk(d.GetId(out id), "GetId"); return id;
  }
  // The device to record: the chosen one if it's plugged in, otherwise the Windows default.
  string Pick(IMMDeviceEnumerator e, out IMMDevice d) {
    string want = mic ? Cfg.MicDevice : Cfg.PcDevice; int st;
    if (want != "") { if (e.GetDevice(want, out d) >= 0 && d != null && d.GetState(out st) >= 0 && st == 1) return want; }
    return DefaultId(e, mic ? 1 : 0, out d);
  }
  public static List<KeyValuePair<string, string>> Devices(bool mics) {
    var o = new List<KeyValuePair<string, string>>();
    try {
      var e = (IMMDeviceEnumerator)new MMDeviceEnumerator(); IMMDeviceCollection c; uint n; Chk(e.EnumAudioEndpoints(mics ? 1 : 0, 1, out c), "EnumAudioEndpoints"); c.GetCount(out n);
      for (uint i = 0; i < n; i++) {
        IMMDevice d; string id; IPropertyStore ps; PropVar v; if (c.Item(i, out d) < 0 || d.GetId(out id) < 0) continue;
        var k = new PropKey { Id = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 }; string nm = id;
        if (d.OpenPropertyStore(0, out ps) >= 0 && ps.GetValue(ref k, out v) >= 0 && v.Vt == 31) { nm = Marshal.PtrToStringUni(v.P); Marshal.FreeCoTaskMem(v.P); }
        o.Add(new KeyValuePair<string, string>(id, nm));
      }
    } catch (Exception ex) { Log.Say("listing sound devices: " + ex.Message); }
    return o;
  }
  bool Off { get { return Cfg.Record == 0 || (mic && Cfg.Mic == "off"); } }
  void Loop() {
    string lastErr = null;
    while (true) {
      if (Off) { Peak = 0; problem = null; Interlocked.Exchange(ref failedAt, 0); Thread.Sleep(300); continue; }   // off means the device isn't even opened
      try { Session(() => { lastErr = null; Interlocked.Exchange(ref failedAt, 0); }); }
      catch (Exception ex) {
        failure = mic ? (ex.Message.StartsWith("no default") ? "No microphone found" : "Your microphone isn't working, trying again") : "PC sound isn't being recorded, trying again";
        Interlocked.CompareExchange(ref failedAt, Clock.Now100(), 0); if (ex.Message != lastErr) { lastErr = ex.Message; Log.Say(name + ": " + lastErr + "; retrying"); } }
      Thread.Sleep(1000);
    }
  }
  void Session(Action ok) {
    var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
    IMMDevice dev; string id = Pick(en, out dev);
    object o; var g = typeof(IAudioClient).GUID; Chk(dev.Activate(ref g, 23, IntPtr.Zero, out o), "Activate");
    var ac = (IAudioClient)o;
    IntPtr fmt = Marshal.AllocHGlobal(18);
    try {
      Marshal.WriteInt16(fmt, 0, 1); Marshal.WriteInt16(fmt, 2, 2); Marshal.WriteInt32(fmt, 4, 48000);
      Marshal.WriteInt32(fmt, 8, 192000); Marshal.WriteInt16(fmt, 12, 4); Marshal.WriteInt16(fmt, 14, 16); Marshal.WriteInt16(fmt, 16, 0);
      // Windows converts to 48 kHz stereo for us; 0x20000 = record what the speakers play.
      Chk(ac.Initialize(0, 0x88000000u | (mic ? 0u : 0x20000u), 5000000, 0, fmt, IntPtr.Zero), "Initialize");
    } finally { Marshal.FreeHGlobal(fmt); }
    g = typeof(IAudioCaptureClient).GUID; Chk(ac.GetService(ref g, out o), "GetService");
    var cc = (IAudioCaptureClient)o; g = typeof(IAudioEndpointVolume).GUID; var vol = dev.Activate(ref g, 23, IntPtr.Zero, out o) >= 0 ? o as IAudioEndpointVolume : null;
    Chk(ac.Start(), "Start");
    Log.Say(name + ": recording from " + id); ok();
    try {
      long next = -1; double drift = 0; long check = Clock.Now100(), since = check; problem = Problem(id, vol, since); short[] tmp = new short[0];
      while (true) {
        Thread.Sleep(8);
        if (Off) { Log.Say(name + ": off"); return; }
        uint k;
        while (true) {
          Chk(cc.GetNextPacketSize(out k), "device lost"); if (k == 0) break;
          IntPtr p; uint n, fl; ulong dp, q; Chk(cc.GetBuffer(out p, out n, out fl, out dp, out q), "GetBuffer");
          if (tmp.Length < n * 2) tmp = new short[n * 2];
          if ((fl & 2) != 0) Array.Clear(tmp, 0, (int)n * 2); else Marshal.Copy(p, tmp, 0, (int)n * 2);
          Chk(cc.ReleaseBuffer(n), "ReleaseBuffer");
          if ((fl & 4) == 0 && q != 0) {
            long at = Clock.Frame((long)q);
            if (next < 0 || Math.Abs(at - next) > 2400) { next = at; drift = 0; }
            else {   // the sound card's clock drifts; nudge one sample at a time, inaudibly
              drift += (at - next - drift) * 0.02;
              if (drift > 96) { next++; drift--; } else if (drift < -96) { next--; drift++; }
            }
          } else if (next < 0) next = Clock.Frame(Clock.Now100()) - n;
          int top = 0; for (int i = 0; i < n * 2; i++) { int a = Math.Abs((int)tmp[i]); if (a > top) top = a; }
          if (top > 0 && heard != id) heard = id;
          if (top / 32768f > Peak) Peak = top / 32768f;
          float want = Open() ? 1f : 0f, step = (want - gain) / n;
          lock (ring) for (int i = 0; i < n; i++) {
            gain += step; int r = (int)((next + i) % N) * 2;
            ring[r] = (short)(tmp[i * 2] * gain); ring[r + 1] = (short)(tmp[i * 2 + 1] * gain);
          }
          gain = want; next += n;
        }
        if (Clock.Now100() - check > 20000000) {
          check = Clock.Now100(); IMMDevice d2; string id2 = Pick(en, out d2); Marshal.ReleaseComObject(d2);
          if (id2 != id) { Log.Say(name + ": switching device"); return; }
          problem = Problem(id, vol, since);
        }
      }
    } finally { try { ac.Stop(); } catch { } if (vol != null) Marshal.ReleaseComObject(vol); Marshal.ReleaseComObject(cc); Marshal.ReleaseComObject(ac); Marshal.ReleaseComObject(dev); }
  }
}

// Is there a picture to record at all? Not while Windows is locked or the display is off.
static class Away {
  [StructLayout(LayoutKind.Sequential)] struct LastInput { public uint Size, Time; }
  [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput i);
  [DllImport("wtsapi32.dll")] static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int cls, out IntPtr buf, out int len);
  [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
  [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
  static Guid display = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
  public static volatile bool DisplayOff;
  public static void Listen(IntPtr h) { RegisterPowerSettingNotification(h, ref display, 0); }     // Windows also sends the current state right away
  public static void Power(Message m) {      // WM_POWERBROADCAST: a guid, a length and the state (0 off, 1 on, 2 dimmed)
    if (m.WParam.ToInt64() == 0x8013 && (Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid)) == display) DisplayOff = Marshal.ReadInt32(m.LParam, 20) == 0;
  }
  public static bool Locked { get {
    IntPtr b; int n; if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 25, out b, out n)) return false;     // 25 = WTSSessionInfoEx
    try { return n >= 20 && Marshal.ReadInt32(b, 0) == 1 && Marshal.ReadInt32(b, 16) == 0; } finally { WTSFreeMemory(b); }
  } }
  // When this person signed in to Windows.
  public static long Logon { get {
    IntPtr b; int n; if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 25, out b, out n)) return 0;
    try { return n >= 176 && Marshal.ReadInt32(b, 0) == 1 ? Marshal.ReadInt64(b, 168) : 0; } finally { WTSFreeMemory(b); }
  } }
  public static uint InputAt { get { var i = new LastInput { Size = 8 }; GetLastInputInfo(ref i); return i.Time; } }
  public static bool Now { get { return DisplayOff || Locked; } }
  public static string Describe() { return (Locked ? "locked" : "not locked") + ", display " + (DisplayOff ? "off" : "on") + ", last input " + unchecked((uint)Environment.TickCount - InputAt) / 1000 + " s ago"; }
}

// Puts the PC sound and the microphone together once, for every screen's recording to read. Six channels:
// both mixed, the PC sound alone and the microphone alone, each in stereo.
class Mixer {
  public const int C = 480, Bytes = 12; readonly byte[] ring = new byte[Sound.N * Bytes]; long end;
  public long End { get { return Interlocked.Read(ref end); } }      // sample number up to which the mix is ready
  public Mixer(Sound speakers, Sound mic) {
    end = Clock.Frame(Clock.Now100()) - 9600;
    new Thread(() => {
      var mix = new int[C * 2]; short[] a = new short[C * 2], b = new short[C * 2]; double lim = 1; long pos = end;
      while (true) {
        long target = Clock.Frame(Clock.Now100()) - 9600;      // 0.2 s behind, so all sound has arrived
        if (target - pos > 48000 * 20) pos = target;           // the PC was asleep
        while (pos + C <= target) {
          speakers.Take(a, pos, C); mic.Take(b, pos, C); int va = Cfg.PcVolume, vb = Cfg.MicVolume;
          for (int i = 0; i < C * 2; i++) mix[i] = a[i] * va / 100 + b[i] * vb / 100;      // only the mix gets the volume settings
          // Limiter: turn loud moments down smoothly instead of letting boosted sound crackle.
          int top = 1; for (int i = 0; i < C * 2; i++) top = Math.Max(top, Math.Abs(mix[i]));
          double to = Math.Min(1, 32000.0 / top), from = Math.Min(lim, 1); to = to < from ? to : Math.Min(to, from + 0.02);
          if (from < 1 || to < 1) for (int i = 0; i < C * 2; i++) mix[i] = (int)(mix[i] * (from + (to - from) * Math.Min(1, i / 96.0)));
          lim = to; int at = (int)(pos % Sound.N) * Bytes;
          for (int i = 0; i < C; i++) {
            for (int k = 0; k < 6; k++) { int j = i * 2 + k % 2, v = k < 2 ? Math.Max(-32768, Math.Min(32767, mix[j])) : k < 4 ? a[j] : b[j]; ring[at] = (byte)v; ring[at + 1] = (byte)(v >> 8); at += 2; }
            if (at == ring.Length) at = 0;
          }
          pos += C; Interlocked.Exchange(ref end, pos);
        }
        Thread.Sleep(10);
      }
    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
  }
  public void Read(long pos, byte[] b) {
    int at = (int)(pos % Sound.N) * Bytes, k = Math.Min(b.Length, ring.Length - at); Buffer.BlockCopy(ring, at, b, 0, k); Buffer.BlockCopy(ring, 0, b, k, b.Length - k);
  }
}

// Decides which screens are recorded, and keeps one Cam going for each.
class Recorder {
  public readonly Sound speakers, mic; readonly Mixer mixer;
  public volatile bool Leaving; public bool Paused { get { return Leaving || Cfg.Record == 0; } } volatile Cam[] cams = new Cam[0];
  public Cam[] Cams { get { return cams; } }
  long pttUntil;
  public Recorder() {
    speakers = new Sound(false);
    mic = new Sound(true);
    mic.Open = () => Cfg.Mic == "on" || (Cfg.Mic == "ptt" && Clock.Now100() < Interlocked.Read(ref pttUntil));
    mixer = new Mixer(speakers, mic);
    new Thread(Watch) { IsBackground = true }.Start();
    new Thread(Sweep) { IsBackground = true }.Start();
  }
  public void Ptt() { Interlocked.Exchange(ref pttUntil, Clock.Now100() + 2500000); }
  public bool Recording { get { var c = cams; return c.Length > 0 && c.All(x => x.Recording); } }
  public bool Reload { get { return cams.Any(x => x.Reload); } set { foreach (var c in cams) c.Reload = value && c.Outdated; } }
  // Something wrong with the disk space or the sound, or null.
  public string Trouble { get { return Paused || Away.Now ? null : Space.Trouble ?? mic.Trouble ?? speakers.Trouble; } }
  // The screen that should be recording but hasn't been for a while, if any.
  public Cam Down { get { return Paused || Space.Full ? null : cams.FirstOrDefault(c => !c.Recording && !c.Waiting && Clock.Now100() - c.DownSince > 80000000); } }

  void Watch() {
    string before = null; bool ram = Cfg.RamOn;
    while (true) {
      try {
        var want = Screens.On(); string now = string.Join(" ", want.Select(m => m.Key).ToArray());
        // Windows can report half a picture while screens are being changed, so wait until it settles.
        if (want.Length > 0 && now == before) {
          var next = new List<Cam>();
          foreach (var m in want) { var c = cams.FirstOrDefault(x => x.Mon.Key == m.Key); if (c != null) c.Mon = m; else { Log.Say("screen added: " + m.Label + ", " + m.Box.Width + "x" + m.Box.Height); c = new Cam(this, mixer, m); } next.Add(c); }
          foreach (var c in cams.Except(next)) { Log.Say("screen removed: " + c.Mon.Label); c.Stop = true; }
          cams = next.ToArray();
          if (Cfg.RamOn != ram) { ram = !ram; Reload = true; }      // more screens may no longer fit in memory
        }
        before = now;
      } catch (Exception ex) { Log.Say("screens: " + ex.Message); }
      Thread.Sleep(250);
    }
  }

  void Sweep() {
    for (int n = 0; ; n++) {
      try { if (n % 5 == 0 || !Cfg.RamOn) Space.Check(this, n); } catch (Exception ex) { if (n % 600 == 0) Log.Say("disk space: " + ex.Message); }
      if (n % 5 == 0) try {
        var cut = DateTime.UtcNow.AddSeconds(-Cfg.Seconds - 45); if (Thread.VolatileRead(ref Saver.Gathering) == 0) Memory.Sweep(cut);
        foreach (var d in Thread.VolatileRead(ref Saver.Gathering) > 0 ? new string[0] : Cfg.Buffers) {
          if (Directory.Exists(d)) foreach (var f in Saver.In(d)) if (f.LastWriteTimeUtc < cut) try { f.Delete(); } catch { }
          // Forget a folder we moved away from once it is empty (an unplugged drive may come back).
          if (Recording && !Reload && d != Cfg.Buffer && Directory.Exists(Path.GetPathRoot(d))) {
            if (Directory.Exists(d)) { if (Directory.EnumerateFileSystemEntries(d).Any()) continue; Directory.Delete(d); }
            Cfg.DropBuffer(d); Log.Say("old buffer folder is empty, removed: " + d);
          }
        }
      } catch { }
      Thread.Sleep(1000);
    }
  }
}

// Records one screen.
class Cam {
  public volatile Mon Mon; public volatile bool Recording, Stalled, Reload, Waiting, Stop;
  public long DownSince = Clock.Now100();
  readonly Recorder rec; readonly Mixer sound; long frames, frameAt;
  string running = ""; string Want { get { return Cfg.Format(Mon.Video) + " in " + Cfg.Place; } }
  public bool Outdated { get { return Want != running; } }      // are the settings different from what this screen is being recorded with?
  bool Paused { get { return rec.Paused; } }
  public Cam(Recorder r, Mixer m, Mon mon) { rec = r; sound = m; Mon = mon; new Thread(Loop) { IsBackground = true }.Start(); }
  void Say(string t) { Log.Say(Mon.Label + " screen: " + t); }

  void Loop() {
    int quick = 0;
    while (!Stop) {
      if (Paused || Space.Full) { DownSince = Clock.Now100(); Thread.Sleep(300); continue; }
      var sw = Stopwatch.StartNew(); string why;
      // After 3 quick failures in a row, alternate between ffmpeg's two ways of grabbing the screen.
      try { why = Run(quick >= 3 && quick % 2 == 1); } catch (Exception ex) { why = ex.Message; }
      Recording = false; DownSince = Clock.Now100(); if (Stop) return;
      if (Paused) { Say("off"); continue; }
      if (why.StartsWith("disk full")) { quick = 0; Say("stopped, the disk is full"); continue; }
      if (why.StartsWith("settings changed")) { quick = 0; Say("settings changed to " + Want + "; restarting"); continue; }
      if (why.StartsWith("no new frames")) {
        if (Away.Now) { quick = 0; Wait(); continue; }
        why += " (" + Away.Describe() + ")";
      }
      quick = sw.Elapsed.TotalSeconds < 20 ? quick + 1 : 0;
      if (quick < 10 || quick % 20 == 0) Say("recording stopped: " + why + "; restarting" + (quick > 1 ? " (quick failure " + quick + ")" : ""));
      Thread.Sleep(quick == 0 ? 100 : Math.Min(quick, 10) * 500);
    }
  }

  // Nothing to record: wait for the screen to come back. In case we are wrong about that, any key or
  // mouse input ends the wait, and so does a minute going by.
  bool quiet;
  void Wait() {
    if (!quiet) Say("waiting for the screen (" + Away.Describe() + ")"); quiet = true;
    uint input = Away.InputAt; var sw = Stopwatch.StartNew(); Waiting = true;
    while (Away.Now && Away.InputAt == input && sw.Elapsed.TotalSeconds < 60 && !Paused && !Stop) Thread.Sleep(200);
    if (!Away.Now) quiet = false;
    DownSince = Clock.Now100(); Waiting = false;
  }

  string Run(bool dda) {
    bool ram = Cfg.RamOn; string buffer = ram ? Cfg.Dir : Cfg.Buffer; if (!ram) { Directory.CreateDirectory(buffer); Cfg.UseBuffer(buffer); }
    string run = DateTime.UtcNow.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture);
    Reload = false; running = Want; var mon = Mon; var z = mon.Video; string format = Cfg.Format(z) + (mon.Main ? "" : "-" + mon.Label), enc = Cfg.Encoder;
    int fps = Cfg.Fps, mbps = Cfg.Rate(z), w = z.Width, h = z.Height;
    long ft; Native.GetSystemTimePreciseAsFileTime(out ft); long start = Clock.Now100();
    long unixUs = (ft - 116444736000000000L) / 10;
    // Pieces are cut on even seconds of the PC's clock, so the videos of all screens start together.
    string late = (unixUs % 2000000 / 1e6).ToString("0.000000", CultureInfo.InvariantCulture);
    // Put picture timestamps on the sound's timeline. The smallest delay seen in the first
    // frames is the true offset (the very first frame may have waited in a queue).
    string off = "(RTCTIME-" + unixUs + ")/1000000/TB-PTS";
    string grab = dda ? "ddagrab=output_idx=" + mon.Index + ":framerate=" + fps + ",hwdownload,format=bgra,scale=" + w + ":" + h
      : string.Format("gfxcapture=hmonitor={0}:capture_cursor=1:max_framerate={1}:width={2}:height={3}:resize_mode=scale_aspect:scale_mode=bicubic", (ulong)mon.Handle.ToInt64(), 144, w, h);   // grabbing faster than we record keeps motion even
    // NVIDIA takes frames straight from the card; the processor needs them copied to memory first.
    string codec = enc == "x264" ? "-c:v libx264 -preset veryfast" : "-c:v " + enc + "_nvenc -preset p4 -rc vbr";
    if (enc == "x264") grab += (dda ? "" : ",hwdownload,format=bgra") + ",scale=out_color_matrix=bt601:out_range=tv,format=nv12";
    string stem = "r" + run + "-" + format + "_", ext = enc == "av1" ? ".nut" : ".ts";
    string args = "-hide_banner -nostdin -loglevel warning -progress pipe:1 -stats_period 0.5 -init_hw_device d3d11va " +
      "-thread_queue_size 1024 -f s16le -ar 48000 -ac 6 -i pipe:0 " +
      "-filter_complex \"" + grab + ",setpts='PTS+if(eq(N,0),st(0," + off + "),if(lt(N,120),st(0,min(ld(0)," + off + ")),ld(0)))',fps=" + fps + "[v]\" " +
      "-filter_complex \"[0:a]asplit=3[x][y][z];[x]pan=stereo|c0=c0|c1=c1[mix];[y]pan=stereo|c0=c2|c1=c3[pc];[z]pan=stereo|c0=c4|c1=c5[mic]\" " +
      "-map [v] -map [mix] -map [pc] -map [mic] " + codec + " -b:v " + mbps + "M -maxrate " + mbps * 3 / 2 + "M -bufsize " + mbps * 2 + "M " +
      "-g " + fps * 2 + " -forced-idr 1 -force_key_frames expr:gte(t,n_forced*2-" + late + ") " +
      // The encoder converts with the BT.601 matrix, so label it that way or colours shift.
      "-bsf:v " + (enc == "av1" ? "av1_metadata=color_primaries=1:transfer_characteristics=1:matrix_coefficients=6:color_range=tv "
        : (enc == "hevc" ? "hevc" : "h264") + "_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=6:video_full_range_flag=0 ") +
      // fifo writes from its own thread with a few minutes of room in memory, so a disk kept
      // busy by saving a clip can't stall the recording.
      "-c:a aac -b:a 192k -b:a:2 128k -max_interleave_delta 2000000 -f fifo -queue_size 20000 -fifo_format segment -format_opts segment_time=2:segment_format=" + (enc == "av1" ? "nut:segment_format_options=write_index=0" : "mpegts") + " " + (ram ? Memory.Feed.Root : "") + stem + "%06d" + ext;
    var tail = new Queue<string>();
    using (ram ? new Memory.Feed(stem, ext) : null) using (var p = new Process()) {
      p.StartInfo = new ProcessStartInfo(Cfg.Ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = buffer };
      frames = 0; frameAt = Clock.Now100();
      p.ErrorDataReceived += (s, e) => { if (e.Data != null && !e.Data.Contains("Guessed Channel Layout")) lock (tail) { tail.Enqueue(e.Data); if (tail.Count > 6) tail.Dequeue(); } };
      p.OutputDataReceived += (s, e) => {
        long f; if (e.Data != null && e.Data.StartsWith("frame=") && long.TryParse(e.Data.Substring(6).Trim(), out f) && f > frames) { frames = f; Interlocked.Exchange(ref frameAt, Clock.Now100()); }
      };
      p.Start(); Native.Tie(p); p.BeginErrorReadLine(); p.BeginOutputReadLine();
      try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
      string stuck = null; bool stop = false;
      var writer = new Thread(() => {
        try {
          var os = p.StandardInput.BaseStream; long pos = Clock.Frame(start); var buf = new byte[Mixer.C * Mixer.Bytes];
          while (!stop) {
            long end = sound.End; if (end - pos > 48000 * 20) { stuck = "fell 20 s behind"; return; }   // also catches sleep/resume
            for (; pos + Mixer.C <= end && !stop; pos += Mixer.C) { sound.Read(pos, buf); os.Write(buf, 0, buf.Length); }
            os.Flush(); Thread.Sleep(10);
          }
        } catch (Exception ex) { if (!stop) stuck = "sound feed: " + ex.Message; }
      }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
      writer.Start();
      string why = null; var age = Stopwatch.StartNew(); bool told = false;
      while (why == null) {
        if (p.WaitForExit(250)) { why = "ffmpeg exited (" + p.ExitCode + ")"; break; }
        double idle = (Clock.Now100() - Interlocked.Read(ref frameAt)) / 1e7;
        if (frames > 0 && !told) { told = Recording = true; if (!quiet) Say("recording" + (dda ? " (fallback capture)" : "") + ", started in " + age.ElapsedMilliseconds + " ms"); }
        Stalled = idle > 2;
        if (Stop) why = "turned off"; else if (Paused) why = "paused"; else if (Space.Full && !ram) why = "disk full";
        else if (Reload) why = "settings changed";
        else if (idle > (frames > 0 ? 10 : 15)) why = "no new frames for " + (int)idle + " s";
        else if (stuck != null) { if (!p.WaitForExit(500)) why = stuck; }
        // ffmpeg timestamps wrap at 26 h: start fresh daily, at a quiet moment if there is one.
        else if (age.Elapsed.TotalHours > 24 || (age.Elapsed.TotalHours > 6 && !rec.Cams.Any(x => Screens.Fullscreen(x.Mon.Box)))) why = "routine refresh";
      }
      stop = true; Stalled = false;
      if (!p.HasExited) {   // closing its input lets ffmpeg finish the current piece
        ThreadPool.QueueUserWorkItem(_ => { try { p.StandardInput.Close(); } catch { } });
        try { if (!p.WaitForExit(300)) p.Kill(); } catch { }
        p.WaitForExit(3000);
      }
      writer.Join(1000);
      lock (tail) if (tail.Count > 0 && why != "paused" && why != "settings changed") why += " | " + string.Join(" / ", tail.ToArray());
      return why;
    }
  }
}

// Keeps an eye on the drives. Getting low: say how many clips still fit. Nearly full: shorten the buffer.
// Full even so: stop recording until there is room again. Saved clips are never deleted.
static class Space {
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool GetDiskFreeSpaceExW(string dir, out long mine, out long total, out long free);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool GetVolumePathNameW(string file, StringBuilder root, int n);
  public const long Low = 1L << 30, Stop = 300L << 20, Spare = 100L << 20;      // shorten the buffer below Low, stop below Stop
  public static volatile bool Full, Short; public static volatile string Notice;      // Notice: to be shown once
  static bool warned;
  // Free bytes where this folder is or will be, or -1 if Windows can't tell.
  public static long Free(string dir) {
    long f, t, a; for (string d = dir; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d)) if (GetDiskFreeSpaceExW(d.TrimEnd('\\') + "\\", out f, out t, out a)) return f; return -1;
  }
  static string Root(string dir) { var b = new StringBuilder(1024); return GetVolumePathNameW(dir, b, b.Capacity) ? b.ToString() : Path.GetPathRoot(dir); }
  public static bool Same(string a, string b) { return string.Equals(Root(a), Root(b), StringComparison.OrdinalIgnoreCase); }
  public static string Name(string dir) { return Root(dir).TrimEnd('\\'); }
  public static string Size(long b) { return b < 0 ? "unknown" : (b / 1e9).ToString(b < 10000000000 ? "0.0" : "0") + " GB"; }
  public static string Trouble { get { return Full ? "Disk full, not recording. Free up space on " + Name(Cfg.Buffer) : Short ? Name(Cfg.Buffer) + " is almost full, so clips are shorter than usual" : null; } }

  public static void Check(Recorder rec, int n) {
    if (n % 5 == 0) Saver.Retry();
    if (Cfg.RamOn) Full = Short = false;
    else {
      long free = Free(Cfg.Buffer); bool was = Full;
      if (free >= 0 && free < Low && Cfg.Record == 1 && Squeeze(Low * 5 / 4 - free)) { if (!Short) Log.Say("only " + Size(free) + " free on " + Name(Cfg.Buffer) + ", shortening the buffer"); Short = true; free = Free(Cfg.Buffer); }
      if (free < 0 || free > Low * 3 / 2) Short = false;
      Full = free >= 0 && free < (was ? Low * 3 / 4 : Stop); if (was && !Full) Log.Say("there is room again on " + Name(Cfg.Buffer));
    }
    if (n % 30 != 10 || Cfg.Record == 0) return;
    long fit = Fits(); if (fit > 4) warned = false;
    if (fit < 3 && !warned && !Full && !Short) { warned = true; Notice = Name(Cfg.Clips) + (fit > 0 ? " is almost full: room for about " + fit + " more clip" + (fit > 1 ? "s" : "") : " has no room for another clip"); Log.Say("warning: " + Notice); }
  }
  // How many more full-length clips fit, after leaving room for the buffer to fill up.
  public static long Fits() {
    long free = Free(Cfg.Clips), clip = Math.Max(1, (long)Cfg.Size); if (free < 0) return 1000; free -= Low;
    if (Same(Cfg.Clips, Cfg.Buffer)) free -= Cfg.RamOn ? clip : Math.Max(0, clip - Cfg.Buffers.Where(d => Directory.Exists(d) && Same(d, Cfg.Buffer)).SelectMany(Saver.In).Sum(f => Length(f)));
    return Math.Max(0, free / clip);
  }
  static long Length(FileInfo f) { try { return f.Length; } catch { return 0; } }      // it may just have been deleted
  // Lets a clip that is waiting for space have that of old footage, if that is enough to make it fit.
  public static bool MakeRoom(long need) {
    if (need <= 0) return true; if (Cfg.RamOn || !Same(Cfg.Clips, Cfg.Buffer) || Spareable().Sum(f => Length(f)) < need) return false;
    Log.Say("deleting " + Size(need) + " of old footage to make room for a clip"); Squeeze(need); return true;
  }
  // Deletes the oldest footage, but not the last half minute, and nothing a waiting save still needs: that wouldn't free anything.
  static bool Squeeze(long need) {
    bool any = false; foreach (var f in Spareable()) {
      if (need <= 0 || Thread.VolatileRead(ref Saver.Gathering) > 0) break;
      try { long k = f.Length; f.Delete(); need -= k; any = true; } catch { }
    }
    return any;
  }
  static FileInfo[] Spareable() {
    var cut = DateTime.UtcNow.AddSeconds(-30); var dirs = Cfg.Buffers.Where(d => Directory.Exists(d) && Same(d, Cfg.Buffer)).ToArray();
    var held = new HashSet<string>(dirs.SelectMany(d => Directory.GetDirectories(d)).SelectMany(Saver.In).Select(f => f.Name));
    return dirs.SelectMany(Saver.In).Where(f => f.LastWriteTimeUtc < cut && !held.Contains(f.Name)).OrderBy(f => f.LastWriteTimeUtc).ToArray();
  }
}

class NoRoom : Exception {
  public NoRoom(string dir, long need, long free, string then) : base("Not enough space on " + Space.Name(dir) + ": this clip needs " + Space.Size(need) + ", " + Space.Size(free) + " is free. " + then) { }
}

static class Saver {
  static readonly object joining = new object();
  static long last; public static volatile bool Closing;
  // Saves that didn't fit on the disk, and when each may be tried again. They are finished as soon as there is room.
  static readonly Dictionary<string, long> held = new Dictionary<string, long>();
  public static int Held { get { lock (held) return held.Count; } }
  static long Need(long bytes) { return bytes + bytes / 50 + Space.Spare; }
  public static void Retry() {
    if (Thread.VolatileRead(ref Waiting) > 0 || Closing) return; string go = null;
    lock (held) {
      foreach (var h in held.Keys.ToArray()) {
        if (!Directory.Exists(h)) { held.Remove(h); continue; }
        long free = Space.Free(Cfg.Clips); if (Clock.Now100() > held[h] && (free < 0 || Space.MakeRoom(Need(In(h).Sum(f => f.Length)) - free))) { go = h; held.Remove(h); break; }
      }
    }
    if (go != null) { Log.Say("there is room now, saving " + go); Work(() => Finish(go)); }
  }
  // The newest clip: what the last save made, or else what is in the folder.
  static volatile string made_;
  public static string LastClip { get {
    string m = made_; if (m != null && File.Exists(m)) return m;
    try { return new DirectoryInfo(Cfg.Clips).GetFiles("Clip *.mp4").OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName).FirstOrDefault(); } catch { return null; }
  } }
  public static void OpenLast() { string f = LastClip; if (f == null) Tell("There are no clips yet", false); else Process.Start("explorer.exe", "\"" + f + "\""); }
  public static long ClipsSize() { try { return new DirectoryInfo(Cfg.Clips).GetFiles("Clip *.mp4").Sum(f => f.Length); } catch { return -1; } }
  public static Action<string, bool> Tell = (s, bad) => { };
  public static void Save(double seconds) {
    if (Closing) return; long now = Clock.Now100(); if (now - Interlocked.Exchange(ref last, now) < 10000000) return;
    Chime("Windows Notify System Generic.wav"); Work(() => Do(seconds));
  }
  static void Chime(string f) { try { new System.Media.SoundPlayer(Path.Combine(Environment.GetEnvironmentVariable("WINDIR"), "Media", f)).Play(); } catch { } }
  public static IEnumerable<FileInfo> In(string d) { return new DirectoryInfo(d).GetFiles("r*_*").Where(f => f.Extension == ".ts" || f.Extension == ".nut"); }   // MPEG-TS can't hold AV1, so that goes in NUT
  // Names look like r<start time>-<format>[-<screen>]_<number>; without a screen it's the main one.
  static string ScreenOf(string name) { var a = name.Split('_')[0].Split('-'); return a.Length > 2 ? a[2] : "main"; }
  static DateTime Even(DateTime t) { return new DateTime(t.Ticks - t.Ticks % 20000000, t.Kind); }
  static Piece[] Pieces() {
    return Cfg.Buffers.Where(Directory.Exists).SelectMany(In).Select(f => new Piece { Name = f.Name, Made = f.CreationTimeUtc, Written = f.LastWriteTimeUtc, File = f })
      .Concat(Memory.All()).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
  }

  public static int Percent = -1, Waiting;      // for the display: progress of the current save, and how many follow
  public static int Gathering;        // the sweeper waits while pieces are being set aside
  static long doneBytes, allBytes;

  // av1_metadata drops the half-written last frame of an interrupted recording, which would make the mp4 unreadable.
  // Players use the first track, editors show all three.
  static readonly string Tracks = string.Concat(new[] { "Mix", "PC", "Mic" }.Select((n, i) => "-metadata:s:a:" + i + " title=" + n + " -metadata:s:a:" + i + " handler_name=" + n + " -disposition:a:" + i + (i == 0 ? " default " : " 0 ")).ToArray());
  static void Join(string hold, List<string> names, string dst) {
    var list = new StringBuilder("ffconcat version 1.0\n"); int runs = 0;
    foreach (var g in names.GroupBy(n => n.Split('_')[0])) { runs++; list.Append("file 'concat:" + string.Join("|", g.Select((n, i) => i > 0 && n.EndsWith(".nut") ? "subfile,,start,25,end,0,,:" + n : n).ToArray()) + "'\n"); }   // NUT starts with a 25-byte label that may only appear once
    File.WriteAllText(Path.Combine(hold, "list.txt"), list.ToString());
    var sw = Stopwatch.StartNew(); var err = new StringBuilder(); long want = names.Sum(n => new FileInfo(Path.Combine(hold, n)).Length);
    var psi = new ProcessStartInfo(Cfg.Ffmpeg, "-hide_banner -nostdin -loglevel error -progress pipe:1 -stats_period 0.5 -y -protocol_whitelist file,concat,subfile -safe 0 -f concat -i list.txt -map 0:v -map 0:a -c copy " + (names[0].Contains("xhevc") ? "-tag:v hvc1 " : names[0].Contains("xav1") ? "-tag:v av01 -bsf:v av1_metadata " : "") + (names[0].Contains("x3a") ? Tracks : "") + "-bsf:a aac_adtstoasc -f mp4 \"" + dst + ".part\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = hold };
    try {
    using (var p = Process.Start(psi)) {
      Native.Tie(p); try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
      p.ErrorDataReceived += (s, e) => { if (e.Data != null && err.Length < 2000) err.Append(e.Data + "\n"); }; p.BeginErrorReadLine();
      string l; long v; while ((l = p.StandardOutput.ReadLine()) != null) if (l.StartsWith("total_size=") && long.TryParse(l.Substring(11), out v)) {
        Percent = (int)Math.Min(99, (doneBytes + v) * 100 / Math.Max(1, allBytes));
      }
      p.WaitForExit();
      long got = File.Exists(dst + ".part") ? new FileInfo(dst + ".part").Length : 0;
      if (p.ExitCode != 0 || got < want * 0.8) throw new Exception("joining failed (" + p.ExitCode + "), the raw pieces are kept in " + hold + " " + err);
    }
    // ffmpeg can report success for a file that won't open, so open it before giving up the pieces.
    using (var p = Process.Start(new ProcessStartInfo(Cfg.Ffmpeg, "-nostdin -loglevel quiet -i \"" + dst + ".part\" -map 0:v -c copy -frames:v 1 -f null -") { UseShellExecute = false, CreateNoWindow = true })) {
      Native.Tie(p); p.WaitForExit(); if (p.ExitCode != 0) throw new Exception("the finished clip doesn't open, the raw pieces are kept in " + hold);
    }
    } catch {      // half a video is no use and may be what fills the disk
      try { File.Delete(dst + ".part"); } catch { }
      long free = Space.Free(Cfg.Clips); if (err.ToString().Contains("No space left") || (free >= 0 && free < Need(want))) { Log.Say("the disk filled up while saving " + dst); Hold(hold, Need(want), free, 30); }
      throw;
    }
    if (File.Exists(dst)) File.Delete(dst);      // left by an interrupted save of this same clip
    File.Move(dst + ".part", dst); doneBytes += want;
    Log.Say("saved " + dst + " (" + new FileInfo(dst).Length / 1000000 + " MB, " + names.Count + " pieces, " + runs + " run(s), joined in " + sw.ElapsedMilliseconds + " ms)" + (err.Length > 0 ? " notes: " + err.ToString().Split('\n')[0] : ""));
  }

  static void Do(double seconds) {
    DateTime at = DateTime.UtcNow, local = DateTime.Now;
    // Wait for the piece holding the key press to be finished (a newer one begins after it), on every screen being recorded.
    for (int i = 0; i < 80; i++) { var l = Pieces().GroupBy(p => ScreenOf(p.Name)).Select(g => g.Last().Made).Where(t => t > at.AddSeconds(-6)).ToArray(); if (l.Length > 0 && l.All(t => t > at.AddSeconds(0.6))) break; if ((Cfg.Record == 0 || Space.Full) && i >= 20) break; Thread.Sleep(100); }
    Interlocked.Increment(ref Gathering); string hold;
    try { hold = Gather(seconds, at, local); } finally { Interlocked.Decrement(ref Gathering); }
    Finish(hold);
  }

  static string Gather(double seconds, DateTime at, DateTime local) {
    var all = Pieces().GroupBy(p => ScreenOf(p.Name)).SelectMany(g => g.Last().Made > at.AddSeconds(0.6) ? g.Take(g.Count() - 1) : g).ToArray();
    var pick = all.Where(p => { if (p.File != null) { p.File.Refresh(); p.Written = p.File.LastWriteTimeUtc; } return Even(p.Written) > at.AddSeconds(-seconds); }).ToArray();
    if (pick.Length == 0) throw new Exception(Cfg.Record == 0 ? "recording is off" : "nothing recorded yet");
    var end = pick[pick.Length - 1].File; string home = end != null ? end.DirectoryName : Cfg.Buffer, hold = Path.Combine(home, "save-" + local.ToString("yyyyMMdd-HHmmss")), making = Path.Combine(home, "new-" + local.ToString("yyyyMMdd-HHmmss"));
    long copy = pick.Sum(p => p.File == null ? p.Length : Space.Same(p.File.FullName, home) ? 0 : p.File.Length), free = Space.Free(home);
    if (copy > 0 && free >= 0 && free < Need(copy)) throw new NoRoom(home, Need(copy), free, "Free up space and save again.");
    Directory.CreateDirectory(making); Cfg.UseBuffer(home);
    try {
    // Hard links keep the pieces safe from the sweeper without copying anything (only pieces in memory or on another drive are copied).
    foreach (var p in pick) { string to = Path.Combine(making, p.Name); var f = p.File; if (f == null) Memory.WriteTo(p, to); else if (!Native.CreateHardLink(to, f.FullName, IntPtr.Zero)) f.CopyTo(to); }
    Directory.Move(making, hold); return hold;
    } catch { try { Directory.Delete(making, true); } catch { } throw; }
  }

  // Turns a folder of kept pieces into a clip. The folder is only deleted once everything is
  // saved, so a save cut short by a crash or shutdown is redone at the next start.
  static void Finish(string hold) {
    int made = 0; string first = null;
    lock (joining) {
      // A finished video is noted in a .done file with the names of its pieces, so that a later try skips it.
      var done = new HashSet<string>(Directory.GetFiles(hold, "*.done").SelectMany(File.ReadAllLines)); foreach (var n in done) File.Delete(Path.Combine(hold, n));
      var kept = In(hold).Where(f => f.Length > 0).ToList();
      if (kept.Count + done.Count == 0) { Directory.Delete(hold, true); throw new Exception("no footage to save"); }
      doneBytes = 0; allBytes = kept.Sum(f => f.Length); Percent = 0;
      try {
        DateTime when = DateTime.ParseExact(Path.GetFileName(hold).Substring(5), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(Cfg.Clips); string stem = Path.Combine(Cfg.Clips, "Clip " + when.ToString("yyyy-MM-dd HH.mm.ss"));
        foreach (var f in Directory.GetFiles(Cfg.Clips, Path.GetFileName(stem) + "*.part")) File.Delete(f);      // left by an earlier try
        long room = Space.Free(Cfg.Clips), need = Need(allBytes); if (kept.Count > 0 && room >= 0 && !Space.MakeRoom(need - room)) Hold(hold, need, room, 0);
        var screens = kept.Select(f => f.Name).Concat(done).OrderBy(n => n, StringComparer.Ordinal).GroupBy(ScreenOf).OrderBy(g => g.Key == "main" ? 0 : 1).ToArray();
        foreach (var g in screens) {
          // Usually one file per screen. If the video settings changed inside this clip, one file per setting.
          var parts = new List<List<string>>(); string prev = null;
          foreach (var f in g) { string run = f.Split('_')[0], fm = run.Substring(run.IndexOf('-') + 1); if (parts.Count == 0 || fm != prev) parts.Add(new List<string>()); parts[parts.Count - 1].Add(f); prev = fm; }
          for (int i = 0; i < parts.Count; i++) {
            string dst = stem + (screens.Length > 1 ? " " + g.Key : "") + (parts.Count > 1 ? " part " + (i + 1) : "") + ".mp4"; if (made++ == 0) first = dst;
            if (done.Contains(parts[i][0])) continue;
            Join(hold, parts[i], dst); File.WriteAllLines(Path.Combine(hold, Path.GetFileName(dst) + ".done"), parts[i].ToArray()); foreach (var n in parts[i]) File.Delete(Path.Combine(hold, n));
          }
        }
        Directory.Delete(hold, true); made_ = first;
      } finally { Percent = -1; }
    }
    long fit = Space.Fits();
    Chime("Windows Proximity Notification.wav");
    Tell((made > 1 ? "Clip saved as " + made + " videos (" : "Clip saved (") + (allBytes / 1e9).ToString("0.0") + " GB)" + (fit >= 3 ? "" : fit == 0 ? ". No room for another on " + Space.Name(Cfg.Clips) : ". Room for about " + fit + " more on " + Space.Name(Cfg.Clips)), fit < 3);
  }
  // Keeps the pieces of a clip that doesn't fit, for Retry.
  static void Hold(string hold, long need, long free, int wait) {
    lock (held) held[hold] = Clock.Now100() + wait * 10000000L; throw new NoRoom(Cfg.Clips, need, free, "It will be saved when there is room.");
  }

  static void Work(Action a) {
    Interlocked.Increment(ref Waiting);
    new Thread(() => {
      try { a(); } catch (NoRoom ex) { Log.Say("SAVE WAITING: " + ex.Message); Chime("Windows Critical Stop.wav"); Tell(ex.Message, true); }
      catch (Exception ex) { Log.Say("SAVE FAILED: " + ex); Chime("Windows Critical Stop.wav"); Tell("Clip save failed: " + ex.Message.Split('(')[0], true); }
      finally { Interlocked.Decrement(ref Waiting); }
    }).Start();
  }
  public static void Resume() {
    try {
      foreach (var d in Cfg.Buffers.Where(Directory.Exists).SelectMany(b => Directory.GetDirectories(b, "new-*")).Where(d => Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddMinutes(-1))) Directory.Delete(d, true);      // never got as far as a save
      foreach (var d in Cfg.Buffers.Concat(new[] { Cfg.Buffer }).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists).SelectMany(b => Directory.GetDirectories(b, "save-*")).OrderBy(x => x, StringComparer.Ordinal)) { string h = d; Log.Say("finishing an interrupted save: " + h); Work(() => Finish(h)); }
    } catch (Exception ex) { Log.Say("resume: " + ex.Message); }
  }
}

// Remembers how we last ran, so that a start by the task can tell a new sign-in from a crash or an Exit.
static class Session {
  static readonly string F = Path.Combine(Cfg.Dir, "session.txt");
  public static void Write(string state) { try { File.WriteAllText(F, Away.Logon + " " + state); } catch (Exception ex) { Log.Say("session: " + ex.Message); } }
  // start = asked for, so always go; running = we are still there or crashed; exited = stay closed until the next sign-in.
  public static bool MayStart() {
    string[] t; try { if (!File.Exists(F)) return true; t = File.ReadAllText(F).Trim().Split(' '); } catch { return true; }
    if (t.Length != 2 || t[1] == "start") return true;
    if (t[0] != Away.Logon.ToString()) return Cfg.AtSignIn == 1;
    return t[1] != "exited" && Cfg.Revive == 1;
  }
}

// Starting with Windows: a scheduled task that runs us at sign-in with administrator rights, and
// again within a minute if we ever stop. Session then decides whether to go on. With both switches off the task is disabled.
static class Startup {
  static readonly string Exe = Application.ExecutablePath; public static string User = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
  public static int Schtasks(string args, bool admin, out string text) {
    var psi = new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = admin, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = !admin, RedirectStandardError = !admin };
    if (admin) psi.Verb = "runas";      // asks for permission only if we don't have it already
    using (var p = Process.Start(psi)) {
      text = ""; if (!admin) { p.ErrorDataReceived += (s, e) => { }; p.BeginErrorReadLine(); text = p.StandardOutput.ReadToEnd(); }
      p.WaitForExit(); return p.ExitCode;
    }
  }
  static string Xml(string s) { return System.Security.SecurityElement.Escape(s); }
  static bool Ours(out bool enabled) {
    string t; enabled = false; if (Schtasks("/query /tn ClipKeeper /xml", false, out t) != 0) return false;
    int i = t.IndexOf("<Settings>"), j = t.IndexOf("</Settings>"); enabled = i >= 0 && j > i && !t.Substring(i, j - i).Contains("<Enabled>false</Enabled>");
    return t.IndexOf(Xml(Exe), StringComparison.OrdinalIgnoreCase) >= 0 && t.Contains("--auto");
  }
  public static bool On { get { try { bool e; return Ours(out e) && e; } catch { return false; } } }
  public static void Choose(bool signIn, bool revive) {
    if (On != (signIn || revive)) Set(signIn || revive);
    Cfg.AtSignIn = signIn ? 1 : 0; Cfg.Revive = revive ? 1 : 0; Cfg.Save(); Log.Say("start with PC: " + (signIn ? "on" : "off") + ", restart after a crash: " + (revive ? "on" : "off"));
  }
  public static void Set(bool on) {
    string t; bool e;
    if (Ours(out e) || !on) { if (Schtasks("/change /tn ClipKeeper " + (on ? "/enable" : "/disable"), true, out t) != 0) throw new Exception("Windows refused to change the startup task"); return; }
    string me = Xml(User), again = "<Repetition><Interval>PT1M</Interval></Repetition>", f = Path.Combine(Path.GetTempPath(), "clipkeeper-task.xml");
    File.WriteAllText(f, "<?xml version=\"1.0\" encoding=\"UTF-16\"?><Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
      "<RegistrationInfo><Description>Always-on replay buffer (ffmpeg).</Description></RegistrationInfo>" +
      "<Triggers><TimeTrigger>" + again + "<StartBoundary>" + DateTime.Now.AddMinutes(1).ToString("s", CultureInfo.InvariantCulture) + "</StartBoundary></TimeTrigger><LogonTrigger>" + again + "<UserId>" + me + "</UserId></LogonTrigger></Triggers>" +
      "<Principals><Principal id=\"Author\"><UserId>" + me + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
      "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority></Settings>" +
      "<Actions Context=\"Author\"><Exec><Command>" + Xml(Exe) + "</Command><Arguments>--auto</Arguments><WorkingDirectory>" + Xml(Cfg.Dir.TrimEnd('\\')) + "</WorkingDirectory></Exec></Actions></Task>", Encoding.Unicode);
    try { if (Schtasks("/create /tn ClipKeeper /f /xml \"" + f + "\"", true, out t) != 0) throw new Exception("Windows refused to create the startup task"); } finally { File.Delete(f); }
  }
}

// The parts of installing and uninstalling that only the app knows how to do. setup.iss calls these.
static class Setup {
  const string Lock = @"Local\ClipKeeper"; static readonly string Quit = Path.Combine(Cfg.Dir, "quit.now"), Exe = Application.ExecutablePath;
  // The one running copy holds this. Without administrator rights we may not be allowed to touch it, but then it exists.
  public static Mutex Claim(out bool first) { try { return new Mutex(true, Lock, out first); } catch (UnauthorizedAccessException) { first = false; return null; } }
  public static bool Running { get { try { Mutex.OpenExisting(Lock).Dispose(); return true; } catch (WaitHandleCannotBeOpenedException) { return false; } catch (UnauthorizedAccessException) { return true; } } }
  // Asks the running copy to finish its last piece and leave.
  static bool Stop(int seconds) {
    try { if (!Running) return true; File.WriteAllText(Quit, ""); for (int i = 0; i < seconds * 10 && Running; i++) Thread.Sleep(100); return !Running; } finally { try { File.Delete(Quit); } catch { } }
  }
  public static bool Asked() { if (!File.Exists(Quit)) return false; try { File.Delete(Quit); } catch { } return true; }
  static void Kill(int parent) {      // versions before 1.5.1 don't leave when asked
    int me = Process.GetCurrentProcess().Id;
    foreach (var p in Process.GetProcesses()) try {
      if (p.Id == me || p.Id == parent || !p.ProcessName.StartsWith("ClipKeeper", StringComparison.OrdinalIgnoreCase)) continue;
      if (string.Equals(Path.GetDirectoryName(p.MainModule.FileName), Cfg.Dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) { Log.Say("setup: stopping an older version"); p.Kill(); p.WaitForExit(5000); }
    } catch (Exception ex) { Log.Say("setup: " + ex.Message); }
  }
  // Runs us again with administrator rights; Windows asks for permission. False if that was refused.
  static bool Admin(string what) {
    try { using (var p = Process.Start(new ProcessStartInfo(Exe, what + " " + Process.GetCurrentProcess().Id + " \"" + Startup.User + "\"") { UseShellExecute = true, Verb = "runas" })) { p.WaitForExit(); return p.ExitCode == 0; } }
    catch (Exception ex) { Log.Say("setup: " + ex.Message); return false; }
  }
  public static int Run(string[] a) {
    bool direct = a.Contains("--direct"); string t;      // direct: without administrator rights, so without starting at sign-in
    if (a[0] == "--setup") {
      Session.Write("start");
      bool ok = !direct && Admin("--setup-admin"); if (direct) Stop(10);
      for (int i = 0; ok && i < 100 && !Running; i++) Thread.Sleep(100);
      if (!Running) Process.Start(new ProcessStartInfo(Exe, "--auto") { UseShellExecute = false, WorkingDirectory = Cfg.Dir });
      foreach (var f in Directory.GetFiles(Cfg.Dir, "*.old")) try { File.Delete(f); } catch { }
      Log.Say("setup: installed version " + Updater.Version + (ok ? "" : ", without starting at sign-in")); return 0;
    }
    if (a[0] == "--remove") {      // settings are needed to know where the buffer is
      if (!(direct ? Stop(20) : Admin("--remove-admin"))) return 1;
      Cfg.Load(); foreach (var d in Cfg.Buffers.Concat(new[] { Cfg.Buffer }).Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)) try {
        foreach (var f in Saver.In(d)) f.Delete(); if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);      // clips that were not finished yet stay
      } catch (Exception ex) { Log.Say("setup: " + ex.Message); }
      return 0;
    }
    int parent = int.Parse(a[1]); Startup.User = a[2];
    if (a[0] == "--setup-admin") {
      Stop(5); Kill(parent); Session.Write("start"); if (!Startup.On) Startup.Set(true); Startup.Schtasks("/run /tn ClipKeeper ", true, out t); return 0;
    }
    Startup.Schtasks("/delete /tn ClipKeeper /f", true, out t); Stop(20); Kill(parent); return Running ? 1 : 0;      // --remove-admin
  }
  // Windows lists the installed version, which our own updates change.
  public static void ShowVersion() {
    try { using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E0B7C52-3B1F-4F0E-9C55-5A3D0C1E8B47}_is1", true)) if (k != null && (string)k.GetValue("DisplayVersion") != Updater.Version) k.SetValue("DisplayVersion", Updater.Version); } catch { }
  }
}

// Looks for a new version on GitHub once a day, and installs it when asked to. The old version keeps
// watch from ClipKeeper.previous.exe and puts itself back if the new one doesn't get going.
static class Updater {
  public const string Version = "1.6.0";
  const string Api = "https://api.github.com/repos/nicholasmayerrupert/ClipKeeper/releases/latest", Files = "https://github.com/nicholasmayerrupert/ClipKeeper/releases/";
  static readonly string Exe = Application.ExecutablePath, New = Path.Combine(Cfg.Dir, "ClipKeeper.new.exe"), Old = Path.Combine(Cfg.Dir, "ClipKeeper.previous.exe"),
    Pending = Path.Combine(Cfg.Dir, "update.pending"), Failed = Path.Combine(Cfg.Dir, "update.failed");      // Pending is there until the new version has shown that it works
  public static volatile string Text = "Version " + Version, Found; static volatile string url, hash; static volatile bool busy, broken; static readonly object l = new object();
  public static Action Quit = () => { };

  public static void Start() {
    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;      // TLS 1.2
    new Thread(() => { Thread.Sleep(20000); while (true) { bool ok = Cfg.Updates == 0 || Found != null || Check(); Thread.Sleep(ok ? 86400000 : 3600000); } }) { IsBackground = true }.Start();
  }
  static WebClient Web() { var w = new WebClient(); w.Headers["User-Agent"] = "ClipKeeper"; return w; }
  static bool Check() {
    lock (l) try {
      string t; using (var w = Web()) t = w.DownloadString(Api);
      var v = Regex.Match(t, "\"tag_name\":\\s*\"v?(\\d+\\.\\d+\\.\\d+)\""); if (!v.Success) throw new Exception("no version in the answer");
      if (new Version(v.Groups[1].Value) <= new Version(Version)) { Text = "Version " + Version + ", up to date"; return true; }
      if (File.Exists(Failed) && File.ReadAllText(Failed).Trim() == v.Groups[1].Value) { Text = "Version " + Version + ". " + v.Groups[1].Value + " didn't work on this PC"; return true; }
      var f = Regex.Match(t, "\"name\":\\s*\"ClipKeeper\\.exe\".*?\"digest\":\\s*\"sha256:([0-9a-f]{64})\".*?\"browser_download_url\":\\s*\"([^\"]+)\"", RegexOptions.Singleline);
      if (!f.Success || !f.Groups[2].Value.StartsWith(Files)) throw new Exception("no ClipKeeper.exe in version " + v.Groups[1].Value);
      hash = f.Groups[1].Value; url = f.Groups[2].Value; Found = v.Groups[1].Value; Text = "Update available: " + Found + ". Click to install"; Log.Say("update available: " + Found); return true;
    } catch (Exception ex) { Log.Say("looking for updates: " + ex.Message); Text = "Version " + Version + ", couldn't check for updates"; return false; }
  }
  public static void Click(IWin32Window w) {
    if (busy) return;
    if (broken) { Process.Start("explorer.exe", Files + "latest"); return; }
    if (Found != null && Cfg.RamOn && MessageBox.Show(w, "The buffer is in memory, so updating loses the last " + SettingsForm.Time(Cfg.Seconds) + ". Update now?", "ClipKeeper", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
    busy = true; if (Found == null) Text = "Checking for updates...";
    new Thread(() => { if (Found == null) { Check(); busy = false; } else Install(); }) { IsBackground = true }.Start();
  }
  static void Install() {
    bool moved = false;
    try {
      Text = "Downloading " + Found + "..."; using (var w = Web()) w.DownloadFile(url, New);
      using (var sha = System.Security.Cryptography.SHA256.Create()) using (var f = File.OpenRead(New)) if (BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant() != hash) throw new Exception("the download is damaged");
      if (System.Reflection.AssemblyName.GetAssemblyName(New).Version.ToString(3) != Found) throw new Exception("the download is not version " + Found);
      if (Saver.Waiting > 0) Text = "Updating when the clip is saved..."; while (Saver.Waiting > 0) Thread.Sleep(200);
      Text = "Updating..."; File.Delete(Old); File.Move(Exe, Old); moved = true; File.Move(New, Exe);      // a running program can't be overwritten, but it can be renamed
      File.WriteAllText(Pending, Recording() ? "recording" : "not recording"); Log.Say("updating from " + Version + " to " + Found);
      Process.Start(new ProcessStartInfo(Old, "--watch " + Process.GetCurrentProcess().Id + " " + Found + " \"" + Exe + "\"") { UseShellExecute = false, WorkingDirectory = Cfg.Dir });
      Quit();
    } catch (Exception ex) {
      Log.Say("update failed: " + ex.Message); broken = true; busy = false; Text = "Update failed. Click to download it yourself";
      try { File.Delete(Pending); if (moved) { File.Delete(Exe); File.Move(Old, Exe); } File.Delete(New); } catch (Exception e2) { Log.Say("undoing the update: " + e2.Message); }
    }
  }
  public static Func<bool> Recording = () => false;
  // The new version calls this all the time; once it records (or has a good reason not to), the update is done.
  static readonly Stopwatch age = Stopwatch.StartNew(); static bool done;
  public static void Working(bool recording) {
    if (done) return; if (!File.Exists(Pending)) { done = true; return; }
    if (recording || Away.Now || (age.Elapsed.TotalSeconds > 10 && File.ReadAllText(Pending) == "not recording")) { File.Delete(Pending); done = true; Log.Say("update to " + Version + " finished"); }
  }

  static Process[] Running(string exe) {
    return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Where(p => { try { return string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase); } catch { return false; } }).ToArray();
  }
  public static void Leaving() { try { File.Delete(Pending); } catch { } }      // closed by hand: no reason to go back to the old version
  static void Run(string exe) { Session.Write("start"); Process.Start(new ProcessStartInfo(exe, "--auto") { UseShellExecute = false, WorkingDirectory = Cfg.Dir }); }
  // Runs in the old version: start the new one, and go back if it stops or isn't working within 90 seconds.
  public static void Watch(int pid, string version, string exe) {
    try { using (var p = Process.GetProcessById(pid)) if (!p.WaitForExit(30000)) { p.Kill(); p.WaitForExit(5000); } } catch { }
    string why = null;
    try {
      Run(exe); var sw = Stopwatch.StartNew(); var gone = Stopwatch.StartNew();
      while (File.Exists(Pending) && why == null) {
        Thread.Sleep(250); if (Running(exe).Length > 0) gone.Restart();
        if (gone.Elapsed.TotalSeconds > 5) why = "it stopped"; else if (sw.Elapsed.TotalSeconds > 90) why = "it didn't start recording";
      }
    } catch (Exception ex) { why = ex.Message; }
    if (why == null) return;
    Log.Say("version " + version + " doesn't work here (" + why + "); going back to " + Version);
    for (int i = 0; i < 40; i++) try {
      foreach (var p in Running(exe)) { p.Kill(); p.WaitForExit(5000); }
      if (File.Exists(Old)) { File.Delete(exe); File.Move(Old, exe); }
      File.WriteAllText(Failed, version); File.Delete(Pending); break;
    } catch (Exception ex) { if (i == 39) Log.Say("going back failed: " + ex.Message); Thread.Sleep(500); }
    Run(exe);
  }
}

// ffmpeg only receives a frame when something on screen changes. On a still desktop this
// 1-pixel window blinks 4x a second so frames keep coming. There is one per recorded screen, hidden while a
// game is fullscreen there.
class Heartbeat : Form {
  bool flip;
  public Heartbeat() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = Color.Black; }
  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x8000000; c.Style = unchecked((int)0x80000000); return c; } }
  protected override void OnFormClosing(FormClosingEventArgs e) { e.Cancel = e.CloseReason == CloseReason.UserClosing; }   // only Windows shutting down may close it
  public Action Hotkey = () => { };
  // Two ways to notice the key, because a game can block registered hotkeys while it has focus: the
  // registered hotkey, and the key thread reading the keys directly. One press often arrives both ways.
  int lastAt; bool lastPolled, any;
  public void Press(bool polled, int at) {   // at = when the key went down, in Environment.TickCount time
    if (any && polled != lastPolled && Math.Abs(unchecked(at - lastAt)) < 300) return;   // the same press, seen the other way
    any = true; lastPolled = polled; lastAt = at; Log.Say("overlay key (" + (polled ? "read directly" : "hotkey") + ")"); Hotkey();
  }
  public void Listen(int vk) {
    using (new RealPixels()) CreateHandle();
    Away.Listen(Handle); bool ok = true; uint[] mods = { 1, 1 | 4, 1 | 2 };      // Alt, and Alt with Shift or Ctrl also held
    for (int i = 0; i < mods.Length; i++) ok &= Native.RegisterHotKey(Handle, i + 1, mods[i] | 0x4000, (uint)vk);
    Log.Say("Alt+" + SettingsForm.KeyName(vk) + (ok ? " opens the overlay" : " is taken by another program; use the tray dot"));
  }
  protected override void WndProc(ref Message m) { if (m.Msg == 0x312) Press(false, Native.GetMessageTime()); if (m.Msg == 0x218) Away.Power(m); base.WndProc(ref m); }
  public void Beat(bool on, Rectangle b) {
    if (!on) { if (Visible) Hide(); return; }
    using (new RealPixels()) {
    if (!Visible) { Show(); Native.SetLayeredWindowAttributes(Handle, 0, 255, 2); }
    Native.SetWindowPos(Handle, new IntPtr(-1), b.Right - 1, b.Bottom - 1, 1, 1, 0x10);
    flip = !flip; BackColor = flip ? Color.FromArgb(10, 10, 10) : Color.Black; Update();
    }
  }
}

// The on-screen status in the top right corner: a small dot (green = recording) that opens into
// a message or save progress. Clicks pass through it and it never takes focus.
class Pill : Form {
  string text = "", shown; bool bad, serious; Color dot; int percent = -1; long until;
  public Pill() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = SettingsForm.Bg; Font = new Font("Segoe UI", 11f); DoubleBuffered = true; }
  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x8000000; return c; } }
  protected override void OnFormClosing(FormClosingEventArgs e) { e.Cancel = e.CloseReason == CloseReason.UserClosing; }   // only Windows shutting down may close it
  public bool Busy { get { return Clock.Now100() < until || Saver.Waiting > 0; } }
  public void Say(string s, bool isBad, bool minor = false) { text = s; bad = isBad; serious = isBad && !minor; until = Clock.Now100() + (isBad ? 80000000 : 50000000); }
  public void Status(bool recording, bool paused, string down) {
    long now = Clock.Now100(); if (Cfg.Dot == 2 && down == null && !(serious && now < until)) { if (Visible) Hide(); shown = null; return; }      // only problems
    string t = ""; int pc = -1; var c = paused ? Color.Gray : recording ? Color.FromArgb(70, 200, 120) : Color.Orange;
    if (now < until && (Cfg.Dot != 2 || serious)) { t = text; if (bad) c = Color.Orange; }
    else if (Saver.Waiting > 0 && Cfg.Dot != 2) { pc = Math.Max(0, Saver.Percent); t = "Saving clip " + pc + "%" + (Saver.Waiting > 1 ? " (" + (Saver.Waiting - 1) + " more after this)" : ""); }
    else if (down != null) t = down;
    else if (Cfg.Dot == 0) { if (Visible) Hide(); shown = null; return; }
    string key = t + pc + c; if (key == shown && Visible) return;
    shown = key; dot = c; percent = pc; Draw_ = t;
    int w = t == "" ? SettingsForm.S(16) : TextRenderer.MeasureText(t, Font).Width + SettingsForm.S(48), h = SettingsForm.S(t == "" ? 16 : 42); var b = Screen.PrimaryScreen.Bounds;
    if (!Visible) { Show(); Native.SetLayeredWindowAttributes(Handle, 0, 225, 2); Native.HideFromCapture(Handle); }
    Native.SetWindowPos(Handle, new IntPtr(-1), b.Right - w - SettingsForm.S(12), b.Top + SettingsForm.S(24), w, h, 0x10);
    Invalidate();
  }
  string Draw_ = "";
  protected override void OnPaint(PaintEventArgs e) {
    var g = e.Graphics; g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; int d = SettingsForm.S(8);
    using (var b = new SolidBrush(dot)) g.FillEllipse(b, Draw_ == "" ? (Width - d) / 2 : SettingsForm.S(16), (Height - d) / 2, d, d);
    if (Draw_ != "") TextRenderer.DrawText(g, Draw_, Font, new Rectangle(SettingsForm.S(32), 0, Width, Height), Color.White, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    if (percent >= 0) using (var b = new SolidBrush(SettingsForm.Accent)) g.FillRectangle(b, 0, Height - SettingsForm.S(4), Width * percent / 100, SettingsForm.S(4));
  }
}

class Slider : Control {   // a dark slider with an optional live level bar underneath
  public int Min, Max = 100, Step = 1, Mark = -1; int val; public float Level = -1; public event Action Moved;
  public int Value { get { return val; } set { int v = Math.Max(Min, Math.Min(Max, (int)Math.Round((value - Min) / (double)Step) * Step + Min)); if (v != val) { val = v; Invalidate(); } } }
  public Slider() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.Selectable, true); TabStop = true; Cursor = Cursors.Hand; }
  int R { get { return SettingsForm.S(8); } }
  int X(int v) { return R + (int)((Width - 2 * R) * (v - Min) / (double)(Max - Min)); }
  void To(int x) { int o = val; Value = Min + (int)((x - R) * (double)(Max - Min) / Math.Max(1, Width - 2 * R)); if (o != val && Moved != null) Moved(); }
  protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) To(e.X); }
  protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) To(e.X); }
  protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || base.IsInputKey(k); }
  protected override void OnKeyDown(KeyEventArgs e) { int o = val; if (e.KeyCode == Keys.Left) Value -= Step; if (e.KeyCode == Keys.Right) Value += Step; if (o != val && Moved != null) Moved(); }
  protected override void OnGotFocus(EventArgs e) { Invalidate(); } protected override void OnLostFocus(EventArgs e) { Invalidate(); }
  protected override void OnPaint(PaintEventArgs e) {
    var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
    int y = Level >= 0 ? Height / 3 : Height / 2, th = SettingsForm.S(4), x = X(val);
    using (var b = new SolidBrush(SettingsForm.Line)) g.FillRectangle(b, R, y - th / 2, Width - 2 * R, th);
    using (var b = new SolidBrush(SettingsForm.Accent)) g.FillRectangle(b, R, y - th / 2, x - R, th);
    if (Mark >= Min && Mark <= Max) using (var b = new SolidBrush(SettingsForm.Dim)) g.FillRectangle(b, X(Mark) - 1, y - SettingsForm.S(8), 2, SettingsForm.S(16));
    using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, x - R + 1, y - R + 1, 2 * R - 2, 2 * R - 2);
    if (Focused) using (var p = new Pen(SettingsForm.Accent, 2)) g.DrawEllipse(p, x - R + 1, y - R + 1, 2 * R - 2, 2 * R - 2);
    if (Level >= 0) {   // level in decibels, -60 to 0
      double db = Level <= 0.001 ? 0 : Math.Min(1, (20 * Math.Log10(Level) + 60) / 60); int ly = Height - SettingsForm.S(8), w = (int)((Width - 2 * R) * db);
      using (var b = new SolidBrush(SettingsForm.Line)) g.FillRectangle(b, R, ly, Width - 2 * R, SettingsForm.S(5));
      using (var b = new SolidBrush(Level >= 0.98f ? Color.FromArgb(240, 90, 80) : Color.FromArgb(70, 200, 120))) g.FillRectangle(b, R, ly, w, SettingsForm.S(5));
    }
  }
}

class SettingsForm : Form {
  public static readonly Color Bg = Color.FromArgb(24, 25, 28), Panel_ = Color.FromArgb(44, 46, 51), Line = Color.FromArgb(62, 65, 72), Dim = Color.FromArgb(160, 164, 172), Accent = Color.FromArgb(76, 141, 255);
  static readonly float K = GetScale();
  static float GetScale() { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
  public static int S(int n) { return (int)(n * K); }
  readonly Recorder rec; readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 50 };
  readonly Button recOn, recOff; long clipsSize = -1; public Action Exit = () => { }; public Action<bool> Record = on => Cfg.Record = on ? 1 : 0;
  readonly Label status, videoHint, clipHint, qualityText, pcText, micText; readonly Slider quality, pc, mic, length; readonly TextBox lengthBox; readonly Button dev, pcDev, ptt, save, dir, buf; bool startup; string cant;
  Control pttRow; Button waiting; bool armed; int y; long applyAt; float pcLevel, micLevel; int slow;
  List<KeyValuePair<string, string>> mics, outs;

  public static string KeyName(int vk) {
    if (vk == 0xC0) return "`"; if (vk == 2) return "Right click"; if (vk == 4) return "Middle click"; if (vk == 5) return "Mouse 4"; if (vk == 6) return "Mouse 5";
    if (vk == 0x10) return "Shift"; if (vk == 0x11) return "Ctrl"; if (vk == 0x12) return "Alt"; if (vk == 0x14) return "Caps Lock"; if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
    return ((Keys)vk).ToString();
  }
  T Add<T>(T c, int x, int yy, int w, int h) where T : Control { c.SetBounds(S(x + left), S(yy), S(w), S(h)); Controls.Add(c); if (below != null && left == 0) below.Add(c); return c; }
  int left; List<Control> below;      // the column being filled, and what sits under the screens in the first one
  Label Text_(string t, int x, int yy, int w, Color c, float size = 9.5f, bool bold = false, ContentAlignment al = ContentAlignment.MiddleLeft) {
    return Add(new Label { Text = t, ForeColor = c, TextAlign = al, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular) }, x, yy, w, 28);
  }
  void Head(string t) { y += 10; Text_(t, 24, y, 300, Color.White, 11.5f, true); y += 36; }
  Button Flat(string t) { var b = new Button { Text = t, FlatStyle = FlatStyle.Flat, BackColor = Panel_, ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f), Cursor = Cursors.Hand }; b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Line; return b; }
  // A row of choices, one lit up.
  List<Button> Choice(string label, string[] names, Func<int> now, Action<int> pick) {
    Text_(label, 24, y, 120, Dim); int w = (356 - (names.Length - 1) * 6) / names.Length; var bs = new List<Button>();
    Action paint = () => { int n = now(); for (int i = 0; i < bs.Count; i++) { bs[i].BackColor = i == n ? Accent : Panel_; bs[i].FlatAppearance.MouseOverBackColor = i == n ? Accent : Line; } };
    for (int i = 0; i < names.Length; i++) { int me = i; var b = Add(Flat(names[i]), 150 + i * (w + 6), y, w, 30); b.Click += (s, e) => { pick(me); paint(); Changed(); }; bs.Add(b); }
    paint(); repaint += paint; y += 40; return bs;
  }
  // One row per screen, in the order they stand on the desk: off, or the height to record it at.
  // The rest of this column moves down to make room.
  int screensY, rows, leftEnd, rightEnd; string screensNow; readonly List<Control> screens = new List<Control>(); Action lightScreens = () => { };
  void FillScreens() {
    var all = Screens.All(); string now = string.Join("|", all.Select(m => m.Key + m.Box + m.Id + m.Lines).ToArray());
    if (now != screensNow && all.Length > 0) {
      screensNow = now; foreach (var c in screens) c.Dispose(); screens.Clear(); lightScreens = () => { };
      int was = left; left = 0; var keep = below; below = null;
      for (int i = 0; i < all.Length; i++) {
        var m = all[i]; int yy = screensY + i * 40; var hs = new[] { 0 }.Concat(m.Choices).ToArray();
        screens.Add(Text_(m.Title, 24, yy, 126, Dim)); int w = (356 - 44 - (hs.Length - 1) * 6) / (hs.Length - 1);
        for (int j = 0; j < hs.Length; j++) {
          int h = hs[j]; var z = m.At(h); var b = Add(Flat(h == 0 ? "Off" : z.Width + "\u00D7" + z.Height), h == 0 ? 150 : 200 + (j - 1) * (w + 6), yy, h == 0 ? 44 : w, 30); b.Font = new Font("Segoe UI", hs.Length > 5 ? 7f : hs.Length > 4 ? 8.25f : 9f); screens.Add(b);
          b.Click += (s, e) => {
            var on = Screens.On(); cant = h == 0 && on.Length == 1 && on[0].Id == m.Id ? "At least one screen has to stay on." : null;
            if (cant == null) Cfg.SetHeight(m.Id, h); Changed();
          };
          lightScreens += () => { bool lit = h == (Screens.Recorded().Any(x => x.Id == m.Id) ? m.Lines : 0); b.BackColor = lit ? Accent : Panel_; b.FlatAppearance.MouseOverBackColor = lit ? Accent : Line; };
        }
      }
      left = was; below = keep; int by = (all.Length - rows) * 40; rows = all.Length;
      if (below != null && by != 0) { foreach (var c in below) c.Top += S(by); leftEnd += by; ClientSize = new Size(ClientSize.Width, S(Math.Max(leftEnd, rightEnd) + Foot)); }
    }
    lightScreens();
  }
  // The bottom line: the version, or the update that is waiting.
  const int Foot = 44; readonly Button update;
  void ShowUpdate() {
    if (update.Text == Updater.Text) return; bool ready = Updater.Found != null;
    update.Text = Updater.Text; update.ForeColor = ready ? Color.White : Dim; update.BackColor = ready ? Accent : Bg; update.FlatAppearance.MouseOverBackColor = ready ? Accent : Panel_;
  }
  // Slider stops: 5 s apart up to 2 min, 15 s to 10 min, 30 s to 30 min, 1 min to 1 h, 5 min to 2 h. Anything else can be typed.
  static readonly int[] Lengths = Stops().ToArray();
  static IEnumerable<int> Stops() { for (int t = Cfg.MinLength; t <= Cfg.MaxLength; t += t < 120 ? 5 : t < 600 ? 15 : t < 1800 ? 30 : t < 3600 ? 60 : 300) yield return t; }
  static int Nearest(int t) { int b = 0; for (int i = 1; i < Lengths.Length; i++) if (Math.Abs(Lengths[i] - t) < Math.Abs(Lengths[b] - t)) b = i; return b; }
  public static string Time(int t) { return t >= 3600 ? t / 3600 + ":" + (t / 60 % 60).ToString("00") + ":" + (t % 60).ToString("00") : t / 60 + ":" + (t % 60).ToString("00"); }
  // "7:30" and "1:15:00" are times; a plain number is minutes, or seconds with an s after it.
  public static int ReadTime(string t) {
    t = t.Trim().ToLowerInvariant(); double v = 0, n; bool secs = t.EndsWith("s"); var ps = t.TrimEnd('s', 'm', ' ').Split(':'); if (ps.Length > 3) return -1;
    foreach (var p in ps) { if (!double.TryParse(p, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n) || n > 100000) return -1; v = v * 60 + n; }
    if (ps.Length == 1 && !secs) v *= 60;
    return (int)Math.Round(Math.Max(Cfg.MinLength, Math.Min(Cfg.MaxLength, v)));
  }
  void TypeLength() { int t = ReadTime(lengthBox.Text); if (t > 0 && t != Cfg.Seconds) { Cfg.Seconds = t; length.Value = Nearest(t); Changed(); } lengthBox.Text = Time(Cfg.Seconds); }
  Action repaint = () => { };
  Slider Slide(string label, int min, int max, int step, int val, out Label text, bool level) {
    Text_(label, 24, y, 120, Dim); var s = Add(new Slider { BackColor = Bg, Min = min, Max = max, Step = step, Level = level ? 0 : -1 }, 144, y - (level ? 2 : 0), 296, level ? 38 : 28); s.Value = val;
    text = Text_("", 440, y, 70, Color.White, 9.5f, false, ContentAlignment.MiddleRight); y += level ? 46 : 38; return s;
  }

  public SettingsForm(Recorder r) {
    rec = r; Text = "ClipKeeper"; BackColor = Bg; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; KeyPreview = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
    y = 16; Text_("ClipKeeper", 24, y, 120, Color.White, 13f, true);
    recOn = Add(Flat(""), 150, y, 175, 30); recOff = Add(Flat(""), 331, y, 175, 30); recOn.Font = recOff.Font = new Font("Segoe UI", 10f, FontStyle.Bold); recOn.Click += (s, e) => { Record(true); LightRecord(); }; recOff.Click += (s, e) => { Record(false); LightRecord(); };
    status = Text_("", 150, y + 32, 880, Dim, 9f); status.Height = S(22); LightRecord(); left = 530;
    var lastClip = Add(Flat("Open last clip"), 186, y, 130, 30); lastClip.Click += (s, e) => { Shut(); Saver.OpenLast(); };
    var clip = Add(Flat("Save clip now"), 328, y, 130, 30); clip.Click += (s, e) => Saver.Save(Cfg.Seconds);
    var close = Add(Flat("\u2715"), 470, y, 36, 30); close.Click += (s, e) => Shut(); y += 50; int top = y; left = 0;

    Head("Screens"); screensY = y; FillScreens(); y += rows * 40; below = new List<Control>();

    Head("Video"); int[] fs = { 30, 60 };
    string[] encs = { "h264", "hevc", "av1", "x264" };
    var eb = Choice("Encoder", new[] { "H.264", "HEVC", "AV1", "Software" }, () => Array.IndexOf(encs, Cfg.Encoder), i => {
      cant = Encoders.Has(encs[i]) ? null : i == 2 ? "This PC can't encode AV1. It needs an RTX 40 series or newer." : "This PC can't encode that. It needs an NVIDIA card.";
      if (cant == null) Cfg.Encoder = encs[i];
    });
    repaint += () => { for (int i = 0; i < encs.Length; i++) eb[i].ForeColor = Encoders.Has(encs[i]) ? Color.White : Color.FromArgb(105, 108, 115); }; repaint();
    Choice("Frame rate", new[] { "30 fps", "60 fps" }, () => Array.IndexOf(fs, Cfg.Fps), i => Cfg.Fps = fs[i]);
    quality = Slide("Quality", 25, 300, 5, Cfg.Quality, out qualityText, false); quality.Mark = 100; quality.Moved += () => { Cfg.Quality = quality.Value; Changed(); };
    y -= 8; videoHint = Text_("", 150, y, 356, Dim, 8.5f); y += 30;

    Head("App");
    int[] dots = { 1, 0, 2 };
    Choice("On screen", new[] { "Dot + messages", "Messages only", "Problems only" }, () => Array.IndexOf(dots, Cfg.Dot), i => Cfg.Dot = dots[i]);
    startup = Startup.On;
    Action<bool, bool> starts = (signIn, revive) => {
      try { Startup.Choose(signIn, revive); } catch (Exception ex) { Log.Say("startup: " + ex.Message); MessageBox.Show(this, "Couldn't change it: " + ex.Message, "ClipKeeper"); }
      startup = Startup.On; repaint();
    };
    Choice("Start with PC", new[] { "On", "Off" }, () => startup && Cfg.AtSignIn == 1 ? 0 : 1, i => starts(i == 0, startup && Cfg.Revive == 1));
    Choice("After a crash", new[] { "Start again", "Stay closed" }, () => startup && Cfg.Revive == 1 ? 0 : 1, i => starts(startup && Cfg.AtSignIn == 1, i == 0));
    leftEnd = y + 14; y = top; left = 530;

    Head("Clip");
    Label none; length = Slide("Length", 0, Lengths.Length - 1, 1, Nearest(Cfg.Seconds), out none, false); none.Dispose(); y -= 38;
    lengthBox = Add(new TextBox { BorderStyle = BorderStyle.FixedSingle, BackColor = Panel_, ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f), TextAlign = HorizontalAlignment.Center }, 444, y, 62, 28); y += 40;
    length.Moved += () => { Cfg.Seconds = Lengths[length.Value]; Changed(); };
    lengthBox.Leave += (s, e) => TypeLength(); lengthBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; TypeLength(); lengthBox.SelectAll(); } };
    Text_("Save key", 24, y, 120, Dim); save = Add(Flat(""), 150, y, 175, 30); save.Click += (s, e) => Wait(save); y += 34;
    y += 6; Text_("Save to", 24, y, 120, Dim); dir = Add(Flat(""), 150, y, 260, 30); dir.TextAlign = ContentAlignment.MiddleLeft; dir.AutoEllipsis = true;
    dir.Click += (s, e) => PickFolder(); var open = Add(Flat("Open"), 416, y, 90, 30); open.Click += (s, e) => { Directory.CreateDirectory(Cfg.Clips); Process.Start("explorer.exe", "\"" + Cfg.Clips + "\""); }; y += 34;
    y += 6; Choice("Keep buffer in", new[] { "Disk", "Memory (RAM)" }, () => Cfg.Ram, i => Cfg.Ram = i); y -= 6;
    y += 6; Text_("Buffer folder", 24, y, 120, Dim); buf = Add(Flat(""), 150, y, 260, 30); buf.TextAlign = ContentAlignment.MiddleLeft; buf.AutoEllipsis = true;
    buf.Click += (s, e) => {
      var m = new ContextMenuStrip(); m.Items.Add(new ToolStripMenuItem("Inside the clips folder", null, (p, q) => { Cfg.BufferDir = ""; Changed(); }) { Checked = Cfg.BufferDir == "" });
      m.Items.Add(new ToolStripMenuItem("Choose a folder...", null, (p, q) => PickBuffer()) { Checked = Cfg.BufferDir != "" }); m.Show(buf, 0, buf.Height);
    };
    var openBuf = Add(Flat("Open"), 416, y, 90, 30); openBuf.Click += (s, e) => { try { Directory.CreateDirectory(Cfg.Buffer); } catch { } Process.Start("explorer.exe", "\"" + Cfg.Buffer + "\""); }; y += 34;
    clipHint = Text_("", 150, y, 356, Dim, 8.5f); y += 30;

    Head("Sound");
    pc = Slide("PC sound", 0, 200, 5, Cfg.PcVolume, out pcText, true); pc.Mark = 100; pc.Moved += () => { Cfg.PcVolume = pc.Value; Changed(); };
    mic = Slide("Microphone", 0, 400, 5, Cfg.MicVolume, out micText, true); mic.Mark = 100; mic.Moved += () => { Cfg.MicVolume = mic.Value; Changed(); };
    mics = Sound.Devices(true); outs = Sound.Devices(false);
    pcDev = Device("Sound device", false, () => Cfg.PcDevice, v => Cfg.PcDevice = v);
    dev = Device("Mic device", true, () => Cfg.MicDevice, v => Cfg.MicDevice = v);
    string[] modes = { "ptt", "on", "off" };
    Choice("Record mic", new[] { "While held", "Always", "Never" }, () => Array.IndexOf(modes, Cfg.Mic), i => Cfg.Mic = modes[i]);
    pttRow = Text_("Hold key", 24, y, 120, Dim); ptt = Add(Flat(""), 150, y, 175, 30); ptt.Click += (s, e) => Wait(ptt); y += 46;

    rightEnd = y; below = null; left = 0; int end = Math.Max(leftEnd, rightEnd); ClientSize = new Size(S(1060), S(end + Foot));
    update = Add(Flat(""), 24, end, 340, 30); update.TextAlign = ContentAlignment.MiddleLeft; update.Anchor = AnchorStyles.Left | AnchorStyles.Bottom; update.Click += (s, e) => Updater.Click(this); ShowUpdate();
    var note = Text_("\u2715 only closes this window. Exit stops ClipKeeper.", 530, end + 1, 350, Dim, 8.5f, false, ContentAlignment.MiddleRight); note.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
    var exit = Add(Flat("Exit ClipKeeper"), 892, end, 144, 30); exit.Anchor = AnchorStyles.Left | AnchorStyles.Bottom; exit.Click += (s, e) => Exit(); Show_();
    tick.Tick += (s, e) => Tick(); tick.Start(); Disposed += (s, e) => tick.Dispose();
    Native.HideFromCapture(Handle);
    try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
  }
  [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);

  void LightRecord() {
    bool on = Cfg.Record == 1; if (recOn.Text != "" && (recOn.BackColor == Green) == on) return;
    recOn.Text = on ? "Recording is on" : "Turn recording on"; recOff.Text = on ? "Turn recording off" : "Recording is off";
    recOn.BackColor = on ? Green : Panel_; recOn.FlatAppearance.MouseOverBackColor = on ? Green : Line; recOff.BackColor = on ? Panel_ : Grey; recOff.FlatAppearance.MouseOverBackColor = on ? Line : Grey;
  }
  static readonly Color Green = Color.FromArgb(34, 134, 78), Grey = Color.FromArgb(104, 108, 117);
  // What is going on, in one line.
  string State() {
    if (Saver.Waiting > 0) return "Saving clip " + Math.Max(0, Saver.Percent) + "%";
    string held = Saver.Held == 0 ? "" : (Saver.Held == 1 ? " 1 clip is" : " " + Saver.Held + " clips are") + " waiting for space on " + Space.Name(Cfg.Clips) + ".";
    if (Cfg.Record == 0) return "Nothing is being recorded, and the microphone is off." + held;
    if (Space.Full) return Space.Trouble + "." + held;
    if (!rec.Recording) return (Away.Now ? "Waiting for the screen." : "Starting...") + held;
    return "\u25CF " + (rec.Trouble != null ? rec.Trouble + "." : "Alt + " + KeyName(Cfg.SaveKey) + " saves the last " + Time(Cfg.Seconds) + ".") + held;
  }

  Button Device(string label, bool isMic, Func<string> now, Action<string> set) {
    Text_(label, 24, y, 120, Dim); var b = Add(Flat(""), 150, y, 356, 30); b.TextAlign = ContentAlignment.MiddleLeft; b.AutoEllipsis = true; y += 40;
    b.Click += (s, e) => {
      var l = Sound.Devices(isMic); if (isMic) mics = l; else outs = l;
      var m = new ContextMenuStrip(); m.Items.Add(new ToolStripMenuItem("Windows default", null, (p, q) => { set(""); Changed(); }) { Checked = now() == "" });
      foreach (var x in l) { var d = x; m.Items.Add(new ToolStripMenuItem(d.Value, null, (p, q) => { set(d.Key); Changed(); }) { Checked = now() == d.Key }); }
      m.Show(b, 0, b.Height);
    };
    return b;
  }
  static string DeviceName(string id, List<KeyValuePair<string, string>> l) {
    int i = l.FindIndex(d => d.Key == id); return id == "" ? "Windows default" : i >= 0 ? l[i].Value : "Unplugged, using Windows default";
  }
  IntPtr before;
  public void Toggle() { if (Visible) Shut(); else Open(); }
  public void Open() {
    if (!Visible) {
      before = Native.GetForegroundWindow(); mics = Sound.Devices(true); outs = Sound.Devices(false); quality.Value = Cfg.Quality; length.Value = Nearest(Cfg.Seconds); pc.Value = Cfg.PcVolume; mic.Value = Cfg.MicVolume; repaint(); Show_();
      ThreadPool.QueueUserWorkItem(_ => { bool on = Startup.On; try { BeginInvoke(new Action(() => { if (on != startup) { startup = on; repaint(); } })); } catch { } });   // asking Windows takes a moment
      ThreadPool.QueueUserWorkItem(_ => { long n = Saver.ClipsSize(); try { BeginInvoke(new Action(() => { clipsSize = n; Show_(); })); } catch { } });
      var b = Screen.PrimaryScreen.WorkingArea; Location = new Point(b.Left + (b.Width - Width) / 2, b.Top + (b.Height - Height) / 2);
    }
    Show(); Activate(); Native.SetForegroundWindow(Handle);
    if (Native.GetForegroundWindow() != Handle) Native.SwitchToThisWindow(Handle, true);   // Windows may refuse the first way when no hotkey message came
    if (Native.GetForegroundWindow() != Handle) Log.Say("the overlay is open but did not get focus; clicking it will");
  }
  void Shut() { waiting = null; TypeLength(); if (applyAt != 0) Apply(); Hide(); if (before != IntPtr.Zero) Native.SetForegroundWindow(before); }   // back to the game
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape && waiting == null) Shut(); base.OnKeyDown(e); }
  // Asks for a folder and checks it can be written to; null if cancelled or not usable.
  string Ask(string question, string now) {
    using (var f = new FolderBrowserDialog { Description = question, SelectedPath = now }) {
      if (f.ShowDialog(this) != DialogResult.OK) return null;
      try { string t = Path.Combine(f.SelectedPath, ".clipkeeper-test"); File.WriteAllText(t, ""); File.Delete(t); }
      catch (Exception ex) { MessageBox.Show(this, "Can't save there: " + ex.Message, "ClipKeeper"); return null; }
      return f.SelectedPath;
    }
  }
  void PickFolder() { string d = Ask("Where should clips be saved?", Cfg.Clips); if (d != null) { Cfg.Clips = d; Changed(); } }
  void PickBuffer() {   // always a folder of our own, since old files in it get deleted
    string d = Ask("Where should the last few minutes be kept? A \"ClipKeeper buffer\" folder is made there.", Cfg.BufferDir != "" ? Cfg.BufferDir : Cfg.Clips); if (d == null) return;
    Cfg.BufferDir = string.Equals(Path.GetFileName(d), "ClipKeeper buffer", StringComparison.OrdinalIgnoreCase) ? d : Path.Combine(d, "ClipKeeper buffer"); Changed();
  }
  void Wait(Button b) { waiting = b; armed = false; b.Text = "Press a key..."; ActiveControl = null; }
  protected override bool ProcessCmdKey(ref Message m, Keys k) { return waiting != null || base.ProcessCmdKey(ref m, k); }

  void Changed() { applyAt = Clock.Now100() + 7000000; Show_(); }   // wait for the slider to settle before restarting ffmpeg
  protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Shut(); } base.OnFormClosing(e); }
  string applied = Cfg.Setup;
  void Apply() { applyAt = 0; Cfg.Save(); if (Cfg.Setup != applied) { applied = Cfg.Setup; if (rec != null) rec.Reload = true; } }

  void Show_() {
    FillScreens();
    qualityText.Text = Cfg.Quality + "%"; pcText.Text = Cfg.PcVolume + "%"; micText.Text = Cfg.MicVolume + "%";
    var on = Screens.Recorded(); string rates = on.Length > 3 ? on.Sum(m => Cfg.Rate(m.Video)) + " Mbps in total. " : (on.Length == 1 ? "" : string.Join(", ", on.Select(m => m.Title + " " + Cfg.Rate(m.Video)).Take(on.Length - 1).ToArray()) + ", " + on.Last().Title + " ") + (on.Length > 0 ? Cfg.Rate(on.Last().Video) + " Mbps. " : "");
    videoHint.Text = cant != null ? cant : !Encoders.Has(Cfg.Encoder) ? "This PC doesn't have that encoder. Pick another." : Cfg.Encoder == "h264" && on.Any(m => m.Shrunk) ? on.First(m => m.Shrunk).Title + " gets shrunk: H.264 stops at 4096 wide. HEVC doesn't." : rates + (Cfg.Encoder == "x264" ? "Uses the processor; may slow games." : "Encodes on the NVIDIA card.");
    double gb = Cfg.Size / 1e9; string c = Space.Size(Space.Free(Cfg.Clips)), f = Space.Size(Space.Free(Cfg.Buffer)), all = clipsSize < 0 ? "" : " All clips: " + Space.Size(clipsSize) + ".";
    if (!lengthBox.Focused) lengthBox.Text = Time(Cfg.Seconds);
    clipHint.Text = Cfg.RamOn ? "Uses about " + gb.ToString("0.0") + " GB of " + Math.Round(Memory.Total / 1073741824.0) + " GB memory." + all + " Free: " + c + "."
      : Cfg.Ram == 1 ? "Too big for memory (" + gb.ToString("0") + " GB, limit " + (Memory.Limit / 1e9).ToString("0") + " GB), so it's on disk."
      : "A clip: " + gb.ToString("0.0") + " GB." + all + " Free: " + (Space.Same(Cfg.Clips, Cfg.Buffer) ? c : c + ", buffer " + f) + ".";
    buf.Text = Cfg.BufferDir == "" ? "Inside the clips folder" : Cfg.BufferDir;
    dir.Text = Cfg.Clips;
    if (waiting != save) save.Text = "Alt + " + KeyName(Cfg.SaveKey); if (waiting != ptt) ptt.Text = KeyName(Cfg.PttKey);
    dev.Text = DeviceName(Cfg.MicDevice, mics); pcDev.Text = DeviceName(Cfg.PcDevice, outs);
    mic.Enabled = dev.Enabled = Cfg.Mic != "off"; pttRow.Visible = ptt.Visible = Cfg.Mic == "ptt";
  }
  static float Fall(float now, Sound s, int percent) { float p = Math.Min(1, s.Peak * percent / 100f); s.Peak = 0; return Math.Max(p, now * 0.8f); }
  void Tick() {
    if (waiting != null) {   // reads keys directly, so mouse side buttons work too
      int hit = 0; for (int k = 2; k < 255 && hit == 0; k++) if ((k < 0xA0 || k > 0xA5) && !(waiting == save && k == 0x12) && Native.Down(k)) hit = k;
      if (!armed) armed = hit == 0;
      else if (hit != 0) { var b = waiting; waiting = null; if (hit != 0x1B) { if (b == save) Cfg.SaveKey = hit; else Cfg.PttKey = hit; } Changed(); }
    }
    if (applyAt != 0 && Clock.Now100() > applyAt) Apply();
    if (!Visible || rec == null) return;
    ShowUpdate();
    pcLevel = Fall(pcLevel, rec.speakers, Cfg.PcVolume); pc.Level = pcLevel; pc.Invalidate();
    micLevel = Cfg.Mic == "off" ? 0 : Fall(micLevel, rec.mic, Cfg.MicVolume); mic.Level = micLevel; mic.Invalidate();
    LightRecord();
    if (++slow % 10 == 0) { string t = State(); if (status.Text != t) status.Text = t; }
    status.ForeColor = Cfg.Record == 1 && (Space.Full || Saver.Held > 0 || (rec.Recording && rec.Trouble != null)) ? Color.Orange : rec.Recording ? Color.FromArgb(70, 200, 120) : Dim;
    if (applyAt == 0 && Cfg.Setup != applied) { applied = Cfg.Setup; quality.Value = Cfg.Quality; length.Value = Nearest(Cfg.Seconds); repaint(); Show_(); }   // settings.txt was edited
  }
}

static class Program {
  static Icon Dot(Color c) { using (var b = new Bitmap(32, 32)) { using (var g = Graphics.FromImage(b)) { g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.FillEllipse(Brushes.White, 2, 2, 28, 28); using (var br = new SolidBrush(c)) g.FillEllipse(br, 5, 5, 22, 22); } return Icon.FromHandle(b.GetHicon()); } }

  [STAThread] static void Main(string[] a) {
    Log.File = Path.Combine(Cfg.Dir, "clipkeeper.log");
    if (a.Length == 2 && a[0] == "--shot") {   // draws the settings window into a picture, for testing
      Native.SetProcessDPIAware(); Cfg.Load(); Encoders.Try(); var f = new SettingsForm(null) { StartPosition = FormStartPosition.Manual, Location = new Point(-9000, -9000) }; f.Show(); Application.DoEvents();
      using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(a[1]); }
      Cfg.Dot = 1; Saver.Percent = 42; var o = new Pill(); foreach (int n in new[] { 0, 2 }) { Saver.Waiting = n; o.Status(true, false, null); using (var b = new Bitmap(o.Width, o.Height)) { o.DrawToBitmap(b, new Rectangle(0, 0, o.Width, o.Height)); b.Save(a[1] + ".pill" + n + ".png"); } } return;
    }
    if (a.Length == 2 && a[0] == "--startup") { try { Startup.Set(a[1] == "on"); } catch (Exception ex) { Log.Say("startup: " + ex.Message); Environment.Exit(1); } return; }   // used by install.ps1
    if (a.Length == 4 && a[0] == "--watch") { Updater.Watch(int.Parse(a[1]), a[2], a[3]); return; }      // finishing an update
    if (a.Length > 0 && (a[0].StartsWith("--setup") || a[0].StartsWith("--remove"))) { try { Environment.Exit(Setup.Run(a)); } catch (Exception ex) { Log.Say("setup: " + ex); Environment.Exit(1); } }
    bool auto = a.Contains("--auto"); string openAsk = Path.Combine(Cfg.Dir, "open.now");
    // Opened by hand: let the task start us if there is one, since that gives the rights to see the keys in games that run as administrator.
    if (!auto && !Setup.Running) {
      Session.Write("start"); string none;
      try { if (Startup.On && Startup.Schtasks("/run /tn ClipKeeper ", false, out none) == 0) for (int i = 0; i < 50; i++) { if (Setup.Running) { File.WriteAllText(openAsk, ""); return; } Thread.Sleep(100); } } catch (Exception ex) { Log.Say("starting through the task: " + ex.Message); }
    }
    bool first; var mutex = Setup.Claim(out first); if (!first) { if (!auto) File.WriteAllText(openAsk, ""); return; }   // already running: show its settings
    Native.SetProcessDPIAware();
    AppDomain.CurrentDomain.UnhandledException += (s, e) => { Log.Say("CRASH: " + e.ExceptionObject); Environment.Exit(1); };   // the scheduled task starts us again
    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
    if (Cfg.Ffmpeg == null) { Log.Say("ffmpeg.exe not found"); if (!auto) MessageBox.Show("ClipKeeper needs ffmpeg 8.1 or newer. ClipKeeper-Setup.exe has it built in. Get it from github.com/nicholasmayerrupert/ClipKeeper", "ClipKeeper"); return; }
    Cfg.Load(); if (auto && !Session.MayStart()) return; Session.Write("running"); if (!auto) File.WriteAllText(openAsk, "");
    Log.Say("ClipKeeper " + Updater.Version + " started"); Setup.Asked(); Setup.ShowVersion();
    var rec = new Recorder();
    new Thread(() => {
      Encoders.Try(); if (Cfg.Fresh && !Encoders.Has(Cfg.Encoder)) { Log.Say("no NVIDIA encoder, using the processor"); Cfg.Encoder = "x264"; Cfg.Save(); rec.Reload = true; }
    }) { IsBackground = true }.Start();
    Action<int> overlayKey = null; int overlayVk = Cfg.OverlayKey;
    var keys = new Thread(() => {
      bool was = false, wasOverlay = true; int n = 0; string ask = Path.Combine(Cfg.Dir, "save.now");
      while (true) {
        try {
          bool now = Native.Down(0x12) && Native.Down(Cfg.SaveKey);
          if (now && !was) Saver.Save(Cfg.Seconds);
          was = now;
          bool o = Native.Down(overlayVk); if (o && !wasOverlay && Native.Down(0x12) && overlayKey != null) overlayKey(Environment.TickCount);
          wasOverlay = o;
          if (Native.Down(Cfg.PttKey)) rec.Ptt();
          if (++n % 60 == 0 && File.Exists(ask)) { double s; double.TryParse(File.ReadAllText(ask), out s); File.Delete(ask); Saver.Save(s > 0 ? s : Cfg.Seconds); }
          if (n % 60 == 0 && Cfg.EditedOutside()) { string was2 = Cfg.Setup; Thread.Sleep(100); Cfg.Load(); if (Cfg.Setup != was2) rec.Reload = true; Log.Say("settings file reloaded"); }
        } catch (Exception ex) { Log.Say("keys: " + ex.Message); Thread.Sleep(1000); }
        Thread.Sleep(15);
      }
    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
    keys.Start();

    Icon green = Dot(Color.LimeGreen), yellow = Dot(Color.Orange), grey = Dot(Color.Gray);
    var menu = new ContextMenuStrip(); var tray = new NotifyIcon { Icon = yellow, Text = "ClipKeeper", Visible = true, ContextMenuStrip = menu };
    var win = new SettingsForm(rec); var pill = new Pill(); Action open = win.Open;
    menu.Items.Add("Settings (Alt+" + SettingsForm.KeyName(Cfg.OverlayKey) + ")", null, (s, e) => open()); tray.DoubleClick += (s, e) => open();
    var saveItem = menu.Items.Add("", null, (s, e) => Saver.Save(Cfg.Seconds));
    menu.Opening += (s, e) => saveItem.Text = "Save the last " + SettingsForm.Time(Cfg.Seconds) + " (Alt+" + SettingsForm.KeyName(Cfg.SaveKey) + ")";
    menu.Items.Add("Open last clip", null, (s, e) => Saver.OpenLast());
    menu.Items.Add("Open clips folder", null, (s, e) => Process.Start("explorer.exe", "\"" + Cfg.Clips + "\""));
    menu.Items.Add(new ToolStripSeparator());
    Action<bool> record = on => {
      if (on == (Cfg.Record == 1)) return; Cfg.Record = on ? 1 : 0; Cfg.Save(); Log.Say("recording turned " + (on ? "on" : "off")); pill.Say(on ? "Recording is on" : "Recording is off", false);
    };
    win.Record = record; var recItem = menu.Items.Add("", null, (s, e) => record(Cfg.Record == 0)); menu.Opening += (s, e) => recItem.Text = Cfg.Record == 1 ? "Turn recording off" : "Turn recording on";
    menu.Items.Add("Open log", null, (s, e) => Process.Start("notepad.exe", "\"" + Log.File + "\""));
    var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    Saver.Tell = (s, bad) => ui.Post(_ => pill.Say(s, bad), null);
    bool asking = false;
    Action exit = () => {
      if (asking || Saver.Closing) return; asking = true; bool yes;
      using (var top = new Form { TopMost = true, ShowInTaskbar = false }) yes = MessageBox.Show(win.Visible ? (IWin32Window)win : top, "Stop recording and close ClipKeeper?\n\nIt stays closed until you open it from the Start menu" + (Cfg.AtSignIn == 1 && Startup.On ? " or sign in to Windows again." : ".") + (Saver.Waiting > 0 ? "\n\nThe clip being saved is finished first." : "") + (Cfg.RamOn ? "\n\nThe buffer is in memory, so footage you haven't saved is lost." : ""), "Exit ClipKeeper", MessageBoxButtons.OKCancel) == DialogResult.OK;
      asking = false; if (!yes) return;
      Saver.Closing = true; win.Hide(); Log.Say("exit"); if (Saver.Waiting > 0) pill.Say("Closing when the clip is saved", false);
      new Thread(() => { while (Saver.Waiting > 0) Thread.Sleep(100); Session.Write("exited"); Updater.Leaving(); Updater.Quit(); }).Start();
    };
    win.Exit = exit; menu.Items.Add(new ToolStripSeparator()); menu.Items.Add("Exit ClipKeeper", null, (s, e) => exit());
    if (Cfg.Record == 0) pill.Say("Recording is off. Alt+" + SettingsForm.KeyName(Cfg.OverlayKey) + " to turn it on", true);
    var hb = new Heartbeat { Hotkey = win.Toggle }; hb.Listen(overlayVk); var beats = new List<Heartbeat> { hb }; overlayKey = at => ui.Post(_ => hb.Press(true, at), null); var t = new System.Windows.Forms.Timer { Interval = 250 };
    string told = null; var toldAt = new Dictionary<string, long>();
    t.Tick += (s, e) => {
      if (Setup.Asked()) { Log.Say("asked to leave by setup"); new Thread(() => { for (int i = 0; i < 100 && Saver.Waiting > 0; i++) Thread.Sleep(100); Updater.Quit(); }).Start(); }
      if (File.Exists(openAsk)) { try { File.Delete(openAsk); } catch { } open(); }
      var cams = rec.Cams; while (beats.Count < cams.Length) beats.Add(new Heartbeat());
      for (int i = 0; i < beats.Count; i++) { bool on = i < cams.Length && !rec.Paused; beats[i].Beat(on && (cams[i].Stalled || !Screens.Fullscreen(cams[i].Mon.Box)), on ? cams[i].Mon.Box : Rectangle.Empty); }
      // Each problem is told once, and the same one not again for five minutes in case it comes and goes.
      string trouble = rec.Trouble; long at, now = Clock.Now100();
      if (trouble != told && !pill.Busy) { told = trouble; if (trouble != null && !(toldAt.TryGetValue(trouble, out at) && now - at < 3000000000)) { toldAt[trouble] = now; Log.Say("warning: " + trouble); pill.Say(trouble, true, trouble != Space.Trouble); } }
      string notice = Space.Notice; if (notice != null && !pill.Busy) { Space.Notice = null; pill.Say(notice, true); }
      var ic = rec.Paused ? grey : rec.Recording && trouble == null ? green : yellow;
      string tip = "ClipKeeper: " + (rec.Paused ? "recording is off" : Space.Full ? "disk full, not recording" : !rec.Recording ? "restarting" : trouble ?? "recording, Alt+" + SettingsForm.KeyName(Cfg.SaveKey) + " saves"); if (tip.Length > 63) tip = tip.Substring(0, 60) + "...";      // Windows allows no more
      if (tray.Icon != ic) tray.Icon = ic; if (tray.Text != tip) tray.Text = tip;
      Updater.Working(rec.Recording);
      var down = rec.Down; pill.Status(rec.Recording, rec.Paused, !rec.Paused && Space.Full ? Space.Trouble : down == null ? null : cams.Length > 1 ? "Not recording the " + down.Mon.Label + " screen, trying again" : "Not recording, trying again");
    };
    Updater.Recording = () => rec.Recording;
    Updater.Quit = () => {      // finish the pieces being written, then leave
      rec.Leaving = true; for (int i = 0; i < 50 && rec.Cams.Any(c => c.Recording); i++) Thread.Sleep(100);
      ui.Send(_ => tray.Visible = false, null); Environment.Exit(0);
    };
    Updater.Start(); Saver.Resume(); t.Start(); Application.Run(); GC.KeepAlive(mutex);
  }
}
