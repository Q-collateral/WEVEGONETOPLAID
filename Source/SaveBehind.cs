using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Verse;

namespace GoneToPlaid
{
    // Saving a game. The game turns itself into text a few thousand letters at a time and hands each bit to the disk before going on: over half of a save is
    // waiting for tens of thousands of little writes. Another fifth is packing the map's and the world's big grids, one after the other.
    // Here the text goes into memory in large blocks and another thread writes those to the file, while the game goes on with the next part; each grid is packed on
    // another core and its place in the text is filled in when it is ready. The file is the same, letter for letter. The save is over when the whole file is
    // written, as before, so nothing that comes after (renaming it, loading it, leaving the game) can find half a file; if the disk is full or fails, the game
    // hears of it in the same place and says so.
    public static unsafe class SaveBehind
    {
        public static bool Off; public static long saves, grids; public static double lastMb, lastMs, lastWaitMs, lastWriteMs, lastPackMs; public static int lastGrids; public static string lastError = "";
        static BehindStream cur; internal static BehindStream Stream => cur != null && Scribe.saver != null && ReferenceEquals(Scribe.saver.saveStream, cur) ? cur : null;

        sealed class Block { public byte* at; public int n; public Task<Packed> grid; public SaveThings.Text text; }
        struct Packed { public byte[] text; public bool deflated; public double ms; }

        internal sealed class BehindStream : Stream
        {
            const int Size = 1 << 20, Most = 256; readonly FileStream file; readonly Queue<Block> todo = new Queue<Block>(); readonly Stack<IntPtr> spare = new Stack<IntPtr>(); readonly object gate = new object(); readonly Thread writer; readonly Stopwatch clock = Stopwatch.StartNew(); readonly CancellationTokenSource stop = new CancellationTokenSource();
            Block now; bool ended, closed, told; Exception error; byte[] skip; int skipped; int blocks; public long bytes; public int grids; double writeMs, packMs;
            public BehindStream(string path, FileMode mode, FileAccess access, FileShare share) { file = new FileStream(path, mode, access, share, 1); now = Fresh(); writer = new Thread(Run) { IsBackground = false, Name = "plaid save writer" }; writer.Start(); }
            Block Fresh() { lock (gate) { while (spare.Count == 0 && blocks >= Most && error == null) Monitor.Wait(gate); if (spare.Count > 0) return new Block { at = (byte*)spare.Pop() }; blocks++; } return new Block { at = (byte*)NativeMemory.Alloc(Size) }; }
            void Hand(Block b) { lock (gate) { todo.Enqueue(b); Monitor.PulseAll(gate); } }
            void Tell() { if (error != null && !told) { told = true; System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw(); } }

