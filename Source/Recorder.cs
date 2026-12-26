using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Verse;

namespace GoneToPlaid.Benchmark
{
    // Records the game's own CPU samples, allocations, lock waits and garbage collections into a .nettrace file, the
    // same kind of file dotnet-trace makes, without anything running outside the game. It talks to the runtime's
    // diagnostics channel (a named pipe the runtime opens for every .NET process) the way dotnet-trace does:
    // "start an EventPipe session with these providers", then copies the stream to a file until it is stopped.
    public static class Recorder
    {
        // the runtime's diagnostics protocol
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("DOTNET_IPC_V1\0");
        const byte EventPipeSet = 0x02, CmdStop = 0x01, CmdCollect2 = 0x03, ServerSet = 0xFF, Ok = 0x00;

        sealed class Session
        {
            public ulong id; public Stream pipe; public FileStream file; public Thread copier; public string path;
            public long bytes; public Exception error; public Stopwatch clock = Stopwatch.StartNew();
        }
        static Session cur;
        static readonly object L = new object();
        public static string LastFile = "", LastError = "";
        public static bool Recording { get { lock (L) return cur != null; } }
        public static string Status { get { lock (L) return cur == null ? (LastError.Length > 0 ? "not recording (" + LastError + ")" : "not recording") : "recording " + Path.GetFileName(cur.path) + ", " + (cur.bytes >> 20) + " MB, " + cur.clock.Elapsed.TotalSeconds.ToString("0") + " s"; } }

        public static string Folder()
        {
            var s = PlaidMod.Settings;
            string f = s?.recordFolder;
            if (string.IsNullOrWhiteSpace(f))
            {
                try { if (Directory.Exists(@"D:\RimWorldTraces")) return @"D:\RimWorldTraces"; } catch { }
                f = Path.Combine(Bench.Folder, "Recordings");
            }
            return f;
        }

        // CPU samples; runtime: GC (with allocation samples), loader, JIT names, contention, thread pool, exceptions
        // (dotnet-trace's default set without the heavy "where did every object move" GC events).
        const ulong RuntimeKeywords = 0x14C14FCCBDUL & ~0x400000UL;

        // heap: a snapshot of every object on the heap (by type, with references), taken by a full collection the
        // runtime makes as soon as the session starts (what dotnet-gcdump asks for)
        public static bool Start(string label, bool heap = false)
        {
            lock (L)
            {
                if (cur != null) return false;
                LastError = "";
                try
                {
                    string dir = Folder();
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, "bench-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Clean(label) + ".nettrace");
                    var pipe = Connect();
                    var payload = new MemoryStream(); var w = new BinaryWriter(payload, Encoding.Unicode);
                    // a heap snapshot is taken while every managed thread is stopped, our copier too, so the whole
                    // snapshot has to fit in the buffer (256 MB lost 6,110 events of a 3 GB heap); the runtime only
                    // takes what it uses, up to this
                    w.Write((uint)(heap ? 4000 : 256));          // circular buffer, MB
                    w.Write((uint)1);            // format: nettrace
                    w.Write(!heap);              // rundown at the end, so method names are in the file
                    var providers = heap
                        ? new List<(string name, ulong kw, uint level)> { ("Microsoft-Windows-DotNETRuntime", 0x1980001UL, 5u) }
                        : new List<(string name, ulong kw, uint level)> {
                            ("Microsoft-DotNETCore-SampleProfiler", 0UL, 5u),
                            ("Microsoft-Windows-DotNETRuntime", RuntimeKeywords, 5u),
                        };
                    w.Write((uint)providers.Count);
                    foreach (var p in providers) { w.Write(p.kw); w.Write(p.level); WriteString(w, p.name); WriteString(w, null); }
                    w.Flush();
                    Send(pipe, EventPipeSet, CmdCollect2, payload.ToArray());
                    var resp = ReadHeader(pipe, out int size);
                    if (resp.set != ServerSet || resp.id != Ok) throw new IOException("the runtime said no (" + resp.set + "/" + resp.id + ")");
                    var idBytes = ReadExact(pipe, 8);
                    var s = new Session { id = BitConverter.ToUInt64(idBytes, 0), pipe = pipe, path = path, file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20) };
                    s.copier = new Thread(() => Copy(s)) { IsBackground = true, Name = "plaid recorder" };
                    s.copier.Start();
                    cur = s;
                    Log.Message("[Gone to Plaid] Recording to " + Shown.Path(path));
                    return true;
                }
                catch (Exception e) { LastError = e.Message; Log.Warning("[Gone to Plaid] Couldn't start the recorder: " + e.Message); return false; }
            }
        }

