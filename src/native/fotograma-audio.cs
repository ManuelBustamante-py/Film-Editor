// Fotograma Studio — ayudante de audio de Windows (WASAPI), sin Voicemeeter ni «Mezcla estéreo».
//
//   fotograma-audio list                       → JSON con las salidas de audio y los programas que suenan
//   fotograma-audio capture <destino> <tubo|->  → PCM s16le 48 kHz estéreo continuo (silencio incluido)
//   fotograma-audio meter <destino>...          → "M <ms> p1 p2 ..." cada 50 ms (picos 0..1)
//
// Destinos: "out:default" (salida predeterminada), "out:<id>" (una salida concreta) o
// "app:<programa>" (solo el sonido de ese programa y sus procesos hijos; Windows 10 2004+).
// Termina al cerrarse su entrada estándar (si la aplicación se cierra) o el tubo.
// Se compila con el csc de .NET Framework 4, incluido en Windows (scripts/build-audio-helper.js).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Fotograma
{
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection { int GetCount(out int n); int Item(int i, out IMMDevice d); }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        int OpenPropertyStore(int access, out IPropertyStore store);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
        [FieldOffset(8)] public uint blobSize;
        [FieldOffset(16)] public IntPtr blobData;
    }

    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        int GetCount(out int n);
        int GetAt(int i, out PropertyKey key);
        int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        int GetBufferSize(out uint frames);
        int GetStreamLatency(out long latency);
        int GetCurrentPadding(out uint padding);
        int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        int GetMixFormat(out IntPtr format);
        int GetDevicePeriod(out long def, out long min);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr handle);
        int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devPos, out ulong qpcPos);
        int ReleaseBuffer(uint frames);
        int GetNextPacketSize(out uint frames);
    }

    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2 { int f1(); int f2(); int GetSessionEnumerator(out IAudioSessionEnumerator e); }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator { int GetCount(out int n); int GetSession(int i, out IAudioSessionControl2 s); }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        int GetState(out int s); int a1(); int a2(); int a3(); int a4(); int a5(); int a6(); int a7(); int a8();
        int b1(); int b2(); int GetProcessId(out int pid);
    }

    [Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation { int GetPeakValue(out float peak); }

    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation
    {
        int GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }

    class ActivateHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEvent Done = new ManualResetEvent(false);
        public int Hr = -1;
        public object Result;
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try { int hr; object o; op.GetActivateResult(out hr, out o); Hr = hr; Result = o; }
            catch (Exception e) { Hr = Marshal.GetHRForException(e); }
            Done.Set();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        public uint size, usage, pid; public IntPtr heap; public uint module, threads, parent; public int prio; public uint flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string exe;
    }

    static class Native
    {
        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        public static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid iid,
            IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32FirstW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool Process32NextW(IntPtr snap, ref ProcessEntry e);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PropVariant pv);
    }

    static class Program
    {
        const int RATE = 48000, CH = 2, BPF = 4; // 16 bits estéreo: 4 bytes por muestra
        static readonly Guid IID_AudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        static readonly Guid IID_CaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        static readonly Guid IID_SessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        static readonly Guid IID_Meter = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");
        static volatile bool quit;

        [MTAThread]
        static int Main(string[] args)
        {
            try
            {
                if (args.Length >= 1 && args[0] == "list") { Console.Out.Write(ListJson()); return 0; }
                WatchStdin();
                if (args.Length >= 3 && args[0] == "capture") return Capture(args[1], args[2]);
                if (args.Length >= 2 && args[0] == "meter") { var t = new string[args.Length - 1]; Array.Copy(args, 1, t, 0, t.Length); return Meter(t); }
                Console.Error.WriteLine("uso: list | capture <destino> <tubo|-> | meter <destino>...");
                return 2;
            }
            catch (Exception e) { Console.Error.WriteLine("ERROR " + e.Message); return 1; }
        }

        // La aplicación cierra nuestra entrada estándar al terminar (o al morir): entonces se sale.
        static void WatchStdin()
        {
            var t = new Thread(() => { try { var s = Console.OpenStandardInput(); var b = new byte[64]; while (s.Read(b, 0, b.Length) > 0) { } } catch { } quit = true; Thread.Sleep(300); Environment.Exit(0); });
            t.IsBackground = true;
            t.Start();
        }

        // ------------------------------------------------------------------ dispositivos y programas
        static IMMDeviceEnumerator Enumerator() { return (IMMDeviceEnumerator)(new MMDeviceEnumeratorCo()); }

        static List<IMMDevice> RenderDevices()
        {
            var list = new List<IMMDevice>();
            IMMDeviceCollection col;
            if (Enumerator().EnumAudioEndpoints(0, 1, out col) != 0) return list;
            int n; col.GetCount(out n);
            for (int i = 0; i < n; i++) { IMMDevice d; if (col.Item(i, out d) == 0) list.Add(d); }
            return list;
        }

        static string DeviceId(IMMDevice d) { string id; d.GetId(out id); return id; }

        static string DeviceName(IMMDevice d)
        {
            try
            {
                IPropertyStore ps; if (d.OpenPropertyStore(0, out ps) != 0) return "?";
                var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
                PropVariant v; ps.GetValue(ref key, out v);
                string s = v.vt == 31 ? Marshal.PtrToStringUni(v.ptr) : "?";
                Native.PropVariantClear(ref v);
                return s;
            }
            catch { return "?"; }
        }

        static IMMDevice Resolve(string target)
        {
            IMMDevice d;
            if (target == "default" || target == "") { if (Enumerator().GetDefaultAudioEndpoint(0, 0, out d) != 0) throw new Exception("No hay ninguna salida de audio."); return d; }
            if (Enumerator().GetDevice(target, out d) != 0) throw new Exception("No se encontró la salida de audio.");
            return d;
        }

        static string ProcName(int pid) { try { return Process.GetProcessById(pid).ProcessName; } catch { return null; } }

        // Sesiones de audio por programa en todas las salidas: (programa, pid, medidor).
        struct Sess { public string Name; public int Pid; public IAudioMeterInformation Meter; }
        static List<Sess> Sessions()
        {
            var list = new List<Sess>();
            int self = Process.GetCurrentProcess().Id;
            foreach (var dev in RenderDevices())
            {
                try
                {
                    Guid iid = IID_SessionManager2; object o;
                    if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) continue;
                    IAudioSessionEnumerator se; ((IAudioSessionManager2)o).GetSessionEnumerator(out se);
                    int n; se.GetCount(out n);
                    for (int k = 0; k < n; k++)
                    {
                        IAudioSessionControl2 s; se.GetSession(k, out s);
                        int pid; s.GetProcessId(out pid);
                        if (pid == 0 || pid == self) continue;
                        string name = ProcName(pid);
                        if (name == null) continue;
                        list.Add(new Sess { Name = name, Pid = pid, Meter = (IAudioMeterInformation)s });
                    }
                }
                catch { }
            }
            return list;
        }

        static string Esc(string s)
        {
            var b = new StringBuilder();
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < 32) b.AppendFormat("\\u{0:x4}", (int)c);
                else b.Append(c);
            }
            return b.ToString();
        }

        // Número de compilación real de Windows (OSVersion miente sin manifiesto).
        static int Build()
        {
            try
            {
                var v = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0");
                int b; return int.TryParse(Convert.ToString(v), out b) ? b : 0;
            }
            catch { return 0; }
        }

        static string ListJson()
        {
            var sb = new StringBuilder();
            string def = null;
            try { IMMDevice d; if (Enumerator().GetDefaultAudioEndpoint(0, 0, out d) == 0) def = DeviceId(d); } catch { }
            sb.Append("{\"build\":").Append(Build()).Append(",\"outputs\":[");
            bool first = true;
            foreach (var d in RenderDevices())
            {
                string id = DeviceId(d);
                if (!first) sb.Append(','); first = false;
                sb.Append("{\"id\":\"").Append(Esc(id)).Append("\",\"name\":\"").Append(Esc(DeviceName(d))).Append("\",\"isDefault\":").Append(id == def ? "true" : "false").Append('}');
            }
            sb.Append("],\"apps\":[");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            first = true;
            foreach (var s in Sessions())
            {
                if (!seen.Add(s.Name)) continue;
                string desc = null;
                try { desc = Process.GetProcessById(s.Pid).MainModule.FileVersionInfo.FileDescription; } catch { }
                float peak = 0; try { s.Meter.GetPeakValue(out peak); } catch { }
                if (!first) sb.Append(','); first = false;
                sb.Append("{\"name\":\"").Append(Esc(s.Name)).Append("\",\"description\":\"").Append(Esc(desc)).Append("\",\"pid\":").Append(s.Pid)
                  .Append(",\"peak\":").Append(peak.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // Proceso raíz del programa: el de ese nombre cuyo padre no se llama igual (Spotify, Discord y
        // los navegadores reproducen el sonido desde procesos hijos; se captura todo el árbol).
        static int FindRoot(string name)
        {
            var parent = new Dictionary<uint, uint>();
            var named = new HashSet<uint>();
            IntPtr snap = Native.CreateToolhelp32Snapshot(2, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
            try
            {
                var e = new ProcessEntry(); e.size = (uint)Marshal.SizeOf(typeof(ProcessEntry));
                for (bool ok = Native.Process32FirstW(snap, ref e); ok; ok = Native.Process32NextW(snap, ref e))
                {
                    parent[e.pid] = e.parent;
                    string exe = e.exe ?? "";
                    if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe = exe.Substring(0, exe.Length - 4);
                    if (string.Equals(exe, name, StringComparison.OrdinalIgnoreCase)) named.Add(e.pid);
                }
            }
            finally { Native.CloseHandle(snap); }
            if (named.Count == 0) return 0;
            // Preferencia: la raíz del proceso que tiene la sesión de audio.
            var audio = new List<uint>();
            foreach (var s in Sessions()) if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) audio.Add((uint)s.Pid);
            Func<uint, uint> root = (pid) => { uint p = pid; int guard = 0; uint par; while (guard++ < 64 && parent.TryGetValue(p, out par) && named.Contains(par) && par != p) p = par; return p; };
            if (audio.Count > 0) return (int)root(audio[0]);
            foreach (var pid in named) { uint par; if (!parent.TryGetValue(pid, out par) || !named.Contains(par)) return (int)pid; }
            foreach (var pid in named) return (int)pid;
            return 0;
        }

        static bool Alive(int pid) { try { return !Process.GetProcessById(pid).HasExited; } catch { return false; } }

        // ------------------------------------------------------------------ captura
        static IntPtr Format()
        {
            IntPtr f = Marshal.AllocHGlobal(18);
            Marshal.WriteInt16(f, 0, 1);              // PCM
            Marshal.WriteInt16(f, 2, CH);
            Marshal.WriteInt32(f, 4, RATE);
            Marshal.WriteInt32(f, 8, RATE * BPF);
            Marshal.WriteInt16(f, 12, BPF);
            Marshal.WriteInt16(f, 14, 16);
            Marshal.WriteInt16(f, 16, 0);
            return f;
        }

        const int LOOPBACK = 0x00020000, EVENTCB = 0x00040000, AUTOCONVERT = unchecked((int)0x80000000), SRC_QUALITY = 0x08000000;

        static IAudioClient OpenDeviceLoopback(string target, AutoResetEvent ev, out Converter conv)
        {
            var dev = Resolve(target);
            conv = null;
            Guid iid = IID_AudioClient; object o;
            dev.Activate(ref iid, 23, IntPtr.Zero, out o);
            var ac = (IAudioClient)o;
            try
            {
                // Lo normal: Windows convierte a 48 kHz estéreo 16 bits.
                ac.Initialize(0, LOOPBACK | EVENTCB | AUTOCONVERT | SRC_QUALITY, 2000000, 0, Format(), IntPtr.Zero);
            }
            catch
            {
                // Algunos controladores no convierten: se captura en su formato y se convierte aquí.
                dev.Activate(ref iid, 23, IntPtr.Zero, out o);
                ac = (IAudioClient)o;
                IntPtr mix; ac.GetMixFormat(out mix);
                conv = new Converter(mix);
                ac.Initialize(0, LOOPBACK | EVENTCB, 2000000, 0, mix, IntPtr.Zero);
            }
            ac.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
            return ac;
        }

        // Formato propio de la salida (float/entero, n canales, cualquier frecuencia) → 48 kHz estéreo 16 bits.
        class Converter
        {
            readonly int ch, bits, rate, block; readonly bool flt;
            double pos; float lastL, lastR;
            public Converter(IntPtr wf)
            {
                int tag = (ushort)Marshal.ReadInt16(wf, 0);
                ch = Marshal.ReadInt16(wf, 2); rate = Marshal.ReadInt32(wf, 4);
                block = Marshal.ReadInt16(wf, 12); bits = Marshal.ReadInt16(wf, 14);
                if (tag == 0xFFFE) { tag = Marshal.ReadInt16(wf, 24); bits = bits == 0 ? 32 : bits; } // WAVE_FORMAT_EXTENSIBLE: SubFormat
                flt = tag == 3;
            }
            float Sample(IntPtr p, int off)
            {
                if (flt) { var b = new float[1]; Marshal.Copy(IntPtr.Add(p, off), b, 0, 1); return b[0]; }
                if (bits == 16) return Marshal.ReadInt16(p, off) / 32768f;
                if (bits == 24) return ((Marshal.ReadByte(p, off) | (Marshal.ReadByte(p, off + 1) << 8) | ((sbyte)Marshal.ReadByte(p, off + 2) << 16))) / 8388608f;
                return Marshal.ReadInt32(p, off) / 2147483648f;
            }
            public byte[] Run(IntPtr data, uint frames, bool silent)
            {
                int n = (int)frames, bps = block / Math.Max(1, ch);
                var L = new float[n + 1]; var R = new float[n + 1];
                L[0] = lastL; R[0] = lastR;
                for (int i = 0; i < n; i++)
                {
                    if (silent) continue;
                    int off = i * block;
                    float l = Sample(data, off), r = ch > 1 ? Sample(data, off + bps) : l;
                    L[i + 1] = l; R[i + 1] = r;
                }
                lastL = L[n]; lastR = R[n];
                double step = (double)rate / RATE;
                var res = new List<byte>();
                while (pos + 1 <= n)
                {
                    int i = (int)pos; double f = pos - i;
                    short sl = Clip(L[i] * (1 - f) + L[i + 1] * f), sr = Clip(R[i] * (1 - f) + R[i + 1] * f);
                    res.Add((byte)sl); res.Add((byte)(sl >> 8)); res.Add((byte)sr); res.Add((byte)(sr >> 8));
                    pos += step;
                }
                pos -= n;
                return res.ToArray();
            }
            static short Clip(double v) { v = v * 32767; return (short)(v > 32767 ? 32767 : v < -32768 ? -32768 : v); }
        }

        static IAudioClient OpenProcessLoopback(int pid, AutoResetEvent ev)
        {
            IntPtr p = Marshal.AllocHGlobal(12);
            Marshal.WriteInt32(p, 0, 1);      // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(p, 4, pid);
            Marshal.WriteInt32(p, 8, 0);      // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            var pv = new PropVariant { vt = 65, blobSize = 12, blobData = p }; // VT_BLOB
            IntPtr ppv = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(PropVariant)));
            Marshal.StructureToPtr(pv, ppv, false);
            var h = new ActivateHandler();
            Guid iid = IID_AudioClient;
            IActivateAudioInterfaceAsyncOperation op;
            int hr = Native.ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, ppv, h, out op);
            if (hr != 0) throw new Exception("Este Windows no permite capturar un programa suelto (" + hr.ToString("X8") + "). Hace falta Windows 10 2004 o posterior.");
            if (!h.Done.WaitOne(5000)) throw new Exception("Windows no respondió al abrir el audio del programa.");
            if (h.Hr != 0 || h.Result == null) throw new Exception("No se pudo abrir el audio del programa (" + h.Hr.ToString("X8") + ").");
            var ac = (IAudioClient)h.Result;
            hr = ac.Initialize(0, LOOPBACK | EVENTCB | AUTOCONVERT, 2000000, 0, Format(), IntPtr.Zero);
            if (hr != 0) throw new Exception("No se pudo iniciar la captura del programa (" + hr.ToString("X8") + ").");
            ac.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
            return ac;
        }

        // Cola entre la captura y el tubo: si quien lee se retrasa, se descarta lo más viejo para
        // no acumular retraso (el audio se sella con la hora a la que llega).
        static readonly Queue<byte[]> queue = new Queue<byte[]>();
        static int queued;
        const int MAX_QUEUE = RATE * BPF * 3 / 10, KEEP_QUEUE = RATE * BPF / 10;

        static void Push(byte[] b)
        {
            lock (queue)
            {
                queue.Enqueue(b); queued += b.Length;
                while (queued > MAX_QUEUE && queue.Count > 1) { var old = queue.Dequeue(); queued -= old.Length; if (queued <= KEEP_QUEUE) break; }
                Monitor.Pulse(queue);
            }
        }

        // Avisos de estado: por stdout si el audio va por el tubo; por stderr si va por stdout.
        static bool rawStdout;
        static void Status(string s) { var w = rawStdout ? Console.Error : Console.Out; w.WriteLine(s); w.Flush(); }

        static int Capture(string target, string pipe)
        {
            Stream outS;
            if (pipe == "-") { rawStdout = true; outS = Console.OpenStandardOutput(); }
            else
            {
                var server = new NamedPipeServerStream(pipe, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, 0, 32768);
                Console.Out.WriteLine("READY"); Console.Out.Flush();
                server.WaitForConnection();
                outS = server;
            }
            Status("CONNECTED");
            var cap = new Thread(() => CaptureLoop(target));
            cap.IsBackground = true;
            cap.Start();
            try
            {
                while (!quit)
                {
                    byte[] b;
                    lock (queue)
                    {
                        while (queue.Count == 0 && !quit) Monitor.Wait(queue, 200);
                        if (queue.Count == 0) continue;
                        b = queue.Dequeue(); queued -= b.Length;
                    }
                    outS.Write(b, 0, b.Length);
                }
            }
            catch (IOException) { }   // FFmpeg cerró el tubo
            catch (ObjectDisposedException) { }
            quit = true;
            return 0;
        }

        // Lee el audio y, cuando Windows no entrega nada (nadie suena, el programa está cerrado),
        // rellena con silencio al ritmo del reloj: la mezcla de FFmpeg necesita datos continuos.
        static void CaptureLoop(string target)
        {
            bool isApp = target.StartsWith("app:");
            string what = target.Substring(target.IndexOf(':') + 1);
            var clock = Stopwatch.StartNew();
            long written = 0;
            double lastData = 0;
            var ev = new AutoResetEvent(false);
            IAudioClient ac = null; IAudioCaptureClient cc = null; Converter conv = null;
            int pid = 0; double nextTry = 0, nextCheck = 0;
            string lastErr = null;
            while (!quit)
            {
                double now = clock.Elapsed.TotalSeconds;
                if (ac == null && now >= nextTry)
                {
                    nextTry = now + 2;
                    try
                    {
                        conv = null;
                        if (isApp) { pid = FindRoot(what); if (pid != 0) ac = OpenProcessLoopback(pid, ev); }
                        else ac = OpenDeviceLoopback(what, ev, out conv);
                        if (ac != null)
                        {
                            Guid iid = IID_CaptureClient; object o;
                            ac.GetService(ref iid, out o);
                            cc = (IAudioCaptureClient)o;
                            ac.Start();
                            Status(isApp ? "SOURCE " + pid : "SOURCE device");
                            lastErr = null;
                        }
                    }
                    catch (Exception e)
                    {
                        ac = null; cc = null;
                        if (e.Message != lastErr) { Console.Error.WriteLine("ERROR " + e.Message); lastErr = e.Message; }
                    }
                }
                ev.WaitOne(10);
                if (cc != null)
                {
                    try
                    {
                        uint size;
                        while (cc.GetNextPacketSize(out size) == 0 && size > 0)
                        {
                            IntPtr data; uint frames, flags; ulong a, b;
                            if (cc.GetBuffer(out data, out frames, out flags, out a, out b) != 0) break;
                            byte[] buf;
                            if (conv != null) buf = conv.Run(data, frames, (flags & 2) != 0);
                            else { buf = new byte[frames * BPF]; if ((flags & 2) == 0) Marshal.Copy(data, buf, 0, buf.Length); } // 2 = silencio
                            cc.ReleaseBuffer(frames);
                            Push(buf);
                            written += buf.Length / BPF;
                            lastData = clock.Elapsed.TotalSeconds;
                        }
                    }
                    catch (Exception e) { Console.Error.WriteLine("ERROR " + e.Message); ac = null; cc = null; }
                }
                now = clock.Elapsed.TotalSeconds;
                // El programa se cerró: se vuelve a buscar (por si se abre de nuevo).
                if (isApp && ac != null && now >= nextCheck) { nextCheck = now + 2; if (!Alive(pid)) { try { ac.Stop(); } catch { } ac = null; cc = null; } }
                long expected = (long)(now * RATE);
                if (now - lastData > 0.03 && expected - written > RATE / 50)
                {
                    long gap = expected - written - RATE / 100;
                    Push(new byte[gap * BPF]);
                    written += gap;
                }
            }
        }

        // ------------------------------------------------------------------ medidores
        static int Meter(string[] targets)
        {
            var meters = new IAudioMeterInformation[targets.Length];
            var appMeters = new List<IAudioMeterInformation>[targets.Length];
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var clock = Stopwatch.StartNew();
            double nextScan = 0;
            while (!quit)
            {
                if (clock.Elapsed.TotalSeconds >= nextScan)
                {
                    nextScan = clock.Elapsed.TotalSeconds + 2;
                    List<Sess> sess = null;
                    for (int i = 0; i < targets.Length; i++)
                    {
                        try
                        {
                            if (targets[i].StartsWith("app:"))
                            {
                                if (sess == null) sess = Sessions();
                                string name = targets[i].Substring(4);
                                appMeters[i] = new List<IAudioMeterInformation>();
                                foreach (var s in sess) if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)) appMeters[i].Add(s.Meter);
                            }
                            else if (meters[i] == null)
                            {
                                var dev = Resolve(targets[i].Substring(targets[i].IndexOf(':') + 1));
                                Guid iid = IID_Meter; object o;
                                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) == 0) meters[i] = (IAudioMeterInformation)o;
                            }
                        }
                        catch { }
                    }
                }
                var sb = new StringBuilder("M ");
                sb.Append((long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds);
                for (int i = 0; i < targets.Length; i++)
                {
                    float p = 0, v;
                    try
                    {
                        if (appMeters[i] != null) foreach (var m in appMeters[i]) { v = 0; m.GetPeakValue(out v); if (v > p) p = v; }
                        else if (meters[i] != null) meters[i].GetPeakValue(out p);
                    }
                    catch { }
                    sb.Append(' ').Append(p.ToString("0.0000", inv));
                }
                Console.Out.WriteLine(sb.ToString()); Console.Out.Flush();
                Thread.Sleep(50);
            }
            return 0;
        }
    }
}