            void Run()
            {
                var w = new Stopwatch(); while (true)
                {
                    Block b; lock (gate) { while (todo.Count == 0 && !ended) Monitor.Wait(gate); if (todo.Count == 0) break; b = todo.Dequeue(); }
                    try { if (error == null) { if (b.grid != null) { var p = b.grid.GetAwaiter().GetResult(); packMs += p.ms; w.Start(); file.Write(p.text, 0, p.text.Length); w.Stop(); bytes += p.text.Length; } else { w.Start(); file.Write(new ReadOnlySpan<byte>(b.at, b.n)); w.Stop(); bytes += b.n; } } } catch (Exception e) { lock (gate) { error = e; Monitor.PulseAll(gate); } }
                    if (b.text != null) b.text.Done(); else if (b.at != null) lock (gate) { spare.Push((IntPtr)b.at); Monitor.PulseAll(gate); }
                }
                try { file.Flush(); } catch (Exception e) { error ??= e; } finally { try { file.Dispose(); } catch (Exception e) { error ??= e; } } writeMs = w.Elapsed.TotalMilliseconds;
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(new ReadOnlySpan<byte>(buffer, offset, count));
            public override void WriteByte(byte value) => Write(new ReadOnlySpan<byte>(ref value));
            public override void Write(ReadOnlySpan<byte> from)
            {
                if (closed) throw new ObjectDisposedException("the save's stream"); Tell();
                while (skip != null && from.Length > 0) { if (from[0] != skip[skipped]) throw new IOException("the end of a grid's text isn't where it was expected"); from = from.Slice(1); if (++skipped == skip.Length) skip = null; }
                while (from.Length > 0) { int n = Math.Min(from.Length, Size - now.n); from.Slice(0, n).CopyTo(new Span<byte>(now.at + now.n, n)); now.n += n; from = from.Slice(n); if (now.n == Size) { Hand(now); now = Fresh(); } }
            }
            // room for a few hundred letters in one block
            public void Room(int n) { if (Size - now.n < n) { Hand(now); now = Fresh(); } }
            // what was written last, as long as it is all in one block (Room first)
            public int Mark => now.n; public ReadOnlySpan<byte> Since(int mark) => mark <= now.n ? new ReadOnlySpan<byte>(now.at + mark, now.n - mark) : default;
            // finished text: a long piece is handed on as it is, a short one copied
            public void Put(SaveThings.Text t, int from, int n)
            {
                if (skip != null || n < 65536) { Write(new ReadOnlySpan<byte>(t.p + from, n)); return; } if (closed) throw new ObjectDisposedException("the save's stream"); Tell(); if (now.n > 0) { Hand(now); now = Fresh(); } t.Use(); Hand(new Block { at = t.p + from, n = n, text = t });
            }
            // the last thing written was a grid's opening tag: it is taken back, the finished grid with both its tags goes in here, and the closing tag that comes next is left out
            public void Grid(byte[] data, string label)
            {
                Tell(); var tag = System.Text.Encoding.UTF8.GetBytes("<" + label + "Deflate>"); if (skip != null || now.n < tag.Length || !new ReadOnlySpan<byte>(now.at + now.n - tag.Length, tag.Length).SequenceEqual(tag)) throw new IOException("the start of a grid's text isn't where it was expected"); now.n -= tag.Length;
                Hand(now); now = Fresh(); Hand(new Block { grid = Task.Run(() => Pack(data, label)) }); skip = System.Text.Encoding.UTF8.GetBytes("</" + label + "Deflate>"); skipped = 0; grids++;
            }
            public override void Flush() => Tell();
            protected override void Dispose(bool disposing)
            {
                if (closed) { base.Dispose(disposing); return; } closed = true; double t = clock.Elapsed.TotalMilliseconds; Hand(now); lock (gate) { ended = true; Monitor.PulseAll(gate); } writer.Join(); foreach (var p in spare) NativeMemory.Free((void*)p); spare.Clear(); if (ReferenceEquals(cur, this)) cur = null;
                lastMs = clock.Elapsed.TotalMilliseconds; lastWaitMs = lastMs - t; lastWriteMs = writeMs; lastPackMs = packMs; lastMb = bytes / 1048576.0; lastGrids = grids; saves++; SaveBehind.grids += grids; base.Dispose(disposing); if (error == null && skip != null) error = new IOException("a grid's text has no end"); lastError = error == null ? "" : error.GetType().Name + ": " + error.Message; Tell();
            }
            public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => !closed; public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException(); public override void SetLength(long value) => throw new NotSupportedException();
        }

        // DataExposeUtility.LookByteArray's text: packed, or as it is if packing doesn't make it smaller; in lines of 100 letters
        static Packed Pack(byte[] data, string label)
        {
            var w = Stopwatch.StartNew(); var z = CompressUtility.Compress(data); bool deflated = z.Length < data.Length; var from = deflated ? z : data; string name = deflated ? label + "Deflate" : label; var nl = System.Text.Encoding.UTF8.GetBytes(Environment.NewLine); byte[] a = System.Text.Encoding.UTF8.GetBytes("<" + name + ">"), b = System.Text.Encoding.UTF8.GetBytes("</" + name + ">");
            int letters = (from.Length + 2) / 3 * 4, breaks = letters == 0 ? 0 : (letters - 1) / 100; var text = new byte[a.Length + b.Length + letters + (breaks + 2) * nl.Length]; int at = 0; void Put(byte[] x) { x.CopyTo(text, at); at += x.Length; }
            Put(a); Put(nl); for (int i = 0; i < from.Length; i += 75) { if (i > 0) Put(nl); System.Buffers.Text.Base64.EncodeToUtf8(new ReadOnlySpan<byte>(from, i, Math.Min(75, from.Length - i)), new Span<byte>(text, at, text.Length - at), out _, out int n); at += n; } Put(nl); Put(b); if (at != text.Length) throw new InvalidOperationException("a grid's text came out " + at + " letters long instead of " + text.Length); return new Packed { text = text, deflated = deflated, ms = w.Elapsed.TotalMilliseconds };
        }

