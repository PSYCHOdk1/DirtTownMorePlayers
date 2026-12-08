using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DirtTownMorePlayers
{
    public enum PatchState { NotRunning, NoAccess, WrongVersion, Ready }

    /// One byte in the game's code that holds a player count.
    /// Pattern is the exact bytes expected around it (null = the value byte itself).
    public sealed class Site
    {
        public string Name;
        public long Rva;
        public byte?[] Pattern;
        public int ValueAt;
        public int Bias;   // stored byte = players + Bias
    }

    public sealed class Section
    {
        public string Name;
        public long Rva;
        public int Size;
        public int RawAt;
        public int RawSize;
    }

    /// Finds and patches the 4-player limit in a running dirttown.exe.
    ///
    /// Nothing is hard-coded to one game build: the three sites are found from the
    /// host's "turned away" log message, so small game updates keep working.
    ///   log  : mov edx, N ; lea rcx, [msg]       -> the number printed in the log
    ///   text : mov dword [reg+8], -1 ; mov edx, N -> the number sent to the joiner
    ///   cap  : cmp r8d, N-1 ; jg <turn away>      -> the actual limit
    public sealed class GamePatch : IDisposable
    {
        public const int Normal = 4, Min = 4, Max = 8;
        public const string ProcessName = "dirttown";

        // Prefix only, so it matches both 0.1.0 (which had more text after it) and later builds.
        const string RefusalLog = "net: a joiner is turned away, the session holds %d players";

        Process proc;
        IntPtr handle;
        long exeBase;
        Site[] sites;
        public string How { get; private set; } = "-";
        public int CurrentMax { get; private set; }
        public int Pid { get { return proc == null ? 0 : proc.Id; } }

        public PatchState Refresh()
        {
            if (proc != null)
            {
                bool exited;
                try { exited = proc.HasExited; } catch { exited = true; }
                if (exited) Detach();
            }
            if (proc == null)
            {
                var all = Process.GetProcessesByName(ProcessName);
                if (all.Length == 0) { CurrentMax = 0; return PatchState.NotRunning; }
                var p = all[0];
                foreach (var other in all.Skip(1)) other.Dispose();

                var h = Native.OpenProcess(Native.PROCESS_VM_OPERATION | Native.PROCESS_VM_READ |
                                           Native.PROCESS_VM_WRITE | Native.PROCESS_QUERY_INFORMATION, false, p.Id);
                if (h == IntPtr.Zero) { p.Dispose(); return PatchState.NoAccess; }
                long b;
                try { b = p.MainModule.BaseAddress.ToInt64(); }
                catch { Native.CloseHandle(h); p.Dispose(); return PatchState.NoAccess; }
                proc = p; handle = h; exeBase = b; sites = null;
            }
            if (sites == null)
            {
                string how;
                sites = Find((rva, n) => ReadBytes(exeBase + rva, n), out how);
                How = how;
            }
            var vals = sites == null ? null : ReadValues(sites, (rva, n) => ReadBytes(exeBase + rva, n));
            if (vals == null) { CurrentMax = 0; sites = null; return PatchState.WrongVersion; }
            CurrentMax = vals[0] - sites[0].Bias;
            return PatchState.Ready;
        }

        /// Reads the value bytes, or null if any site no longer looks like it should.
        static int[] ReadValues(Site[] s, Func<long, int, byte[]> read)
        {
            var vals = new int[s.Length];
            for (int i = 0; i < s.Length; i++)
            {
                var got = read(s[i].Rva, s[i].Pattern.Length);
                if (got == null) return null;
                for (int k = 0; k < got.Length; k++)
                    if (s[i].Pattern[k].HasValue && got[k] != s[i].Pattern[k].Value) return null;
                vals[i] = got[s[i].ValueAt];
            }
            int players = vals[0] - s[0].Bias;
            if (players < 1 || players > 127) return null;
            return vals;
        }

        static Site[] Find(Func<long, int, byte[]> read, out string how)
        {
            try
            {
                var s = Locate(read);
                how = s == null ? "not found" : "found by search";
                return s;
            }
            catch (Exception e) { how = "search failed: " + e.Message; return null; }
        }

        static Site[] Locate(Func<long, int, byte[]> read)
        {
            var secs = Sections(read);
            if (secs == null) return null;
            var textSec = secs.FirstOrDefault(x => x.Name == ".text");
            var rdataSec = secs.FirstOrDefault(x => x.Name == ".rdata");
            if (textSec == null || rdataSec == null) return null;
            var text = ReadChunked(read, textSec.Rva, textSec.Size);
            var rdata = ReadChunked(read, rdataSec.Rva, rdataSec.Size);
            if (text == null || rdata == null) return null;

            // 1. every place the refusal message starts (must begin a string: previous byte is 0)
            var key = Encoding.ASCII.GetBytes(RefusalLog);
            var strRvas = new HashSet<long>();
            for (int at = IndexOf(rdata, key, 0); at >= 0; at = IndexOf(rdata, key, at + 1))
                if (at == 0 || rdata[at - 1] == 0) strRvas.Add(rdataSec.Rva + at);
            if (strRvas.Count == 0) return null;

            // 2. log site: BA xx 00 00 00 | 48 8D 0D rel32 -> the message
            int log = -1;
            for (int i = 0; i + 12 <= text.Length; i++)
            {
                if (text[i] != 0xBA || text[i + 2] != 0 || text[i + 3] != 0 || text[i + 4] != 0) continue;
                if (text[i + 5] != 0x48 || text[i + 6] != 0x8D || text[i + 7] != 0x0D) continue;
                long target = textSec.Rva + i + 12 + BitConverter.ToInt32(text, i + 8);
                if (!strRvas.Contains(target)) continue;
                if (log >= 0) return null;   // more than one: don't guess
                log = i;
            }
            if (log < 0) return null;

            // 3. text site, just after it: C7 4x 08 FF FF FF FF | ... | BA xx 00 00 00
            //    Up to the December 7 2026 build the mov edx comes right after the C7.
            //    The December 8 staging build puts other code between them, so allow a
            //    small gap, but then the number must equal the log site's (so it's the same count).
            int msg, movEdx;
            var found = FindText(text, log, 0, -1, out msg, out movEdx);
            if (found == null) found = FindText(text, log, 16, text[log + 1], out msg, out movEdx);
            if (found != true) return null;   // none, or more than one: don't guess

            // 4. cap site: the only jg (0F 8F rel32) into the log site, right after cmp reg, imm8
            int jg = -1;
            for (int k = 4; k + 6 <= text.Length; k++)
            {
                if (text[k] != 0x0F || text[k + 1] != 0x8F) continue;
                if (k + 6 + BitConverter.ToInt32(text, k + 2) != log) continue;
                if (jg >= 0) return null;
                jg = k;
            }
            if (jg < 0) return null;
            if (text[jg - 3] != 0x83 || (text[jg - 2] & 0xF8) != 0xF8) return null;   // cmp r32, imm8
            int cmp = text[jg - 4] == 0x41 ? jg - 4 : jg - 3;                         // optional REX.B

            return new[]
            {
                MakeSite("cap",  textSec.Rva, text, cmp, jg + 6 - cmp, jg - 1 - cmp, -1),
                MakeSite("log",  textSec.Rva, text, log, 12, 1, 0),
                MakeSite("text", textSec.Rva, text, msg, movEdx + 5 - msg, movEdx + 1 - msg, 0),
            };
        }

        /// Looks for C7 4x 08 FF FF FF FF (mov dword [reg+8], -1) within 96 bytes after the log site,
        /// followed within maxGap bytes by BA xx 00 00 00 (mov edx, xx).
        /// mustEqual: the value xx must have, or -1 for any.
        /// Returns true (exactly one: msg = the C7, movEdx = the BA), false (more than one), or null (none).
        static bool? FindText(byte[] text, int log, int maxGap, int mustEqual, out int msg, out int movEdx)
        {
            msg = -1; movEdx = -1;
            for (int j = log + 12; j < log + 96 && j + 12 <= text.Length; j++)
            {
                if (text[j] != 0xC7 || (text[j + 1] & 0xF8) != 0x40 || text[j + 2] != 0x08) continue;
                if (text[j + 3] != 0xFF || text[j + 4] != 0xFF || text[j + 5] != 0xFF || text[j + 6] != 0xFF) continue;
                for (int k = j + 7; k <= j + 7 + maxGap && k + 5 <= text.Length; k++)
                {
                    if (text[k] != 0xBA || text[k + 2] != 0 || text[k + 3] != 0 || text[k + 4] != 0) continue;
                    if (mustEqual >= 0 && text[k + 1] != mustEqual) continue;
                    if (msg >= 0) return false;
                    msg = j; movEdx = k;
                    break;
                }
            }
            return msg >= 0 ? (bool?)true : null;
        }

        static Site MakeSite(string name, long secRva, byte[] sec, int at, int len, int valueAt, int bias)
        {
            var pat = new byte?[len];
            for (int i = 0; i < len; i++) pat[i] = i == valueAt ? (byte?)null : sec[at + i];
            return new Site { Name = name, Rva = secRva + at, Pattern = pat, ValueAt = valueAt, Bias = bias };
        }

        static List<Section> Sections(Func<long, int, byte[]> read)
        {
            var dos = read(0, 64);
            if (dos == null || dos[0] != 'M' || dos[1] != 'Z') return null;
            int pe = BitConverter.ToInt32(dos, 60);
            var hdr = read(pe, 24);
            if (hdr == null || BitConverter.ToUInt32(hdr, 0) != 0x4550) return null;
            int count = BitConverter.ToUInt16(hdr, 6);
            int optSize = BitConverter.ToUInt16(hdr, 20);
            var table = read(pe + 24 + optSize, count * 40);
            if (table == null) return null;
            var list = new List<Section>();
            for (int i = 0; i < count; i++)
            {
                int o = i * 40;
                list.Add(new Section
                {
                    Name = Encoding.ASCII.GetString(table, o, 8).TrimEnd('\0'),
                    Size = BitConverter.ToInt32(table, o + 8),
                    Rva = BitConverter.ToUInt32(table, o + 12),
                    RawSize = BitConverter.ToInt32(table, o + 16),
                    RawAt = BitConverter.ToInt32(table, o + 20),
                });
            }
            return list;
        }

        static byte[] ReadChunked(Func<long, int, byte[]> read, long rva, int size)
        {
            var all = new byte[size];
            const int chunk = 1 << 20;
            for (int off = 0; off < size; off += chunk)
            {
                int n = Math.Min(chunk, size - off);
                var part = read(rva + off, n);
                if (part == null) return null;
                Buffer.BlockCopy(part, 0, all, off, n);
            }
            return all;
        }

        static int IndexOf(byte[] hay, byte[] needle, int from)
        {
            for (int i = from; i + needle.Length <= hay.Length; i++)
            {
                if (hay[i] != needle[0]) continue;
                int k = 1;
                while (k < needle.Length && hay[i + k] == needle[k]) k++;
                if (k == needle.Length) return i;
            }
            return -1;
        }

        /// Writes the player count into the running game. Returns (ok, message).
        public Tuple<bool, string> Apply(int players)
        {
            if (players < 2 || players > Max)
                return Tuple.Create(false, string.Format("Pick {0} to {1} players.", 2, Max));
            if (Refresh() != PatchState.Ready)
                return Tuple.Create(false, "Dirt Town isn't running, or this version isn't supported.");

            foreach (var s in sites)
            {
                var addr = new IntPtr(exeBase + s.Rva + s.ValueAt);
                var b = new[] { (byte)(players + s.Bias) };
                if (!Write(addr, b))
                    return Tuple.Create(false, "Writing to the game failed (" + s.Name + ").");
            }
            Native.FlushInstructionCache(handle, IntPtr.Zero, UIntPtr.Zero);

            Refresh();
            if (CurrentMax != players) return Tuple.Create(false, "The change didn't stick.");
            return Tuple.Create(true, players == Normal
                ? "Back to the normal 4 players."
                : string.Format("Hosting now allows {0} players.", players));
        }

        bool Write(IntPtr addr, byte[] b)
        {
            IntPtr done;
            return Native.WriteProcessMemory(handle, addr, b, (IntPtr)b.Length, out done) && done == (IntPtr)b.Length;
        }

        public string Describe()
        {
            if (proc == null || sites == null) return "-";
            return How + ": " + string.Join(", ", sites.Select(s =>
            {
                var got = ReadBytes(exeBase + s.Rva, s.Pattern.Length);
                return got == null ? s.Name + "=unreadable" : string.Format("{0}@{1:X}={2}", s.Name, s.Rva, got[s.ValueAt]);
            }));
        }

        byte[] ReadBytes(long addr, int n)
        {
            var buf = new byte[n];
            IntPtr got;
            if (!Native.ReadProcessMemory(handle, (IntPtr)addr, buf, (IntPtr)n, out got) || got != (IntPtr)n) return null;
            return buf;
        }

        /// Checks a dirttown.exe on disk without running it (for --scan).
        public static string ScanFile(string path)
        {
            var file = File.ReadAllBytes(path);
            Func<long, int, byte[]> rawRead = (off, n) =>
            {
                if (off < 0 || off + n > file.Length) return null;
                var b = new byte[n]; Buffer.BlockCopy(file, (int)off, b, 0, n); return b;
            };
            var secs = Sections(rawRead);
            if (secs == null) return "not an exe";
            int headerEnd = secs.Where(x => x.RawSize > 0).Min(x => x.RawAt);   // .bss has RawAt 0
            Func<long, int, byte[]> readRva = (rva, n) =>
            {
                if (rva + n <= headerEnd) return rawRead(rva, n);
                var s = secs.FirstOrDefault(x => rva >= x.Rva && rva + n <= x.Rva + Math.Max(x.Size, x.RawSize));
                if (s == null) return null;
                long off = s.RawAt + (rva - s.Rva);
                var b = new byte[n];
                long avail = Math.Max(0, Math.Min(n, s.RawAt + s.RawSize - off));
                if (avail > 0) Buffer.BlockCopy(file, (int)off, b, 0, (int)avail);
                return b;
            };
            string how;
            var found = Find(readRva, out how);
            if (found == null) return "not found: this build isn't supported (" + how + ")";
            var vals = ReadValues(found, readRva);
            if (vals == null) return "found, but the values look wrong";
            return how + ": " + string.Join(", ", found.Select((s, i) =>
                string.Format("{0}@{1:X}={2}", s.Name, s.Rva, vals[i]))) +
                string.Format("  -> {0} players", vals[0] - found[0].Bias);
        }

        void Detach()
        {
            if (handle != IntPtr.Zero) Native.CloseHandle(handle);
            handle = IntPtr.Zero;
            if (proc != null) proc.Dispose();
            proc = null;
            sites = null;
            How = "-";
            CurrentMax = 0;
        }

        public void Dispose() { Detach(); }
    }

    static class Native
    {
        public const int PROCESS_VM_OPERATION = 0x0008, PROCESS_VM_READ = 0x0010,
                         PROCESS_VM_WRITE = 0x0020, PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
        [DllImport("kernel32.dll")]
        public static extern bool FlushInstructionCache(IntPtr h, IntPtr addr, UIntPtr size);
        [DllImport("kernel32.dll")]
        public static extern bool AttachConsole(int pid);
    }
}
