// ClipKeeper: an always-on replay buffer. ffmpeg records the main screen and sound into
// 2-second pieces; this app keeps ffmpeg alive (forever), deletes old pieces, and joins the
// last 20 minutes into an mp4 on Alt+F10. It never opens, hooks or injects into a game.
// install.ps1 builds it with the C# compiler that ships with Windows (C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class Native {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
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
  static IntPtr job;
  // Children die with us, so a crashed app never leaves a stray ffmpeg recording.
  public static void Tie(Process p) {
    if (job == IntPtr.Zero) {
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
  public static string Clips = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "ClipKeeper"), Mic = "ptt", MicDevice = "", PcDevice = "", Buffer = "";
  public static int Minutes = 20, Mbps = 40, Fps = 60, Width = 2560, Height = 1440, PttKey = 0xC0, SaveKey = 0x79, OverlayKey = 0x5A, Dot = 1, PcVolume = 100, MicVolume = 100;
  static string F { get { return Path.Combine(Dir, "settings.txt"); } }
  static DateTime seen;
  public static string Ffmpeg { get { return Path.Combine(Dir, "ffmpeg.exe"); } }
  // Pieces can only be joined with others recorded in the same format, so it goes in their names.
  public static string Format { get { return Width + "x" + Height + "x" + Fps + "x" + Mbps; } }
  static int In(int v, int lo, int hi) { return Math.Max(lo, Math.Min(hi, v)); }
  public static void Load() {
    if (File.Exists(F)) foreach (var l in File.ReadAllLines(F)) {
      int i = l.IndexOf('='); if (i < 1 || l.StartsWith("#")) continue;
      string k = l.Substring(0, i).Trim(), v = l.Substring(i + 1).Trim(); int n;
      if (k == "clips" && v != "") Clips = v; else if (k == "buffer") Buffer = v; else if (k == "mic" && (v == "ptt" || v == "on" || v == "off")) Mic = v; else if (k == "micdevice") MicDevice = v; else if (k == "pcdevice") PcDevice = v;
      else if (int.TryParse(v, out n)) {
        if (k == "minutes") Minutes = In(n, 1, 120); else if (k == "mbps") Mbps = In(n, 2, 200); else if (k == "fps") Fps = n <= 30 ? 30 : 60;
        else if (k == "width") Width = In(n, 320, 7680) & ~1; else if (k == "height") Height = In(n, 240, 4320) & ~1;
        else if (k == "pttkey") PttKey = In(n, 1, 254); else if (k == "savekey") SaveKey = In(n, 1, 254); else if (k == "dot") Dot = n == 0 ? 0 : 1; else if (k == "overlaykey") OverlayKey = In(n, 1, 254);
        else if (k == "pcvolume") PcVolume = In(n, 0, 400); else if (k == "micvolume") MicVolume = In(n, 0, 400); }
    }
    // The rolling buffer stays where it started, so changing the clips folder never loses footage.
    if (Buffer == "") Buffer = Path.Combine(Clips, "buffer");
    Save();
  }
  public static void Save() {
    try {
      File.WriteAllText(F, string.Format("# ClipKeeper settings; edits apply within a second or two. mic = ptt, on or off. Volumes are percent.\r\n" +
        "# Keys are Windows key codes (121 = F10, 192 = `); saving is Alt + savekey. The overlay is Alt + overlaykey (read at start). micdevice and pcdevice are empty for the Windows default.\r\n" +
        "clips={0}\r\nbuffer={12}\r\nminutes={1}\r\nmbps={2}\r\nfps={3}\r\nwidth={4}\r\nheight={5}\r\nmic={6}\r\nmicdevice={7}\r\npcvolume={8}\r\nmicvolume={9}\r\npttkey={10}\r\nsavekey={11}\r\noverlaykey={13}\r\ndot={14}\r\npcdevice={15}\r\n",
        Clips, Minutes, Mbps, Fps, Width, Height, Mic, MicDevice, PcVolume, MicVolume, PttKey, SaveKey, Buffer, OverlayKey, Dot, PcDevice));
      seen = File.GetLastWriteTimeUtc(F);
    } catch (Exception ex) { Log.Say("settings not saved: " + ex.Message); }
  }
  public static bool EditedOutside() { return File.Exists(F) && File.GetLastWriteTimeUtc(F) != seen; }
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
  public void Clear() { lock (ring) Array.Clear(ring, 0, ring.Length); }
  public void MixInto(int[] mix, long pos, int n, int percent) {
    lock (ring) for (int i = 0; i < n; i++) {
      int r = (int)((pos + i) % N) * 2;
      mix[i * 2] += ring[r] * percent / 100; mix[i * 2 + 1] += ring[r + 1] * percent / 100; ring[r] = ring[r + 1] = 0;
    }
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
  void Loop() {
    string lastErr = null;
    while (true) {
      if (mic && Cfg.Mic == "off") { Peak = 0; Thread.Sleep(300); continue; }   // off means the mic isn't even opened
      try { Session(() => lastErr = null); }
      catch (Exception ex) { if (ex.Message != lastErr) { lastErr = ex.Message; Log.Say(name + ": " + lastErr + "; retrying"); } }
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
    var cc = (IAudioCaptureClient)o;
    Chk(ac.Start(), "Start");
    Log.Say(name + ": recording from " + id); ok();
    try {
      long next = -1; double drift = 0; long check = Clock.Now100(); short[] tmp = new short[0];
      while (true) {
        Thread.Sleep(8);
        if (mic && Cfg.Mic == "off") { Log.Say("microphone: off"); return; }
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
        }
      }
    } finally { try { ac.Stop(); } catch { } Marshal.ReleaseComObject(cc); Marshal.ReleaseComObject(ac); Marshal.ReleaseComObject(dev); }
  }
}

class Recorder {
  public readonly Sound speakers, mic;
  public volatile bool Paused, Recording, Stalled, Reload;
  public long DownSince = Clock.Now100();
  long pttUntil;
  long frames, frameAt;
  public Recorder() {
    speakers = new Sound(false);
    mic = new Sound(true);
    mic.Open = () => Cfg.Mic == "on" || (Cfg.Mic == "ptt" && Clock.Now100() < Interlocked.Read(ref pttUntil));
    new Thread(Loop) { IsBackground = true }.Start();
    new Thread(Sweep) { IsBackground = true }.Start();
  }
  public void Ptt() { Interlocked.Exchange(ref pttUntil, Clock.Now100() + 2500000); }

  void Loop() {
    int quick = 0;
    while (true) {
      if (Paused) { Thread.Sleep(300); continue; }
      var sw = Stopwatch.StartNew(); string why;
      // After 3 quick failures in a row, alternate between ffmpeg's two ways of grabbing the screen.
      try { why = Run(quick >= 3 && quick % 2 == 1); } catch (Exception ex) { why = ex.Message; }
      Recording = false; DownSince = Clock.Now100();
      if (Paused) { Log.Say("paused"); continue; }
      if (why.StartsWith("settings changed")) { quick = 0; Log.Say("settings changed to " + Cfg.Format + "; restarting"); continue; }
      quick = sw.Elapsed.TotalSeconds < 20 ? quick + 1 : 0;
      if (quick < 10 || quick % 20 == 0) Log.Say("recording stopped: " + why + "; restarting" + (quick > 1 ? " (quick failure " + quick + ")" : ""));
      Thread.Sleep(quick == 0 ? 100 : Math.Min(quick, 10) * 500);
    }
  }

  static IntPtr Monitor() { return Native.MonitorFromPoint(new Native.POINT(), 1); }

  string Run(bool dda) {
    Directory.CreateDirectory(Cfg.Buffer);
    string run = DateTime.UtcNow.ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture);
    IntPtr mon = Monitor(); Reload = false; string format = Cfg.Format;
    int fps = Cfg.Fps, mbps = Cfg.Mbps, w = Cfg.Width, h = Cfg.Height;
    speakers.Clear(); mic.Clear();
    long ft; Native.GetSystemTimePreciseAsFileTime(out ft); long start = Clock.Now100();
    long unixUs = (ft - 116444736000000000L) / 10;
    // Put picture timestamps on the sound's timeline. The smallest delay seen in the first
    // frames is the true offset (the very first frame may have waited in a queue).
    string off = "(RTCTIME-" + unixUs + ")/1000000/TB-PTS";
    string grab = dda ? "ddagrab=output_idx=0:framerate=" + fps + ",hwdownload,format=bgra,scale=" + w + ":" + h
      : string.Format("gfxcapture=hmonitor={0}:capture_cursor=1:max_framerate={1}:width={2}:height={3}:resize_mode=scale_aspect:scale_mode=bicubic", (ulong)mon.ToInt64(), 144, w, h);   // grabbing faster than we record keeps motion even
    string args = "-hide_banner -nostdin -loglevel warning -progress pipe:1 -stats_period 0.5 -init_hw_device d3d11va " +
      "-thread_queue_size 1024 -f s16le -ar 48000 -ac 2 -i pipe:0 " +
      "-filter_complex \"" + grab + ",setpts='PTS+if(eq(N,0),st(0," + off + "),if(lt(N,120),st(0,min(ld(0)," + off + ")),ld(0)))',fps=" + fps + "[v]\" " +
      "-map [v] -map 0:a -c:v h264_nvenc -preset p4 -rc vbr -b:v " + mbps + "M -maxrate " + mbps * 3 / 2 + "M -bufsize " + mbps * 2 + "M " +
      "-g " + fps * 2 + " -forced-idr 1 -force_key_frames expr:gte(t,n_forced*2) " +
      // The encoder converts with the BT.601 matrix, so label it that way or colours shift.
      "-bsf:v h264_metadata=colour_primaries=1:transfer_characteristics=1:matrix_coefficients=6:video_full_range_flag=0 " +
      // fifo writes from its own thread with a few minutes of room in memory, so a disk kept
      // busy by saving a clip can't stall the recording.
      "-c:a aac -b:a 192k -max_interleave_delta 2000000 -f fifo -queue_size 20000 -fifo_format segment -format_opts segment_time=2:segment_format=mpegts \"" + Path.Combine(Cfg.Buffer, "r" + run + "-" + format + "_%06d.ts") + "\"";
    var tail = new Queue<string>();
    using (var p = new Process()) {
      p.StartInfo = new ProcessStartInfo(Cfg.Ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Cfg.Buffer };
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
          var os = p.StandardInput.BaseStream; long pos = Clock.Frame(start); const int C = 480;
          var mix = new int[C * 2]; var buf = new byte[C * 4]; double lim = 1;
          while (!stop) {
            long target = Clock.Frame(Clock.Now100()) - 9600;      // 0.2 s behind, so all sound has arrived
            if (target - pos > 48000 * 20) { stuck = "fell 20 s behind"; return; }   // also catches sleep/resume
            while (pos + C <= target && !stop) {
              Array.Clear(mix, 0, mix.Length); speakers.MixInto(mix, pos, C, Cfg.PcVolume); mic.MixInto(mix, pos, C, Cfg.MicVolume);
              // Limiter: turn loud moments down smoothly instead of letting boosted sound crackle.
              int top = 1; for (int i = 0; i < C * 2; i++) top = Math.Max(top, Math.Abs(mix[i]));
              double to = Math.Min(1, 32000.0 / top), from = Math.Min(lim, 1); to = to < from ? to : Math.Min(to, from + 0.02);
              if (from < 1 || to < 1) for (int i = 0; i < C * 2; i++) mix[i] = (int)(mix[i] * (from + (to - from) * Math.Min(1, i / 96.0)));
              lim = to;
              for (int i = 0; i < C * 2; i++) { int v = Math.Max(-32768, Math.Min(32767, mix[i])); buf[i * 2] = (byte)v; buf[i * 2 + 1] = (byte)(v >> 8); }
              os.Write(buf, 0, buf.Length); pos += C;
            }
            os.Flush(); Thread.Sleep(10);
          }
        } catch (Exception ex) { if (!stop) stuck = "sound feed: " + ex.Message; }
      }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
      writer.Start();
      string why = null; var age = Stopwatch.StartNew(); bool told = false;
      while (why == null) {
        if (p.WaitForExit(250)) { why = "ffmpeg exited (" + p.ExitCode + ")"; break; }
        double idle = (Clock.Now100() - Interlocked.Read(ref frameAt)) / 1e7;
        if (frames > 0 && !told) { told = Recording = true; Log.Say("recording" + (dda ? " (fallback capture)" : "") + ", started in " + age.ElapsedMilliseconds + " ms"); }
        Stalled = idle > 2;
        if (Paused) why = "paused";
        else if (Reload) why = "settings changed";
        else if (idle > (frames > 0 ? 10 : 15)) why = "no new frames for " + (int)idle + " s";
        else if (stuck != null) { if (!p.WaitForExit(500)) why = stuck; }
        else if (Monitor() != mon) why = "main screen changed";
        // ffmpeg timestamps wrap at 26 h: start fresh daily, at a quiet moment if there is one.
        else if (age.Elapsed.TotalHours > 24 || (age.Elapsed.TotalHours > 6 && !Screen_.Fullscreen())) why = "routine refresh";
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

  void Sweep() {
    while (true) {
      try {
        var cut = DateTime.UtcNow.AddMinutes(-Cfg.Minutes).AddSeconds(-45);
        if (Directory.Exists(Cfg.Buffer)) foreach (var f in new DirectoryInfo(Cfg.Buffer).GetFiles("r*.ts")) if (f.LastWriteTimeUtc < cut) try { f.Delete(); } catch { }
      } catch { }
      Thread.Sleep(5000);
    }
  }
}

static class Screen_ {
  // Is something covering the whole screen? Checks only the front window's size, not what it is.
  public static bool Fullscreen() {
    IntPtr h = Native.GetForegroundWindow(); if (h == IntPtr.Zero) return false;
    var c = new StringBuilder(64); Native.GetClassName(h, c, 64); string cls = c.ToString();
    if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;
    Native.RECT r; var b = Screen.PrimaryScreen.Bounds;
    if (!Native.GetWindowRect(h, out r) || r.L > b.Left || r.T > b.Top || r.R < b.Right || r.B < b.Bottom) return false;
    if (r.L < b.Left && r.T < b.Top) return false;     // a maximised window hangs over the edges
    return true;
  }
}

static class Saver {
  static readonly object joining = new object();
  static long last;
  public static Action<string, bool> Tell = (s, bad) => { };
  public static void Save(double seconds) {
    long now = Clock.Now100(); if (now - Interlocked.Exchange(ref last, now) < 10000000) return;
    Chime("Windows Notify System Generic.wav"); Work(() => Do(seconds));
  }
  static void Chime(string f) { try { new System.Media.SoundPlayer(Path.Combine(Environment.GetEnvironmentVariable("WINDIR"), "Media", f)).Play(); } catch { } }
  static FileInfo[] Pieces() { return new DirectoryInfo(Cfg.Buffer).GetFiles("r*.ts").OrderBy(f => f.Name, StringComparer.Ordinal).ToArray(); }

  public static int Percent = -1, Waiting;      // for the display: progress of the current save, and how many follow
  static long doneBytes, allBytes;

  static void Join(string hold, List<string> names, string dst) {
    var list = new StringBuilder("ffconcat version 1.0\n"); int runs = 0;
    foreach (var g in names.GroupBy(n => n.Split('_')[0])) { runs++; list.Append("file 'concat:" + string.Join("|", g.ToArray()) + "'\n"); }
    File.WriteAllText(Path.Combine(hold, "list.txt"), list.ToString());
    var sw = Stopwatch.StartNew(); var err = new StringBuilder(); long want = names.Sum(n => new FileInfo(Path.Combine(hold, n)).Length);
    var psi = new ProcessStartInfo(Cfg.Ffmpeg, "-hide_banner -nostdin -loglevel error -progress pipe:1 -stats_period 0.5 -y -protocol_whitelist file,concat -safe 0 -f concat -i list.txt -map 0:v -map 0:a -c copy -bsf:a aac_adtstoasc -f mp4 \"" + dst + ".part\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = hold };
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
    if (File.Exists(dst)) File.Delete(dst);      // left by an interrupted save of this same clip
    File.Move(dst + ".part", dst); doneBytes += want;
    Log.Say("saved " + dst + " (" + new FileInfo(dst).Length / 1000000 + " MB, " + names.Count + " pieces, " + runs + " run(s), joined in " + sw.ElapsedMilliseconds + " ms)" + (err.Length > 0 ? " notes: " + err.ToString().Split('\n')[0] : ""));
  }

  static void Do(double seconds) {
    DateTime at = DateTime.UtcNow, local = DateTime.Now;
    // Wait for the piece holding the key press to be finished (a newer one begins after it).
    for (int i = 0; i < 80; i++) { var l = Pieces().LastOrDefault(); if (l != null && l.CreationTimeUtc > at.AddSeconds(0.6)) break; Thread.Sleep(100); }
    var all = Pieces();
    if (all.Length > 0 && all[all.Length - 1].CreationTimeUtc > at.AddSeconds(0.6)) all = all.Take(all.Length - 1).ToArray();
    var pick = all.Where(f => { f.Refresh(); return f.LastWriteTimeUtc > at.AddSeconds(-seconds); }).ToArray();
    if (pick.Length == 0) throw new Exception("nothing recorded yet");
    string hold = Path.Combine(Cfg.Buffer, "save-" + local.ToString("yyyyMMdd-HHmmss")), making = Path.Combine(Cfg.Buffer, "new-" + local.ToString("yyyyMMdd-HHmmss"));
    Directory.CreateDirectory(making);
    // Hard links keep the pieces safe from the sweeper without copying anything.
    foreach (var f in pick) { string to = Path.Combine(making, f.Name); if (!Native.CreateHardLink(to, f.FullName, IntPtr.Zero)) f.CopyTo(to); }
    Directory.Move(making, hold);
    Finish(hold);
  }

  // Turns a folder of kept pieces into a clip. The folder is only deleted once everything is
  // saved, so a save cut short by a crash or shutdown is redone at the next start.
  static void Finish(string hold) {
    lock (joining) {
      var kept = new DirectoryInfo(hold).GetFiles("r*.ts").Where(f => f.Length > 0).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
      if (kept.Count == 0) { Directory.Delete(hold, true); throw new Exception("no footage to save"); }
      doneBytes = 0; allBytes = kept.Sum(f => f.Length); Percent = 0;
      try {
        // Usually one file. If the video settings changed inside this clip, one file per setting.
        var parts = new List<List<string>>(); string prev = null;
        foreach (var f in kept) { string run = f.Name.Split('_')[0], fm = run.Substring(run.IndexOf('-') + 1); if (parts.Count == 0 || fm != prev) parts.Add(new List<string>()); parts[parts.Count - 1].Add(f.Name); prev = fm; }
        DateTime when = DateTime.ParseExact(Path.GetFileName(hold).Substring(5), "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(Cfg.Clips); string stem = Path.Combine(Cfg.Clips, "Clip " + when.ToString("yyyy-MM-dd HH.mm.ss"));
        for (int i = 0; i < parts.Count; i++) Join(hold, parts[i], stem + (parts.Count > 1 ? " part " + (i + 1) : "") + ".mp4");
        Directory.Delete(hold, true);
      } finally { Percent = -1; }
    }
    long free = new DriveInfo(Path.GetPathRoot(Cfg.Clips)).AvailableFreeSpace / 1000000000;
    Chime("Windows Proximity Notification.wav");
    Tell("Clip saved (" + (allBytes / 1e9).ToString("0.0") + " GB)" + (free < 25 ? ". Only " + free + " GB left on this drive." : ""), free < 25);
  }

  static void Work(Action a) {
    Interlocked.Increment(ref Waiting);
    new Thread(() => {
      try { a(); } catch (Exception ex) { Log.Say("SAVE FAILED: " + ex); Chime("Windows Critical Stop.wav"); Tell("Clip save failed: " + ex.Message.Split('(')[0], true); }
      finally { Interlocked.Decrement(ref Waiting); }
    }).Start();
  }
  public static void Resume() {
    try {
      if (!Directory.Exists(Cfg.Buffer)) return;
      foreach (var d in Directory.GetDirectories(Cfg.Buffer, "save-*").OrderBy(x => x, StringComparer.Ordinal)) { string h = d; Log.Say("finishing an interrupted save: " + h); Work(() => Finish(h)); }
    } catch (Exception ex) { Log.Say("resume: " + ex.Message); }
  }
}

// ffmpeg only receives a frame when something on screen changes. On a still desktop this
// 1-pixel window blinks 4x a second so frames keep coming. Hidden while a game is fullscreen.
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
    bool ok = true; uint[] mods = { 1, 1 | 4, 1 | 2 };      // Alt, and Alt with Shift or Ctrl also held
    for (int i = 0; i < mods.Length; i++) ok &= Native.RegisterHotKey(Handle, i + 1, mods[i] | 0x4000, (uint)vk);
    Log.Say("Alt+" + SettingsForm.KeyName(vk) + (ok ? " opens the overlay" : " is taken by another program; use the tray dot"));
  }
  protected override void WndProc(ref Message m) { if (m.Msg == 0x312) Press(false, Native.GetMessageTime()); base.WndProc(ref m); }
  public void Beat(bool on) {
    if (!on) { if (Visible) Hide(); return; }
    var b = Screen.PrimaryScreen.Bounds;
    if (!Visible) { Show(); Native.SetLayeredWindowAttributes(Handle, 0, 255, 2); }
    Native.SetWindowPos(Handle, new IntPtr(-1), b.Right - 1, b.Bottom - 1, 1, 1, 0x10);
    flip = !flip; BackColor = flip ? Color.FromArgb(10, 10, 10) : Color.Black; Update();
  }
}

// The on-screen status in the top right corner: a small dot (green = recording) that opens into
// a message or save progress. Clicks pass through it and it never takes focus.
class Pill : Form {
  string text = "", shown; bool bad; Color dot; int percent = -1; long until;
  public Pill() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; BackColor = SettingsForm.Bg; Font = new Font("Segoe UI", 11f); DoubleBuffered = true; }
  protected override bool ShowWithoutActivation { get { return true; } }
  protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x8000000; return c; } }
  protected override void OnFormClosing(FormClosingEventArgs e) { e.Cancel = e.CloseReason == CloseReason.UserClosing; }   // only Windows shutting down may close it
  public void Say(string s, bool isBad) { text = s; bad = isBad; until = Clock.Now100() + (isBad ? 80000000 : 50000000); }
  public void Status(bool recording, bool paused, bool down) {
    long now = Clock.Now100(); string t = ""; int pc = -1; var c = paused ? Color.Gray : recording ? Color.FromArgb(70, 200, 120) : Color.Orange;
    if (now < until) { t = text; if (bad) c = Color.Orange; }
    else if (Saver.Waiting > 0) { pc = Math.Max(0, Saver.Percent); t = "Saving clip " + pc + "%" + (Saver.Waiting > 1 ? " (" + (Saver.Waiting - 1) + " more after this)" : ""); }
    else if (down) t = "Not recording, trying again";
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
  readonly Label status, videoHint, clipHint, mbpsText, pcText, micText; readonly Slider mbps, pc, mic; readonly Button dev, pcDev, ptt, save, dir;
  Control pttRow; Button waiting; bool armed; int y; long applyAt; float pcLevel, micLevel; int slow;
  List<KeyValuePair<string, string>> mics, outs;

  public static string KeyName(int vk) {
    if (vk == 0xC0) return "`"; if (vk == 2) return "Right click"; if (vk == 4) return "Middle click"; if (vk == 5) return "Mouse 4"; if (vk == 6) return "Mouse 5";
    if (vk == 0x10) return "Shift"; if (vk == 0x11) return "Ctrl"; if (vk == 0x12) return "Alt"; if (vk == 0x14) return "Caps Lock"; if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
    return ((Keys)vk).ToString();
  }
  T Add<T>(T c, int x, int yy, int w, int h) where T : Control { c.SetBounds(S(x), S(yy), S(w), S(h)); Controls.Add(c); return c; }
  Label Text_(string t, int x, int yy, int w, Color c, float size = 9.5f, bool bold = false, ContentAlignment al = ContentAlignment.MiddleLeft) {
    return Add(new Label { Text = t, ForeColor = c, TextAlign = al, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular) }, x, yy, w, 28);
  }
  void Head(string t) { y += 10; Text_(t, 24, y, 300, Color.White, 11.5f, true); y += 36; }
  Button Flat(string t) { var b = new Button { Text = t, FlatStyle = FlatStyle.Flat, BackColor = Panel_, ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f), Cursor = Cursors.Hand }; b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Line; return b; }
  // A row of choices, one lit up.
  void Choice(string label, string[] names, Func<int> now, Action<int> pick) {
    Text_(label, 24, y, 120, Dim); int w = (356 - (names.Length - 1) * 6) / names.Length; var bs = new List<Button>();
    Action paint = () => { int n = now(); for (int i = 0; i < bs.Count; i++) { bs[i].BackColor = i == n ? Accent : Panel_; bs[i].FlatAppearance.MouseOverBackColor = i == n ? Accent : Line; } };
    for (int i = 0; i < names.Length; i++) { int me = i; var b = Add(Flat(names[i]), 150 + i * (w + 6), y, w, 30); b.Click += (s, e) => { pick(me); paint(); Changed(); }; bs.Add(b); }
    paint(); repaint += paint; y += 40;
  }
  Action repaint = () => { };
  Slider Slide(string label, int min, int max, int step, int val, out Label text, bool level) {
    Text_(label, 24, y, 120, Dim); var s = Add(new Slider { BackColor = Bg, Min = min, Max = max, Step = step, Level = level ? 0 : -1 }, 144, y - (level ? 2 : 0), 296, level ? 38 : 28); s.Value = val;
    text = Text_("", 440, y, 70, Color.White, 9.5f, false, ContentAlignment.MiddleRight); y += level ? 46 : 38; return s;
  }

  public SettingsForm(Recorder r) {
    rec = r; Text = "ClipKeeper"; BackColor = Bg; FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; KeyPreview = true; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
    y = 16; Text_("ClipKeeper", 24, y, 120, Color.White, 13f, true); status = Text_("", 146, y + 1, 160, Dim);
    var clip = Add(Flat("Save clip now"), 330, y, 130, 30); clip.Click += (s, e) => Saver.Save(Cfg.Minutes * 60);
    var close = Add(Flat("\u2715"), 470, y, 36, 30); close.Click += (s, e) => Shut(); y += 36;

    Head("Video");
    int[] ws = { 2560, 1920, 1280 }, hs = { 1440, 1080, 720 }, fs = { 30, 60 };
    Choice("Resolution", new[] { "1440p", "1080p", "720p" }, () => Array.FindIndex(hs, h => h == Cfg.Height), i => { Cfg.Width = ws[i]; Cfg.Height = hs[i]; });
    Choice("Frame rate", new[] { "30 fps", "60 fps" }, () => Array.IndexOf(fs, Cfg.Fps), i => Cfg.Fps = fs[i]);
    mbps = Slide("Bitrate", 5, 150, 1, Cfg.Mbps, out mbpsText, false); mbps.Moved += () => { Cfg.Mbps = mbps.Value; Changed(); };
    y -= 8; videoHint = Text_("", 150, y, 356, Dim, 8.5f); y += 30;

    Head("Clip");
    int[] ms = { 1, 5, 10, 20, 30 };
    Choice("Length", new[] { "1 min", "5", "10", "20", "30" }, () => Array.IndexOf(ms, Cfg.Minutes), i => Cfg.Minutes = ms[i]);
    Text_("Save key", 24, y, 120, Dim); save = Add(Flat(""), 150, y, 175, 30); save.Click += (s, e) => Wait(save); y += 34;
    y += 6; Text_("Save to", 24, y, 120, Dim); dir = Add(Flat(""), 150, y, 260, 30); dir.TextAlign = ContentAlignment.MiddleLeft; dir.AutoEllipsis = true;
    dir.Click += (s, e) => PickFolder(); var open = Add(Flat("Open"), 416, y, 90, 30); open.Click += (s, e) => { Directory.CreateDirectory(Cfg.Clips); Process.Start("explorer.exe", "\"" + Cfg.Clips + "\""); }; y += 34;
    clipHint = Text_("", 150, y, 356, Dim, 8.5f); y += 30;

    Choice("On screen", new[] { "Dot and messages", "Messages only" }, () => 1 - Cfg.Dot, i => Cfg.Dot = 1 - i);

    Head("Sound");
    pc = Slide("PC sound", 0, 200, 5, Cfg.PcVolume, out pcText, true); pc.Mark = 100; pc.Moved += () => { Cfg.PcVolume = pc.Value; Changed(); };
    mic = Slide("Microphone", 0, 400, 5, Cfg.MicVolume, out micText, true); mic.Mark = 100; mic.Moved += () => { Cfg.MicVolume = mic.Value; Changed(); };
    mics = Sound.Devices(true); outs = Sound.Devices(false);
    pcDev = Device("Sound device", false, () => Cfg.PcDevice, v => Cfg.PcDevice = v);
    dev = Device("Mic device", true, () => Cfg.MicDevice, v => Cfg.MicDevice = v);
    string[] modes = { "ptt", "on", "off" };
    Choice("Record mic", new[] { "While held", "Always", "Never" }, () => Array.IndexOf(modes, Cfg.Mic), i => Cfg.Mic = modes[i]);
    pttRow = Text_("Hold key", 24, y, 120, Dim); ptt = Add(Flat(""), 150, y, 175, 30); ptt.Click += (s, e) => Wait(ptt); y += 46;

    ClientSize = new Size(S(530), S(y)); Show_();
    tick.Tick += (s, e) => Tick(); tick.Start(); Disposed += (s, e) => tick.Dispose();
    Native.HideFromCapture(Handle);
    try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
  }
  [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);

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
      before = Native.GetForegroundWindow(); mics = Sound.Devices(true); outs = Sound.Devices(false); mbps.Value = Cfg.Mbps; pc.Value = Cfg.PcVolume; mic.Value = Cfg.MicVolume; repaint(); Show_();
      var b = Screen.PrimaryScreen.WorkingArea; Location = new Point(b.Left + (b.Width - Width) / 2, b.Top + (b.Height - Height) / 2);
    }
    Show(); Activate(); Native.SetForegroundWindow(Handle);
    if (Native.GetForegroundWindow() != Handle) Native.SwitchToThisWindow(Handle, true);   // Windows may refuse the first way when no hotkey message came
    if (Native.GetForegroundWindow() != Handle) Log.Say("the overlay is open but did not get focus; clicking it will");
  }
  void Shut() { waiting = null; if (applyAt != 0) Apply(); Hide(); if (before != IntPtr.Zero) Native.SetForegroundWindow(before); }   // back to the game
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape && waiting == null) Shut(); base.OnKeyDown(e); }
  void PickFolder() {
    using (var f = new FolderBrowserDialog { Description = "Where should clips be saved?", SelectedPath = Cfg.Clips }) {
      if (f.ShowDialog(this) != DialogResult.OK) return;
      try { string t = Path.Combine(f.SelectedPath, ".clipkeeper-test"); File.WriteAllText(t, ""); File.Delete(t); }
      catch (Exception ex) { MessageBox.Show(this, "Can't save there: " + ex.Message, "ClipKeeper"); return; }
      Cfg.Clips = f.SelectedPath; Changed();
    }
  }
  void Wait(Button b) { waiting = b; armed = false; b.Text = "Press a key..."; ActiveControl = null; }
  protected override bool ProcessCmdKey(ref Message m, Keys k) { return waiting != null || base.ProcessCmdKey(ref m, k); }

  void Changed() { applyAt = Clock.Now100() + 7000000; Show_(); }   // wait for the slider to settle before restarting ffmpeg
  protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Shut(); } base.OnFormClosing(e); }
  string applied = Cfg.Format;
  void Apply() { applyAt = 0; Cfg.Save(); if (Cfg.Format != applied) { applied = Cfg.Format; if (rec != null) rec.Reload = true; } }

  void Show_() {
    mbpsText.Text = Cfg.Mbps + " Mbps"; pcText.Text = Cfg.PcVolume + "%"; micText.Text = Cfg.MicVolume + "%";
    int good = Math.Max(5, (int)Math.Round(Cfg.Width * (double)Cfg.Height * Cfg.Fps * 0.18 / 1e6)); mbps.Mark = good; mbps.Invalidate();
    videoHint.Text = "About " + good + " Mbps looks good at these settings.";
    double gb = (Cfg.Mbps + 0.2) * Cfg.Minutes * 60 / 8000; string free = "";
    try { free = ", " + new DriveInfo(Path.GetPathRoot(Cfg.Clips)).AvailableFreeSpace / 1000000000 + " GB free"; } catch { }
    clipHint.Text = "A full clip is about " + gb.ToString("0.0") + " GB" + free + ".";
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
    pcLevel = Fall(pcLevel, rec.speakers, Cfg.PcVolume); pc.Level = pcLevel; pc.Invalidate();
    micLevel = Cfg.Mic == "off" ? 0 : Fall(micLevel, rec.mic, Cfg.MicVolume); mic.Level = micLevel; mic.Invalidate();
    if (++slow % 10 == 0) status.Text = Saver.Waiting > 0 ? "Saving clip " + Math.Max(0, Saver.Percent) + "%" : rec.Paused ? "Paused" : rec.Recording ? "\u25CF Recording" : "Restarting...";
    status.ForeColor = rec.Recording ? Color.FromArgb(70, 200, 120) : Dim;
    if (applyAt == 0 && Cfg.Format != applied) { applied = Cfg.Format; mbps.Value = Cfg.Mbps; repaint(); Show_(); }   // settings.txt was edited
  }
}