        static Stream Open(string path, FileMode mode, FileAccess access, FileShare share, string root)
        {
            cur = null; if (Off || root != "savegame" || !PlaidMod.Settings.speedSaveBehind) return new FileStream(path, mode, access, share); return cur = new BehindStream(path, mode, access, share);
        }
        static bool others; static int looked = -1;
        static bool Others() { int s = (int)saves; if (looked != s) { looked = s; others = new[] { AccessTools.Method(typeof(DataExposeUtility), nameof(DataExposeUtility.LookByteArray)), AccessTools.Method(typeof(DataExposeUtility), nameof(DataExposeUtility.AddLineBreaksToLongString)), AccessTools.Method(typeof(CompressUtility), nameof(CompressUtility.Compress), new[] { typeof(byte[]) }), AccessTools.Method(typeof(ScribeSaver), nameof(ScribeSaver.WriteElement)) }.Any(Optimizations.OthersPatch); } return others; }

        [HarmonyPatch(typeof(ScribeSaver), nameof(ScribeSaver.InitSaving))]
        static class Patch_Open
        {
            static bool Prepare() => PlaidMod.Settings.speedSaveBehind;
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var l = code.ToList(); var at = l.Where(c => c.opcode == OpCodes.Newobj && c.operand is ConstructorInfo k && k.DeclaringType == typeof(FileStream) && k.GetParameters().Length == 4).ToList();
                if (at.Count != 1 || AccessTools.Field(typeof(ScribeSaver), "saveStream").FieldType != typeof(Stream)) { Log.Warning("[Gone to Plaid] Saving looks different in this version of the game; left as it is."); return l; }
                int i = l.IndexOf(at[0]); l[i].opcode = OpCodes.Call; l[i].operand = AccessTools.Method(typeof(SaveBehind), nameof(Open)); l.Insert(i, new CodeInstruction(OpCodes.Ldarg_2)); return l;
            }
        }
        [HarmonyPatch(typeof(DataExposeUtility), nameof(DataExposeUtility.LookByteArray))]
        static class Patch_Grid
        {
            static bool Prepare() => PlaidMod.Settings.speedSaveBehind;
            [HarmonyPriority(Priority.Last)]
            static bool Prefix(ref byte[] arr, string label, bool __runOriginal)
            {
                var s = cur; if (s == null || !__runOriginal || Scribe.mode != LoadSaveMode.Saving || arr == null || arr.Length < 2048 || Scribe.saver.writer == null || !ReferenceEquals(Scribe.saver.saveStream, s) || Others() || !Plain(label)) return true;
                var v = Scribe.saver; try { var w = v.writer; w.Flush(); s.Room(4096); w.WriteStartElement(label + "Deflate"); w.WriteRaw(""); w.Flush(); s.Grid(arr, label); w.WriteEndElement(); } catch { v.anyInternalException = true; throw; } return false;
            }
        }
        static bool Plain(string s) { if (string.IsNullOrEmpty(s) || s.Length > 200 || !(s[0] < 128 && char.IsLetter(s[0]))) return false; foreach (char c in s) if (c >= 128 || !char.IsLetterOrDigit(c) && c != '_') return false; return true; }
        public static string Describe() => saves == 0 ? "" : $"last save: {lastMb:0.0} MB in {lastMs:0} ms, {lastWaitMs:0} of them waiting at the end for the file (writing took {lastWriteMs:0} ms on another thread, packing {lastGrids} grids {lastPackMs:0} ms on others){(lastError != "" ? "; error: " + lastError : "")}";
    }
}