        public static string Stop()
        {
            Session s;
            lock (L) { s = cur; cur = null; }
            if (s == null) return null;
            try
            {
                using (var pipe = Connect())
                {
                    Send(pipe, EventPipeSet, CmdStop, BitConverter.GetBytes(s.id));
                    try { ReadHeader(pipe, out _); } catch { }
                }
            }
            catch (Exception e) { LastError = "stop: " + e.Message; }
            if (!s.copier.Join(TimeSpan.FromSeconds(30))) { try { s.pipe.Dispose(); } catch { } s.copier.Join(5000); }
            try { s.file.Dispose(); } catch { }
            LastFile = s.path;
            Log.Message("[Gone to Plaid] Recording saved: " + Shown.Path(s.path) + " (" + (s.bytes >> 20) + " MB" + (s.error != null ? ", " + s.error.Message : "") + ")");
            return s.path;
        }

        static void Copy(Session s)
        {
            var buf = new byte[1 << 16];
            try
            {
                int n;
                while ((n = s.pipe.Read(buf, 0, buf.Length)) > 0) { s.file.Write(buf, 0, n); Interlocked.Add(ref s.bytes, n); }
            }
            catch (Exception e) { s.error = e; }
            finally { try { s.file.Flush(); } catch { } try { s.pipe.Dispose(); } catch { } }
        }

        static Stream Connect()
        {
            int pid = Process.GetCurrentProcess().Id;
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                var p = new NamedPipeClientStream(".", "dotnet-diagnostic-" + pid, PipeDirection.InOut, PipeOptions.None);
                p.Connect(3000);
                return p;
            }
            // Linux / macOS: a Unix domain socket in the temp folder
            string tmp = System.Environment.GetEnvironmentVariable("TMPDIR") ?? "/tmp";
            Exception last = null;
            foreach (var f in Directory.GetFiles(tmp, "dotnet-diagnostic-" + pid + "-*-socket").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                // an older process with the same number can leave its socket behind: try the newest first, then the rest
                var sock = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                try { sock.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(f)); return new System.Net.Sockets.NetworkStream(sock, true); }
                catch (Exception e) { last = e; sock.Dispose(); }
            }
            throw new IOException("no diagnostics socket for this process" + (last != null ? " (" + last.Message + ")" : ""));
        }

        static void Send(Stream s, byte set, byte id, byte[] payload)
        {
            var m = new MemoryStream(); var w = new BinaryWriter(m);
            w.Write(Magic); w.Write((ushort)(20 + payload.Length)); w.Write(set); w.Write(id); w.Write((ushort)0); w.Write(payload); w.Flush();
            var b = m.ToArray(); s.Write(b, 0, b.Length); s.Flush();
        }

        static (byte set, byte id) ReadHeader(Stream s, out int size)
        {
            var h = ReadExact(s, 20);
            for (int i = 0; i < 14; i++) if (h[i] != Magic[i]) throw new IOException("bad reply from the runtime");
            size = BitConverter.ToUInt16(h, 14);
            return (h[16], h[17]);
        }

        static byte[] ReadExact(Stream s, int n)
        {
            var b = new byte[n]; int got = 0;
            while (got < n) { int r = s.Read(b, got, n - got); if (r <= 0) throw new IOException("the runtime closed the channel"); got += r; }
            return b;
        }

        static void WriteString(BinaryWriter w, string v)
        {
            if (v == null) { w.Write((uint)0); return; }
            w.Write((uint)(v.Length + 1));
            foreach (char c in v) w.Write((ushort)c);
            w.Write((ushort)0);
        }

        static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "") sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');
            return sb.ToString();
        }
    }
}