static class Program {
  static Icon Dot(Color c) { using (var b = new Bitmap(32, 32)) { using (var g = Graphics.FromImage(b)) { g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias; g.FillEllipse(Brushes.White, 2, 2, 28, 28); using (var br = new SolidBrush(c)) g.FillEllipse(br, 5, 5, 22, 22); } return Icon.FromHandle(b.GetHicon()); } }

  [STAThread] static void Main(string[] a) {
    Log.File = Path.Combine(Cfg.Dir, "clipkeeper.log");
    if (a.Length == 2 && a[0] == "--shot") {   // draws the settings window into a picture, for testing
      Native.SetProcessDPIAware(); Cfg.Load(); var f = new SettingsForm(null) { StartPosition = FormStartPosition.Manual, Location = new Point(-9000, -9000) }; f.Show(); Application.DoEvents();
      using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(a[1]); }
      Cfg.Dot = 1; Saver.Percent = 42; var o = new Pill(); foreach (int n in new[] { 0, 2 }) { Saver.Waiting = n; o.Status(true, false, false); using (var b = new Bitmap(o.Width, o.Height)) { o.DrawToBitmap(b, new Rectangle(0, 0, o.Width, o.Height)); b.Save(a[1] + ".pill" + n + ".png"); } } return;
    }
    bool first; var mutex = new Mutex(true, @"Local\ClipKeeper", out first); if (!first) { File.WriteAllText(Path.Combine(Cfg.Dir, "open.now"), ""); return; }   // already running: show its settings
    Native.SetProcessDPIAware();
    AppDomain.CurrentDomain.UnhandledException += (s, e) => { Log.Say("CRASH: " + e.ExceptionObject); Environment.Exit(1); };   // the scheduled task starts us again
    Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
    Cfg.Load(); Log.Say("ClipKeeper started");
    var rec = new Recorder();
    Action<int> overlayKey = null; int overlayVk = Cfg.OverlayKey;
    var keys = new Thread(() => {
      bool was = false, wasOverlay = true; int n = 0; string ask = Path.Combine(Cfg.Dir, "save.now");
      while (true) {
        try {
          bool now = Native.Down(0x12) && Native.Down(Cfg.SaveKey);
          if (now && !was) Saver.Save(Cfg.Minutes * 60);
          was = now;
          bool o = Native.Down(overlayVk); if (o && !wasOverlay && Native.Down(0x12) && overlayKey != null) overlayKey(Environment.TickCount);
          wasOverlay = o;
          if (Native.Down(Cfg.PttKey)) rec.Ptt();
          if (++n % 60 == 0 && File.Exists(ask)) { double s; double.TryParse(File.ReadAllText(ask), out s); File.Delete(ask); Saver.Save(s > 0 ? s : Cfg.Minutes * 60); }
          if (n % 60 == 0 && Cfg.EditedOutside()) { string was2 = Cfg.Format; Thread.Sleep(100); Cfg.Load(); if (Cfg.Format != was2) rec.Reload = true; Log.Say("settings file reloaded"); }
        } catch (Exception ex) { Log.Say("keys: " + ex.Message); Thread.Sleep(1000); }
        Thread.Sleep(15);
      }
    }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
    keys.Start();

    Icon green = Dot(Color.LimeGreen), yellow = Dot(Color.Orange), grey = Dot(Color.Gray);
    var menu = new ContextMenuStrip(); var tray = new NotifyIcon { Icon = yellow, Text = "ClipKeeper", Visible = true, ContextMenuStrip = menu };
    var win = new SettingsForm(rec); var pill = new Pill(); Action open = win.Open;
    menu.Items.Add("Settings (Alt+" + SettingsForm.KeyName(Cfg.OverlayKey) + ")", null, (s, e) => open()); tray.DoubleClick += (s, e) => open();
    var saveItem = menu.Items.Add("", null, (s, e) => Saver.Save(Cfg.Minutes * 60));
    menu.Opening += (s, e) => saveItem.Text = "Save the last " + Cfg.Minutes + " min (Alt+" + SettingsForm.KeyName(Cfg.SaveKey) + ")";
    menu.Items.Add("Open clips folder", null, (s, e) => Process.Start("explorer.exe", "\"" + Cfg.Clips + "\""));
    menu.Items.Add(new ToolStripSeparator());
    var pause = new ToolStripMenuItem("Pause recording"); pause.Click += (s, e) => { rec.Paused = !rec.Paused; pause.Checked = rec.Paused; }; menu.Items.Add(pause);
    menu.Items.Add("Open log", null, (s, e) => Process.Start("notepad.exe", "\"" + Log.File + "\""));
    var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
    Saver.Tell = (s, bad) => ui.Post(_ => pill.Say(s, bad), null);
    string openAsk = Path.Combine(Cfg.Dir, "open.now"); var hb = new Heartbeat { Hotkey = win.Toggle }; hb.Listen(overlayVk); overlayKey = at => ui.Post(_ => hb.Press(true, at), null); var t = new System.Windows.Forms.Timer { Interval = 250 };
    t.Tick += (s, e) => {
      if (File.Exists(openAsk)) { try { File.Delete(openAsk); } catch { } open(); }
      hb.Beat(!rec.Paused && (rec.Stalled || !Screen_.Fullscreen()));
      var ic = rec.Paused ? grey : rec.Recording ? green : yellow;
      if (tray.Icon != ic) { tray.Icon = ic; tray.Text = "ClipKeeper: " + (rec.Paused ? "paused" : rec.Recording ? "recording, Alt+" + SettingsForm.KeyName(Cfg.SaveKey) + " saves" : "restarting"); }
      pill.Status(rec.Recording, rec.Paused, !rec.Recording && !rec.Paused && Clock.Now100() - rec.DownSince > 80000000);
    };
    Saver.Resume(); t.Start(); Application.Run(); GC.KeepAlive(mutex);
  }
}
