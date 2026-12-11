// SPDX-License-Identifier: GPL-3.0-or-later
// Vespera Launcher, adapted from larp-dilih and the DILIH launcher.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Vespera Launcher")]
[assembly: AssemblyProduct("Vespera")]
[assembly: AssemblyDescription("Lanzador portable de Vespera")]
[assembly: AssemblyCompany("JonathanMXO")]
[assembly: AssemblyCopyright("JonathanMXO · GPL-3.0-or-later")]
[assembly: AssemblyVersion("1.2.4.0")]
[assembly: AssemblyFileVersion("1.2.4.0")]

namespace Larp
{
    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }

    // What the PC has, for the low-RAM / small-card warning and the Low-end preset.
    static class Machine
    {
        [StructLayout(LayoutKind.Sequential)]
        class MemoryStatus { public uint Length = 64, Load; public ulong Total, Avail, PageTotal, PageAvail, VirtualTotal, VirtualAvail, Extended; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatus m);

        // Installed RAM as Windows counts it, in GB (0: not told).
        public static double RamGB()
        {
            MemoryStatus m = new MemoryStatus();
            return GlobalMemoryStatusEx(m) ? m.Total / 1073741824.0 : 0;
        }

        // The card with the most memory of its own: its name and GB, from its driver's registry key (null: none found).
        public static string Card(out double gb)
        {
            gb = 0;
            string name = null;
            try
            {
                using (Microsoft.Win32.RegistryKey cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    foreach (string sub in cls == null ? new string[0] : cls.GetSubKeyNames())
                    {
                        Microsoft.Win32.RegistryKey k;
                        try { k = cls.OpenSubKey(sub); } catch (System.Security.SecurityException) { continue; }
                        if (k == null) continue;
                        using (k)
                        {
                            object q = k.GetValue("HardwareInformation.qwMemorySize"), d = k.GetValue("HardwareInformation.MemorySize");
                            double bytes = q is long ? (long)q : d is int ? (uint)(int)d : d is byte[] && ((byte[])d).Length >= 4 ? BitConverter.ToUInt32((byte[])d, 0) : 0;
                            if (bytes / 1073741824.0 > gb) { gb = bytes / 1073741824.0; name = (k.GetValue("DriverDesc") ?? "").ToString(); }
                        }
                    }
            }
            catch (Exception) { }
            return name;
        }

        // A plain warning when the PC has less than larp needs to run well ("" when it has enough). Measured on the
        // pans at Jason's house (feat/larp-lowend, 2026-12-05, 1440p DLSS Quality): larp's working set 15-17 GB (22 GB
        // committed), 9.2-9.5 GB of the card's own memory in use.
        public static string Warning()
        {
            double ram = RamGB(), vram;
            string card = Card(out vram);
            if (!RayTracing(card)) return NoRayTracing;   // before the memory: without it the picture itself is wrong
            List<string> low = new List<string>();
            if (ram > 0 && ram < 20) low.Add(L.F("{0:0} GB de RAM", ram));
            if (card != null && vram > 0 && vram < 10) low.Add(L.F("una GPU con {0:0} GB de VRAM", vram));
            if (low.Count == 0) return "";
            return L.F("Este equipo tiene {0}. Si hay tirones, usa el perfil ligero (Avanzado) y cierra los programas que usen mucha memoria.", string.Join(L.T(" y "), low.ToArray()));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Performance { public uint Size; public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize; public uint Handles, Processes, Threads; }
        [DllImport("psapi.dll")] static extern bool GetPerformanceInfo(out Performance p, uint size);

        // The system's commit limit (RAM plus the page files), in GB (0: not told). Measured on the 6 GB card's PC
        // (2026-12-10, 16 GB of RAM): the game's run committed 28.8 GB of the system's 35.2.
        public static double CommitLimitGB()
        {
            Performance p;
            if (!GetPerformanceInfo(out p, (uint)Marshal.SizeOf(typeof(Performance)))) return 0;
            return (double)p.CommitLimit.ToUInt64() * p.PageSize.ToUInt64() / 1073741824.0;
        }

        // What a run needs of RAM and page file together, in GB.
        public const double CommitNeeded = 36;

        // Free space on the drive of `path`, in GB (-1: not told).
        public static double FreeGB(string path)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace / 1073741824.0; }
            catch (Exception) { return -1; }
        }

        // The frame generation the card has (the runtime picks DLSS where it can, else FSR: crates\larp-gpu\src\
        // dlssfg.rs chosen): "dlss" on an RTX 40 or 50 (up to 2x and 4x generated to one), "fsr" on another card
        // with 4 GB or more (2x), null on none.
        public static string FrameGeneration(string card, double vram, out int most)
        {
            return FrameGeneration(card, vram, false, out most);
        }

        // As above; `mfg`: MFG Unlocker is on, which gives an RTX 20 or 30 DLSS frame generation (2x).
        public static string FrameGeneration(string card, double vram, bool mfg, out int most)
        {
            most = 0;
            if (card == null) return null;
            if (mfg && MfgHelps(card)) { most = 2; return "dlss"; }
            System.Text.RegularExpressions.Match rtx = System.Text.RegularExpressions.Regex.Match(card, @"RTX\s*(?:PRO\s*)?([4-9])0[5-9]0", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (rtx.Success) { most = rtx.Groups[1].Value == "4" ? 2 : 4; return "dlss"; }
            if (vram >= 4) { most = 2; return "fsr"; }
            return null;
        }

        // Whether the card has the ray tracing the runtime needs (DXR tier 1.1: crates\larp-gpu\src\host.rs turns it
        // off below it, and indirectly lit places are then dark): false for the cards known to lack it (a GeForce
        // GTX, GT or MX, a Quadro other than an RTX, an RX 400/500/5000 or Vega, Intel's UHD, HD and Iris), true for
        // the others and when no card was found. Seen: a GTX 1660 Ti's run (2026-12-10) at DXR tier 1.0.
        public static bool RayTracing(string card)
        {
            if (card == null) return true;
            string c = card.ToUpperInvariant();
            return !System.Text.RegularExpressions.Regex.IsMatch(c,
                @"\bGTX\b|GEFORCE\s+(GT|MX)\s*\d|\bRX\s*[45]\d0\b|\bRX\s*5\d{3}\b|\bVEGA\b|INTEL.*\b(UHD|HD GRAPHICS|IRIS)\b")
                && !(c.Contains("QUADRO") && !c.Contains("RTX"));
        }

        public static string NoRayTracing
        {
            get { return L.T("Tu tarjeta no tiene el trazado de rayos que Vespera necesita (DXR 1.1): los interiores se verán oscuros y faltarán efectos. Hace falta una NVIDIA RTX, una AMD RX 6000 o una Intel Arc, o más nueva."); }
        }

        public static bool Nvidia(string card) { return card != null && card.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0; }

        // Whether MFG Unlocker (bin\mfg\MFGUnlocker.dll, in the package) gives this card DLSS frame generation it
        // lacks: an RTX 20 or 30 (desktop or laptop). An RTX 40 or 50 has it already; other cards cannot run it.
        public static bool MfgHelps(string card)
        {
            return card != null && System.Text.RegularExpressions.Regex.IsMatch(card, @"RTX\s*[23]0[5-9]0",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // MFG Unlocker's DLL beside the runtime (bin\mfg), or null.
        public static string MfgDll(string runtime)
        {
            if (runtime == null) return null;
            string path = Path.Combine(Path.Combine(Path.GetDirectoryName(runtime), "mfg"), "MFGUnlocker.dll");
            return File.Exists(path) ? path : null;
        }

        // The MiB of NVIDIA's shader heap the driver's profiles give `exe`, from `nv-profile`'s report (`output`):
        // 0 when it is the driver's 512 MiB (no profile, or one without it), -1 when the report does not name `exe`.
        public static int HeapMB(string output, string exe)
        {
            foreach (string line in (output ?? "").Split('\n'))
            {
                if (!line.StartsWith(exe + ":", StringComparison.OrdinalIgnoreCase)) continue;
                System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(line, @"shader heap (\d+) MiB");
                return m.Success ? int.Parse(m.Groups[1].Value) : 0;
            }
            return -1;
        }

        // The heap the runtime at `runtime` gets now (HeapMB; -1 when it cannot be told): its `nv-profile` report,
        // which reads the driver's profiles without administrator rights.
        public static int HeapMB(string runtime)
        {
            try
            {
                ProcessStartInfo i = new ProcessStartInfo(runtime, "nv-profile") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                using (Process p = Process.Start(i))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(10000) || p.ExitCode != 0) return -1;
                    return HeapMB(output, Path.GetFileName(runtime));
                }
            }
            catch (Exception) { return -1; }
        }

        // The heap the runtime's start asks for (apps\larp\src\advisor.rs warns below it) and the one set here.
        public const int HeapEnough = 1024, HeapSet = 2048;

        // Sets NVIDIA's shader heap to HeapSet MiB for the runtime (Windows asks for administrator rights), after
        // asking. Returns whether it started; `done` is called on `owner`'s thread with what happened (also when the
        // runtime is not found, then before this returns false; not when the player says no).
        public static bool ReserveHeap(Form owner, Action<string> done)
        {
            string runtime = Settings.LarpExe();
            if (runtime == null) { done(L.T("No se encontró el ejecutable de Vespera.")); return false; }
            if (MessageBox.Show(owner, L.T("¿Quieres reservar 2048 MiB para los shaders del controlador NVIDIA? Windows pedirá permisos de administrador."),
                L.T("Memoria para shaders"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string result;
                try
                {
                    var start = new ProcessStartInfo(runtime, "nv-profile --mb " + HeapSet) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                    using (Process child = Process.Start(start))
                    {
                        child.WaitForExit();
                        result = child.ExitCode == 0 ? L.T("Memoria NVIDIA reservada: 2048 MiB. Se aplica la próxima vez que inicies el juego.")
                            : L.T("Código de salida de nv-profile: ") + child.ExitCode;
                    }
                }
                catch (System.ComponentModel.Win32Exception e) { result = e.Message; }
                try { owner.BeginInvoke((MethodInvoker)delegate { done(result); }); }
                catch (InvalidOperationException) { }
            });
            return true;
        }
    }

    // Settings for this PC, set by themselves (DILIH's launcher, 3ad4fec76 and d8464af6e; its recommended-settings
    // rules, eca53c52e and 4caeda24b, for larp's lists): at the first start and whenever the card, the monitor, the
    // RAM or the processor changed. Only settings nobody chose are set: never set, or still the value set here
    // (kept in "auto_values"); what the player picked in the lists stays, also on new hardware. Never 4K.
    static class Recommended
    {
        // (list key, value) for this PC, and what it is: card, memory, threads, monitor.
        public static List<KeyValuePair<string, string>> For(out string pc)
        {
            double vram, ram = Machine.RamGB();
            string card = Machine.Card(out vram);
            int threads = Environment.ProcessorCount;
            pc = (card != null ? string.Format("{0} ({1:0} GB)", card, vram) : L.T("GPU sin detectar")) + L.F(", {0:0} GB de RAM, {1} hilos", Math.Ceiling(ram), threads);
            return For(card, vram, ram, threads, Screen.PrimaryScreen.Bounds.Height);
        }

        // The rules, for a card (null: none found) with `vram` GB, `ram` GB, `threads` and a monitor `height` lines tall.
        public static List<KeyValuePair<string, string>> For(string card, double vram, double ram, int threads, int height)
        {
            bool small = card != null && vram > 0 && vram < 10;
            List<KeyValuePair<string, string>> picks = new List<KeyValuePair<string, string>>();
            Action<string, string> pick = delegate(string k, string v) { picks.Add(new KeyValuePair<string, string>(k, v)); };
            // Under 10 GB of card memory: the Series S profile and 1080p, the lightest on memory (DILIH's rule);
            // a monitor under 1440 lines, or a card not found, gets 1080p too. Otherwise 1440p.
            if (small) pick("console", "series-s");
            pick("resolution", small || card == null || (height > 0 && height < 1440) ? "1920x1080" : "2560x1440");
            if (card != null)
            {
                pick("upscaler", card.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ? "dlss" : "fsr");
                // Under 10 GB: Performance; 10 to 19 GB: Balanced; 20 GB and more: Quality.
                pick("upscaler_mode", small ? "performance" : vram >= 19.5 ? "quality" : "balanced");
            }
            if (small) pick("textures", "1 level down");
            // Frame generation only for a game that already renders a steady 30 (eca53c52e): off.
            pick("framegen", "off");
            pick("fps", Fps(ram, threads));
            return picks;
        }

        // The FPS limit a PC holds steadily: 60 needs the memory and the threads for it (DILIH: 30 GB of RAM and
        // 12 threads); else 30. Frame generation doubles what is shown, so a limit the PC cannot hold is never set.
        public static string Fps(double ram, int threads) { return ram >= 30 && threads >= 12 ? "60" : "30"; }

        // What the settings depend on: when it changes (a new card, more RAM), they are set again.
        public static string Signature()
        {
            double vram;
            string card = Machine.Card(out vram);
            return string.Format("{0}|{1:0.#}|{2}|{3:0}|{4}", card, vram, Screen.PrimaryScreen.Bounds.Height, Math.Ceiling(Machine.RamGB()), Environment.ProcessorCount);
        }

        static Dictionary<string, string> AutoValues(Store store)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string part in store.Get("auto_values", "").Split(','))
            {
                int c = part.IndexOf(':');
                if (c > 0) d[part.Substring(0, c)] = part.Substring(c + 1);
            }
            return d;
        }

        // On a new PC (or the first start): sets the recommendations nobody chose; the status line's text, or null
        // when nothing changed.
        public static string ApplyIfNew(Store store)
        {
            string signature = Signature();
            if (store.Get("hw_signature", "") == signature) return null;
            store.Set("hw_signature", signature);
            string pc;
            List<KeyValuePair<string, string>> picks = For(out pc);
            Dictionary<string, string> auto = AutoValues(store);
            int set = 0, kept = 0;
            foreach (KeyValuePair<string, string> p in picks)
            {
                string was;
                bool free = !store.Has(p.Key) || (auto.TryGetValue(p.Key, out was) && was == store.Get(p.Key, ""));
                if (!free) { if (store.Get(p.Key, "") != p.Value) kept++; continue; }
                if (store.Get(p.Key, "") != p.Value) set++;
                store.Set(p.Key, p.Value);
                auto[p.Key] = p.Value;
            }
            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, string> p in auto) parts.Add(p.Key + ":" + p.Value);
            parts.Sort(StringComparer.Ordinal);
            store.Set("auto_values", string.Join(",", parts.ToArray()));
            store.Save();
            if (set == 0) return null;
            return kept > 0 ? L.F("Ajustes aplicados para este equipo ({0}). Ajustes personales conservados: {1}.", pc, kept) : L.F("Ajustes aplicados para este equipo ({0}).", pc);
        }
    }


    // The game's settings.ini in its data folder: the file larp reads at every start and its F10 menu changes
    // (crates\larp-hle\src\settings\file.rs: `key = value` lines, `;` or `#` comments, [section] headers).
    // The launcher's rows with an Ini key are read from it and written to it, so a change made in the game
    // shows here and one made here can be changed again in the game.
    static class GameIni
    {
        // A line's key and value, or null if it is not a `key = value` line.
        static string[] Entry(string line)
        {
            string t = line.Trim();
            int eq = t.IndexOf('=');
            if (eq <= 0 || t[0] == ';' || t[0] == '#' || t[0] == '[') return null;
            string v = t.Substring(eq + 1);
            int c = v.IndexOfAny(new char[] { ';', '#' });
            return new string[] { t.Substring(0, eq).Trim(), (c < 0 ? v : v.Substring(0, c)).Trim() };
        }

        public static Dictionary<string, string> Read(string file)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            try
            {
                foreach (string line in File.ReadAllLines(file))
                {
                    string[] e = Entry(line);
                    if (e != null) d[e[0]] = e[1];
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return d;
        }

        // Each of `set` in place of its key's last line (a key the file lacks: under [picture]); every other
        // line stays. Nothing is written when nothing changes.
        public static void Write(string file, Dictionary<string, string> set)
        {
            try
            {
                List<string> lines = File.Exists(file) ? new List<string>(File.ReadAllLines(file)) : new List<string>();
                bool changed = false;
                foreach (KeyValuePair<string, string> p in set)
                {
                    string key = p.Key;
                    int at = lines.FindLastIndex(l => { string[] e = Entry(l); return e != null && e[0] == key; });
                    if (at >= 0 && Entry(lines[at])[1] == p.Value) continue;
                    if (at >= 0)
                    {
                        string original = lines[at];
                        int comment = original.IndexOfAny(new char[] { ';', '#' });
                        lines[at] = key + " = " + p.Value + (comment < 0 ? "" : " " + original.Substring(comment));
                    }
                    else
                    {
                        int head = lines.FindIndex(l => l.Trim() == "[picture]");
                        if (head < 0) { lines.Add("[picture]"); head = lines.Count - 1; }
                        lines.Insert(head + 1, key + " = " + p.Value);
                    }
                    changed = true;
                }
                if (!changed) return;
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllLines(file, lines.ToArray(), new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    static class Settings
    {
        // Upscaler quality's names for an output size: the share, and the render size larp makes of it
        // (crates\larp-gpu\src\dlss.rs render_size: each side to the nearest 16 pixels, not above the output).
        public static string[] QualityNames(string resolution)
        {
            return QualityNames(resolution, new string[] { "Native", "Ultra quality", "Quality", "Balanced", "Performance", "Ultra performance" });
        }

        static string[] QualityNames(string resolution, string[] labels)
        {
            string[] names = (string[])labels.Clone();
            double[] scales = { 1, 0.77, 2.0 / 3, 0.58, 0.5, 1.0 / 3 };
            for (int n = 0; n < names.Length; n++)
            {
                List<string> sides = new List<string>();
                foreach (string side in resolution.Split('x'))
                    sides.Add((Math.Max(1, Math.Min((int)Math.Floor(int.Parse(side) * scales[n] / 16 + 0.5), int.Parse(side) / 16)) * 16).ToString());
                names[n] += string.Format(" {0:0}% · {1}", scales[n] * 100, string.Join("x", sides.ToArray()));
            }
            return names;
        }

        // "21:9" or "32:9" for a size wider than 16:9 (ultrawide), null for the others.
        public static string Shape(string size)
        {
            string[] side = size.Split('x');
            double wide = double.Parse(side[0]) / double.Parse(side[1]);
            return wide <= 16.0 / 9 + 0.01 ? null : wide > 3 ? "32:9" : "21:9";
        }

        // Every row. A new one is one entry here: its group says where it is shown, Ini or Env where larp
        // reads it (launcher\tests check both against larp's source). Two values make segments, more a list,
        // unless Kind says otherwise; Notes are a line about each value in the open list, Tags a word beside it.
        public static Opt[] Options()
        {
            List<string> screens = new List<string>(), screenNames = new List<string>();
            Screen[] all = Screen.AllScreens;
            for (int n = 0; n < all.Length; n++)
            {
                Rectangle b = all[n].Bounds;
                screens.Add(all[n].DeviceName);
                screenNames.Add(L.F("{0} · {1}x{2} en ({3}, {4}){5}", n + 1, b.Width, b.Height, b.X, b.Y, all[n].Primary ? L.T(" (principal)") : ""));
            }
            // Only modes accepted by the runtime; put this monitor's native mode first when supported.
            string own = Screen.PrimaryScreen.Bounds.Width + "x" + Screen.PrimaryScreen.Bounds.Height;
            List<string> sizes = new List<string>(new string[] { "2560x1440", "3840x2160", "1920x1080", "1664x936", "1280x720", "3440x1440", "5120x1440" });
            if (sizes.Remove(own)) sizes.Insert(0, own);
            const string f10 = " También puedes cambiarlo en F10.";
            List<Opt> list = new List<Opt>();

            // ---- the main window: Game ----
            list.Add(new Opt(Group.Main, "close_on_play", "Cerrar launcher al iniciar", "on",
                new string[] { "on", "off" }, new string[] { "Sí", "No" },
                "Si lo activas, Vespera cierra el launcher al jugar y guarda el registro en logs\\play.log. Si lo dejas abierto, supervisa la sesión y puede mover la ventana a la pantalla elegida."));
            Opt resolution = new Opt(Group.Main, "resolution", "Resolución", "1920x1080", sizes.ToArray(), sizes.ToArray(),
                "En un monitor 21:9 o 32:9, elige su resolución nativa y el modo sin bordes. La interfaz queda centrada. Puedes mover el radar en Ajustes avanzados. Una salida 16:9 en ese monitor deja bandas laterales.")
                { Env = "LARP_RESOLUTION", Tags = sizes.ConvertAll(v => v != own ? Shape(v) : Shape(v) == null ? L.T("esta pantalla") : Shape(v) + ", " + L.T("esta pantalla")).ToArray() };
            list.Add(resolution);
            list.Add(new Opt(Group.Main, "window", "Modo de pantalla", "borderless",
                new string[] { "borderless", "window" },
                new string[] { "Sin bordes", "En ventana" },
                "Elige cómo se abre la ventana de GAME TITLE. El modo elegido también se aplica si cierras el launcher al jugar.")
                { Env = "LARP_DISPLAY_MODE", Sets = new string[] { "borderless", "windowed" } });
            // Only with a second display: once the game's window appears, it is moved there.
            if (all.Length > 1)
                list.Add(new Opt(Group.Main, "display", "Pantalla", Screen.PrimaryScreen.DeviceName, screens.ToArray(), screenNames.ToArray(),
                    "Elige el monitor o televisor al que el launcher moverá la ventana. Deja el launcher abierto y usa la resolución nativa de esa pantalla para ver la imagen con nitidez."));
            list.Add(new Opt(Group.Main, "hdr", "HDR", "off",
                new string[] { "off", "on" },
                new string[] { "Desactivado (SDR)", "HDR10" },
                "Activa HDR en Windows para usar HDR10. Si Windows usa SDR, la imagen se muestra en SDR. En Variables extra, HDR_PAPER_WHITE ajusta el blanco de la interfaz (80–500 nits, inicialmente 150) y HDR_MAX_NITS fija el brillo máximo.") { Env = "LARP_HDR", Sets = new string[] { null, "1" } });
            list.Add(new Opt(Group.Main, "upscaler", "Reescalado", "dlss",
                new string[] { "dlss", "fsr", "dittosr", "off" },
                new string[] { "NVIDIA DLSS", "AMD FSR", "DittoSR", "Interno" },
                "Elige cómo ampliar la imagen a la resolución de salida. DLSS requiere una NVIDIA RTX. Si eliges DLSS en una GPU AMD o Intel, Vespera usa FSR." + f10)
                { Ini = "upscaler", Notes = new string[] { "Para tarjetas NVIDIA RTX.", "FSR 4 en GPU compatibles. En las demás, FSR 3.1.", "Requiere la carpeta dittosr junto al ejecutable.", "Usa el reescalado interno desde dos tercios de la resolución de salida." } });
            string[] qualityLabels = L.All(new string[] { "Nativa", "Calidad ultra", "Calidad", "Equilibrada", "Rendimiento", "Rendimiento ultra" });
            list.Add(new Opt(Group.Main, "upscaler_mode", "Calidad de reescalado", "performance",
                new string[] { "native", "ultra quality", "quality", "balanced", "performance", "ultra performance" }, QualityNames("1920x1080", qualityLabels),
                "Cada modo muestra el porcentaje y la resolución a la que se dibuja la escena. Reducirlos alivia la carga de la GPU. Si el límite es el procesador, apenas cambiarán los FPS." + f10)
                { Ini = "upscaler_mode", NamesFor = s => QualityNames(resolution.Of(s), qualityLabels),
                  Notes = new string[] { "Resolución completa. Solo suaviza bordes.", "Entre Nativa y Calidad.", "Más detalle, con mayor carga para la GPU.", "Equilibrio entre detalle y rendimiento.", "Menor carga para la GPU.", "Máximo rendimiento con menor nitidez." } });
            list.Add(new Opt(Group.Main, "framegen", "Generación de fotogramas", "off",
                new string[] { "off", "2x", "3x", "4x", "5x", "6x" },
                new string[] { "Desactivada", "2x", "3x", "4x", "5x", "6x" },
                "Intercala fotogramas generados entre los que dibuja la GPU. Los multiplicadores disponibles dependen de la tarjeta y del generador." + f10)
                { Ini = "frame_generation" });
            list.Add(new Opt(Group.Main, "fps", "Límite de FPS", "60",
                new string[] { "30", "40", "60" },
                new string[] { "30 fps", "40 fps", "60 fps" },
                "Fija el objetivo de fotogramas por segundo y el intervalo mínimo del reloj de GAME TITLE." + f10)
                { Ini = "frame_rate", Kind = Kind.Segments });
            list.Add(new Opt(Group.Main, "raytracing", "Trazado de rayos", "auto",
                new string[] { "auto", "ultra", "high", "medium", "low", "series-s-6gb", "custom" },
                new string[] { "Auto", "Ultra", "Alto", "Medio", "Bajo", "Series S (6 GB)", "Personalizado (F10)" },
                "Ajusta las sombras del sol, de las luces locales y de los objetos en movimiento, además del detalle de la estructura de trazado (BVH). Las sombras suaves se ajustan por separado en F10." + f10)
                {
                    Inis = new string[] { "rt_directional_shadows", "rt_local_shadows", "bvh_quality", "rt_dynamic_shadows", "rt_lod_light_shadows" },
                    Presets = new string[][] {
                        new string[] { "default", "default", "default", "default", "default" },
                        new string[] { "ultra", "ultra", "ultra", "on", "on" },
                        new string[] { "high", "high", "high", "on", "on" },
                        new string[] { "medium", "medium", "medium", "default", "default" },
                        // The sun stays Medium (its Low gave blocky tiles); lamp shadows Low drew clean with the 1.2.3 shadow fixes (N12-sb-lo).
                        new string[] { "medium", "low", "low", "default", "off" },
                        new string[] { "default", "low", "low", "default", "default" },
                        null },
                    Notes = new string[] { "Usa los valores de la consola elegida.", "Máximo detalle en sombras solares y locales.", "Más detalle y carga que el nivel medio.", "Perfil medio de referencia.",
                        "Sombras solares medias, luces locales y BVH en bajo. Desactiva las sombras de luces lejanas.", "Sombras solares de Series S, luces locales y BVH en bajo.", "Conserva la combinación elegida en F10." }
                });
            list.Add(new Opt(Group.Main, "console", "Consola", "series-s",
                new string[] { "series-x", "series-s" },
                new string[] { "Xbox Series X", "Xbox Series S · ligera" },
                "Elige la consola que reconoce GAME TITLE. Series S usa ajustes más ligeros y reserva menos memoria para cargar texturas."));

            list.Add(new Opt(Group.Main, "first_person", "Primera persona", "off",
                new string[] { "off", "on" },
                new string[] { "No", "Sí" },
                "Muestra la vista del personaje a pie y al conducir. En la versión 1.0.2.1 de GAME TITLE, F7 alterna la cámara en cualquier momento." + f10) { Ini = "first_person" });

            // ---- the main window: Picture ----
            list.Add(new Opt(Group.Picture, "sharpening", "Nitidez", "off",
                new string[] { "off", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1" },
                new string[] { "Sin filtro", "0.1", "0.2", "0,3 (suave)", "0.4", "0,5 (media)", "0.6", "0.7", "0,8 (alta)", "0.9", "1.0" },
                "Realza los detalles tras el reescalado. FSR usa su propio filtro y DLSS usa NVIDIA Image Scaling. El reescalado interno de GAME TITLE prescinde de este filtro." + f10) { Ini = "upscaler_sharpening", Kind = Kind.Slider });
            list.Add(new Opt(Group.Picture, "exposure", "Exposición", "0.0",
                new string[] { "-2.0", "-1.5", "-1.0", "-0.75", "-0.5", "-0.25", "0.0", "+0.25", "+0.5", "+0.75", "+1.0", "+1.5", "+2.0" },
                new string[] { "-2.0 EV", "-1.5 EV", "-1.0 EV", "-0.75 EV", "-0.5 EV", "-0.25 EV", "0 EV", "+0.25 EV", "+0.5 EV", "+0.75 EV", "+1.0 EV", "+1.5 EV", "+2.0 EV" },
                "Ajusta el brillo de la imagen final en pasos de exposición (EV). Los valores negativos oscurecen la imagen y los positivos la aclaran." + f10) { Ini = "exposure", Kind = Kind.Slider });
            list.Add(new Opt(Group.Picture, "textures", "Detalle de texturas", "full",
                new string[] { "full", "1 level down", "2 levels down" },
                new string[] { "Completo", "−1 nivel", "−2 niveles" },
                "Si se llena la VRAM, reduce el detalle uno o dos niveles. Cada nivel reduce aproximadamente un 75 % la memoria del nivel de textura más detallado." + f10)
                { Ini = "texture_detail", Kind = Kind.Segments });

            // ---- the Advanced window ----
            list.Add(new Opt(Group.Advanced, "keyboard_driving", "Conducción con teclado (W/S)", "auto",
                new string[] { "auto", "on", "off" }, new string[] { "controls.ini", "Activada", "Desactivada" },
                "W/S aceleran y frenan, A/D giran y Espacio activa el freno de mano en el asiento del conductor. Si controls.ini define keyboard_driving, se usa el valor del archivo.")
                { Env = "LARP_KEYBOARD_DRIVING", Sets = new string[] { null, "1", "0" } });
            string[] budgets = { "auto", "1200", "1800", "2000", "2400", "2600", "2800", "3000", "3200", "4096" };
            list.Add(new Opt(Group.Advanced, "stream_budget", "Presupuesto de streaming (MB)", "auto",
                budgets, budgets, "Memoria que puede usar GAME TITLE para cargar recursos durante el juego. Auto usa 2600 MB en tarjetas de 6 GB, la mitad de la memoria en las de 8 GB, un tercio en las de 4 GB y el de la consola en las de 10 GB o más."));
            list.Add(new Opt(Group.Advanced, "heap_block", "Tamaño de bloques VRAM", "auto",
                new string[] { "auto", "8", "16", "32", "64" }, new string[] { "Auto", "8 MiB", "16 MiB", "32 MiB", "64 MiB" },
                "Tamaño de cada bloque de VRAM que Vespera reserva para texturas. Auto deja que Vespera elija el tamaño.")
                { Env = "LARP_TEXHEAP_BLOCK_MB", Sets = new string[] { null, "8", "16", "32", "64" } });
            list.Add(new Opt(Group.Advanced, "kept_mips", "Caché de mips (MiB)", "auto",
                new string[] { "auto", "128", "160", "256", "512" }, new string[] { "Auto", "128", "160", "256", "512" },
                "Memoria que Vespera puede conservar para reutilizar niveles de detalle de texturas que ya salieron de la vista.")
                { Env = "LARP_KEPT_MIPS_MB", Sets = new string[] { null, "128", "160", "256", "512" } });
            list.Add(new Opt(Group.Advanced, "audio_lock", "Bloquear memoria de audio", "auto",
                new string[] { "auto", "off", "on" }, new string[] { "Auto", "No", "Sí" },
                "Mantiene los datos de audio en la RAM para reducir las pausas que causa la paginación.")
                { Env = "LARP_AUDIO_LOCK", Sets = new string[] { null, "0", "1" } });
            list.Add(new Opt(Group.Advanced, "shadow_replace", "Sombras solares NVIDIA", "auto",
                new string[] { "auto", "0", "od", "1" }, new string[] { "Auto", "Original", "Reemplazo (-Od)", "Reemplazo (-O3)" },
                "Auto elige la variante de sombras para la arquitectura y el controlador.")
                { Env = "LARP_NVIDIA_SHADOW_REPLACE", Sets = new string[] { null, "0", "od", "1" } });
            list.Add(new Opt(Group.Advanced, "language", "Idioma", "auto",
                new string[] { "auto", "es", "en", "de", "fr", "pl", "tr", "zh-CN", "zh-TW", "pt-BR", "ru", "it" },
                new string[] { "Auto", "Español", "Inglés", "Alemán", "Francés", "Polaco", "Turco", "Chino simplificado", "Chino tradicional", "Portugués (Brasil)", "Ruso", "Italiano" },
                "Idioma del launcher, de F9, de F10 y del asesor de Vespera. El launcher lo aplica al volver a abrirlo.")
                { Env = "LARP_LANGUAGE", Sets = new string[] { null, "es", "en", "de", "fr", "pl", "tr", "zh-CN", "zh-TW", "pt-BR", "ru", "it" } });
            list.Add(new Opt(Group.Advanced, "reflex", "NVIDIA Reflex", "auto",
                new string[] { "auto", "on", "off", "boost" }, new string[] { "Auto", "Sí", "No", "Refuerzo" },
                "Control de latencia de NVIDIA. Auto conserva la selección de GAME TITLE.")
                { Env = "LARP_REFLEX", Sets = new string[] { null, "on", "off", "boost" } });
            list.Add(new Opt(Group.Advanced, "hud_placement", "Posición del radar", "centered",
                new string[] { "centered", "screen edges" },
                new string[] { "Centrado", "En el borde izquierdo" },
                "En pantallas 21:9 y 32:9, deja el radar dentro del área central 16:9 o muévelo al borde izquierdo de la pantalla. En 16:9 ocupa la misma posición." + f10) { Ini = "hud_placement" });
            list.Add(new Opt(Group.Advanced, "hud_scale", "Tamaño del radar", "100%",
                new string[] { "50%", "75%", "100%", "125%", "150%" },
                new string[] { "50%", "75%", "100%", "125%", "150%" },
                "Cambia el tamaño del radar en resoluciones 21:9 y 32:9. El radar permanece anclado a la esquina inferior izquierda." + f10) { Ini = "hud_scale", Kind = Kind.Segments });
            list.Add(new Opt(Group.Advanced, "intro", "Introducción", "play",
                new string[] { "play", "auto", "skip" },
                new string[] { "Reproducir", "Solo el primer arranque", "Menú directo" },
                "Reproducir muestra la introducción del juego en cada inicio. Solo el primer arranque la muestra al terminar de preparar los shaders de tu tarjeta y después inicia en el menú. Menú directo inicia siempre con -skipToIIS."));
            list.Add(new Opt(Group.Advanced, "movies", "Vídeos", "play",
                new string[] { "play", "1", "all" },
                new string[] { "Reproducir", "Omitir logos e introducciones", "Omitir todos" },
                "Elige qué vídeos Bink se reproducen al iniciar y en los menús. Si los omites todos, los fondos animados de los menús quedan oscuros.")
                { Env = "LARP_SKIP_BINK", Sets = new string[] { null, "1", "all" }, Notes = new string[] { "Reproduce todos los vídeos.", "Omite los vídeos que se reproducen una vez.", "Omite también los fondos animados." } });
            list.Add(new Opt(Group.Advanced, "prompts", "Iconos de los controles", "auto",
                new string[] { "auto", "xbox", "playstation", "keys" },
                new string[] { "Automático", "Xbox", "PlayStation", "Teclado y ratón" },
                "Elige al iniciar qué iconos aparecerán en las indicaciones de GAME TITLE.")
                { Env = "LARP_PROMPTS", Sets = new string[] { null, "xbox", "playstation", "keys" },
                  Notes = new string[] { "Usa las teclas en modo teclado y ratón o si no hay mando. Con mando, muestra sus botones.", null, null, "Usa las asignaciones de controls.ini." } });
            list.Add(new Opt(Group.Advanced, "mouse_mode", "Cámara con ratón", "direct",
                new string[] { "direct", "stick" },
                new string[] { "Cámara directa 1:1", "Stick derecho" },
                "En cámara directa, el ratón gira la vista 1:1 sin aceleración ni zona muerta. En menús y ruedas de selección, o al mantener Alt, mueve el stick derecho. El modo Stick derecho lo emula en todo momento.")
                { Env = "LARP_MOUSE_CAMERA", Sets = new string[] { "direct", "stick" } });
            list.Add(new Opt(Group.Advanced, "mouse_sens", "Sensibilidad del ratón", "1",
                new string[] { "0.25", "0.5", "0.75", "1", "1.25", "1.5", "2", "3" },
                new string[] { "0.25", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0", "3.0" },
                "Ajusta cuánto gira la cámara al mover el ratón. Con 1,0 gira 0,086 grados por unidad de movimiento. El valor sensitivity de controls.ini tiene prioridad.")
                { Env = "LARP_MOUSE_SENS", Sets = new string[] { "0.25", "0.5", "0.75", null, "1.25", "1.5", "2", "3" }, Kind = Kind.Slider });
            list.Add(new Opt(Group.Advanced, "mouse_invert", "Invertir eje Y", "off",
                new string[] { "off", "on" },
                new string[] { "No", "Sí" },
                "Al activarlo, mover el ratón hacia arriba orienta la vista hacia abajo. El valor invert_y de controls.ini tiene prioridad.")
                { Env = "LARP_MOUSE_INVERT_Y", Sets = new string[] { null, "1" } });
            list.Add(new Opt(Group.Advanced, "vehicle_auto_center", "Cámara del vehículo", "on",
                new string[] { "auto", "off", "on" },
                new string[] { "Centrar tras 1,5 s", "Mantener ángulo", "Como el mando" },
                "Con cámara directa, elige cuándo se centra la vista detrás del vehículo. Puedes dejar el ángulo fijo, centrar tras 1,5 s de inactividad o usar el comportamiento del mando. vehicle_auto_center en controls.ini tiene prioridad.")
                { Env = "LARP_VEHICLE_AUTO_CENTER", Sets = new string[] { "auto", "off", null } });
            list.Add(new Opt(Group.Advanced, "cvv", "NVIDIA CVV", "off",
                new string[] { "off", "on" },
                new string[] { "No", "Sí" },
                "Permite a la CPU escribir en la VRAM mediante NVAPI en tarjetas NVIDIA con Resizable BAR. Solo se aplica si Windows carece de memoria de carga directa a la GPU y BAR1 supera los 256 MB.") { Env = "LARP_CVV", Sets = new string[] { null, "1" } });
            list.Add(new Opt(Group.Advanced, "framegen_by", "Generador de fotogramas", "default",
                new string[] { "default", "dlss", "fsr", "mvfg", "ditto" },
                new string[] { "Automático", "NVIDIA DLSS", "AMD FSR", "MVFG", "Ditto" },
                "Elige el generador de fotogramas que se usará con el método de reescalado seleccionado." + f10)
                { Ini = "frame_generator" });
            list.Add(new Opt(Group.Advanced, "fg_backend", "Motor de DLSS FG", "auto",
                new string[] { "auto", "ngx", "streamline" },
                new string[] { "Automático", "NVIDIA NGX", "NVIDIA Streamline" },
                "NGX usa el controlador de NVIDIA. Streamline usa su SDK. Indica la carpeta del SDK en Carpetas y archivos o coloca streamline junto al ejecutable de Vespera.") { Env = "LARP_FG_BACKEND", Sets = new string[] { null, "ngx", "streamline" } });
            list.Add(new Opt(Group.Advanced, "mfg_unlocker", "MFG Unlocker", "off",
                new string[] { "off", "on" },
                new string[] { "No", "Sí" },
                "Incluido con Vespera (bin\\mfg). Da la generación de fotogramas DLSS a las RTX 20 y 30 (experimental). Las RTX 40 y 50 ya la tienen. Si el juego falla o se ve mal, desactívalo.") { Env = "LARP_MFG_UNLOCKER", Sets = new string[] { "0", "1" }, Tags = new string[] { null, "experimental" } });
            list.Add(new Opt(Group.Advanced, "priority", "Prioridad del proceso", "normal",
                new string[] { "normal", "above", "high" },
                new string[] { "Normal", "Superior", "Alta" },
                "Prioridad que Windows da a Vespera. Una prioridad mayor puede estabilizar los tiempos entre fotogramas si hay otros programas activos.") { Kind = Kind.Segments });
            list.Add(new Opt(Group.Advanced, "precompile", "Precarga de pipelines", "off",
                new string[] { "off", "on" }, new string[] { "Al jugar", "Antes de jugar" },
                "Antes de jugar, ejecuta una precarga independiente de los pipelines registrados en sesiones anteriores."));
            list.Add(new Opt(Group.Advanced, "log", "Nivel de registro", "info",
                new string[] { "info", "warn" },
                new string[] { "Completo", "Solo advertencias y errores" },
                "Elige cuánto detalle guardar en el registro. Si el launcher supervisa la sesión, conserva los ocho registros más recientes.") { Env = "LARP_LOG", Sets = new string[] { null, "warn" } });
            list.Add(new Opt(Group.Advanced, "auto_update", "Buscar actualizaciones", "on",
                new string[] { "on", "off" }, new string[] { "Sí", "No" },
                "Al abrir el launcher, comprueba si hay una versión nueva de Vespera en su página de GitHub. Solo se instala si la aceptas, y únicamente si su firma digital es la del proyecto."));
            // In the launcher's language (L.Code): every text a row shows.
            foreach (Opt o in list)
            {
                o.Label = L.T(o.Label);
                o.Hint = L.T(o.Hint);
                o.Names = L.All(o.Names);
                o.Notes = L.All(o.Notes);
                o.Tags = L.All(o.Tags);
            }
            // What this PC is recommended (the first start's picks): tagged in the lists, a dot on the segments.
            string pc;
            foreach (KeyValuePair<string, string> pick in Recommended.For(out pc))
            {
                Opt o = list.Find(x => x.Key == pick.Key);
                if (o != null) o.Recommended = pick.Value;
            }
            return list.ToArray();
        }

        public static Opt[] In(Opt[] opts, Group group) { return Array.FindAll(opts, o => o.Group == group); }

        // The value of the row `key` (null: this PC has no such row).
        public static string Value(Store s, Opt[] opts, string key)
        {
            Opt o = Array.Find(opts, x => x.Key == key);
            return o == null ? null : o.Of(s);
        }

        // The Low-end preset: DLSS (RTX cards) or FSR at Performance, textures a level down, 30 fps, no frame
        // generation. Returns what it set, for the status line.
        public static string LowEnd(Store s)
        {
            double vram;
            string card = Machine.Card(out vram) ?? "";
            string upscaler = card.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ? "dlss" : "fsr";
            s.Set("upscaler", upscaler);
            s.Set("upscaler_mode", "performance");
            s.Set("textures", "1 level down");
            s.Set("fps", "30");
            s.Set("framegen", "off");
            s.Save();
            return L.F("Perfil ligero aplicado: {0} en modo Rendimiento, texturas un nivel por debajo, 30 fps y generación de fotogramas desactivada.", upscaler == "dlss" ? "DLSS" : "FSR");
        }

        // The 6 GB profile with this PC's steady limit (Recommended.Fps) and frame generation where the card has it,
        // as the first start sets them. It was 60 fps, Balanced and no frame generation, which a 6 GB laptop with
        // 16 GB of RAM did not hold: 12 to 18 fps in the city over its card's budget (a player's log, 2026-12-10).
        public static void Apply6GB(Store s)
        {
            double vram;
            string card = Machine.Card(out vram);
            int most;
            bool fg = Machine.FrameGeneration(card, vram, s.Get("mfg_unlocker", "off") == "on", out most) != null;
            Apply6GB(s, Recommended.Fps(Machine.RamGB(), Environment.ProcessorCount), fg);
        }

        public static void Apply4GB(Store s)
        {
            double vram;
            string card = Machine.Card(out vram) ?? "";
            string upscaler = card.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ? "dlss" : "fsr";
            s.Set("vram_profile", "4gb");
            s.Set("console", "series-s");
            s.Set("resolution", "1920x1080");
            s.Set("fps", "30");
            s.Set("stream_budget", "1800");
            s.Set("raytracing", "series-s-6gb");
            s.Set("upscaler", upscaler);
            s.Set("upscaler_mode", "performance");
            s.Set("sharpening", "0.3");
            s.Set("textures", "1 level down");
            s.Set("kept_mips", "128");
            s.Set("audio_lock", "on");
            s.Set("heap_block", "8");
            s.Set("close_on_play", "on");
            s.Set("framegen", "off");
            s.Set("reflex", "on");
            s.Set("keyboard_driving", "on");
            s.Set("prompts", "keys");
            s.Save();
        }

        public static void Apply6GB(Store s, string fps, bool frameGeneration)
        {
            s.Set("vram_profile", "6gb");
            s.Set("console", "series-s");
            s.Set("resolution", "1920x1080");
            s.Set("fps", fps);
            s.Set("stream_budget", "2600");
            s.Set("raytracing", "series-s-6gb");
            s.Set("upscaler", "dlss");
            s.Set("upscaler_mode", "performance");
            s.Set("sharpening", "0.3");
            s.Set("textures", "1 level down");
            s.Set("kept_mips", "160");
            s.Set("audio_lock", "on");
            s.Set("heap_block", "16");
            s.Set("close_on_play", "on");
            s.Set("framegen", frameGeneration ? "2x" : "off");
            s.Set("reflex", "on");
            s.Set("keyboard_driving", "on");
            s.Set("prompts", "keys");
            s.Save();
        }

        // MFG Unlocker on (an RTX 20 or 30): DLSS frame generation, 2x unless the player picked more.
        public static void EnableMfg(Store s)
        {
            s.Set("mfg_unlocker", "on");
            s.Set("framegen_by", "dlss");
            if (s.Get("framegen", "off") == "off") s.Set("framegen", "2x");
            s.Save();
        }

        public static string LarpExe() { return FindRuntime(Path.GetDirectoryName(Application.ExecutablePath)); }

        public static string FindRuntime(string here)
        {
            foreach (string name in new string[] { "vespera.exe", "larp.exe" })
                foreach (string folder in new string[] { here, Path.Combine(here, "bin") })
                {
                    string path = Path.Combine(folder, name);
                    if (File.Exists(path)) return path;
                }
            return null;
        }

        // Where a run works and keeps cache\ and data\ by default: the folder above larp.exe's bin folder, else
        // larp.exe's own folder.
        public static string Root(string larp)
        {
            string dir = Path.GetDirectoryName(larp);
            return string.Equals(Path.GetFileName(dir), "bin", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(dir) : dir;
        }

        // Keep selections inside a movable package relative. External selections keep their full path.
        public static string PortablePath(string root, string selected)
        {
            if (string.IsNullOrEmpty(selected)) return "";
            string path = Path.GetFullPath(selected);
            string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (string.Equals(path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, prefix, StringComparison.OrdinalIgnoreCase)) return ".";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? path.Substring(prefix.Length) : path;
        }

        public static string SelectedPath(Store store, string key)
        {
            string path = store.Get(key, "");
            return path.Length == 0 ? "" : Path.Combine(Root(Application.ExecutablePath), path);
        }

        public static void SelectPath(Store store, string key, string path)
        {
            store.Set(key, PortablePath(Root(Application.ExecutablePath), path));
        }

        // A folder chosen in the launcher, if it is still there, else `otherwise`.
        public static string Folder(Store s, string key, string otherwise)
        {
            string dir = SelectedPath(s, key);
            return dir.Length > 0 && Directory.Exists(dir) ? dir : otherwise;
        }

        // The game's settings.ini: in its title's folder (its title id) of the data folder.
        // shortcut: the title id is written here, not read from the game's MicrosoftGame.config; read it when larp-dilih runs a second game.
        public static string IniFile(Store s, string larp)
        {
            return Path.Combine(Path.Combine(Folder(s, "data_dir", Path.Combine(Root(larp), "data")), "7952987A"), "settings.ini");
        }

        // settings.ini's values into the rows that have a key there (what the F10 menu saved). A value the
        // row's list does not have ("default", a number typed by hand) leaves the row as it is.
        // shortcut: such a value is replaced by the row's at the next Play; list it in the row to keep it.
        public static void Pull(Store s, Opt[] opts, string ini)
        {
            Dictionary<string, string> file = GameIni.Read(ini);
            // Once, after a launcher that gave these rows as variables (which fixed them in the F10 menu, so
            // the file never had them): what was chosen there stays, spelled as settings.ini spells it.
            bool first = s.Get("synced", "") != "1";
            if (first)
            {
                string[] old = { "upscaler_mode", "0.6666667", "quality", "upscaler_mode", "0.58", "balanced", "upscaler_mode", "0.5", "performance",
                    "upscaler_mode", "0.3333333", "ultra performance", "textures", "0", "full", "textures", "1", "1 level down", "textures", "2", "2 levels down",
                    "framegen", "dlss-2x", "2x", "framegen", "dlss-3x", "3x", "framegen", "dlss-4x", "4x", "framegen", "fsr-2x", "2x" };
                if (s.Get("framegen", "").IndexOf('-') > 0) s.Set("framegen_by", s.Get("framegen", "").Split('-')[0]);
                for (int n = 0; n < old.Length; n += 3)
                    if (s.Get(old[n], "") == old[n + 1]) s.Set(old[n], old[n + 2]);
                s.Set("synced", "1");
            }
            // Normalize choices saved by earlier packages before the current schema is applied.
            if (s.Get("upscaler", "") == "dlss-rr") s.Set("upscaler", "dlss");
            if (s.Get("upscaler_mode", "") == "dlaa") s.Set("upscaler_mode", "native");
            if (s.Get("fg_backend", "") == "native") s.Set("fg_backend", "ngx");
            string legacy;
            if (file.TryGetValue("upscaler", out legacy) && legacy == "dlss-rr") file["upscaler"] = "dlss";
            if (file.TryGetValue("upscaler_mode", out legacy) && legacy == "dlaa") file["upscaler_mode"] = "native";
            foreach (Opt o in opts)
            {
                string v;
                if (o.Ini == null || !file.TryGetValue(o.Ini, out v) || Array.IndexOf(o.Values, v) < 0) continue;
                if (first && Array.IndexOf(o.Values, s.Get(o.Key, "")) >= 0) continue;
                s.Set(o.Key, v);
            }
            // A row over several keys: the value whose texts the file holds (a key it lacks is default), else custom.
            foreach (Opt o in opts)
            {
                if (o.Inis == null || (!File.Exists(ini) && s.Has(o.Key))) continue;
                int at = Array.FindIndex(o.Presets, p => p != null && Array.TrueForAll(o.Inis, k => (file.ContainsKey(k) ? file[k] : "default") == p[Array.IndexOf(o.Inis, k)]));
                s.Set(o.Key, at < 0 ? "custom" : o.Values[at]);
            }
        }

        // The rows that have a key in settings.ini, written there.
        public static void Push(Store s, Opt[] opts, string ini)
        {
            Dictionary<string, string> set = new Dictionary<string, string>();
            foreach (Opt o in opts) if (o.Ini != null) set[o.Ini] = o.Of(s);
            // A row over several keys: each key's text for the row's value. "default" is not written for a key
            // the file does not hold; custom writes nothing.
            Dictionary<string, string> file = GameIni.Read(ini);
            foreach (Opt o in opts)
            {
                string[] texts = o.Inis == null ? null : o.Presets[Array.IndexOf(o.Values, o.Of(s))];
                for (int k = 0; texts != null && k < texts.Length; k++)
                    if (texts[k] != "default" || file.ContainsKey(o.Inis[k])) set[o.Inis[k]] = texts[k];
            }
            GameIni.Write(ini, set);
        }

        // The folder to show for a log path: the path's own folder if it is a file, else the path, made if missing.
        public static string LogFolder(string path)
        {
            if (File.Exists(path)) return Path.GetDirectoryName(path);
            Directory.CreateDirectory(path);
            return path;
        }

        // larp.exe's arguments for a run. With the intro on auto it is played on a first run (cache, the run's
        // cache folder, holds no pipelines made to the end: FirstRun) and skipped after.
        public static bool Is4GBMode(Store s)
        {
            string mode = s.Get("vram_profile", "");
            if (mode == "4gb") return true;
            if (mode == "6gb") return false;
            double vram;
            return Machine.Card(out vram) != null && vram > 0 && vram <= 4.5;
        }

        public static string Arguments(Store s, Opt[] opts, string cache = null)
        {
            string budget = Value(s, opts, "stream_budget");
            string intro = Value(s, opts, "intro");
            bool play = intro == "play" || (intro == "auto" && FirstRun(cache));
            string cardBudget = Is4GBMode(s) ? " --card-budget 2800" : "";
            return "run \"" + s.Get("game_exe", "") + "\" --console " + Value(s, opts, "console") + (budget == "auto" ? "" : " --stream-budget " + budget) + cardBudget + " --execute" + (play ? "" : " -- -skipToIIS");
        }

        // The file larp writes in the cache's pipelines folder once the pipelines of the title's menu are all made.
        public const string PipelinesReady = "pipelines-ready.txt";

        // Whether a run with this cache folder is a first run: the pipelines were never all made there. Unknown
        // (no folder given): not a first run.
        public static bool FirstRun(string cache)
        {
            return cache != null && !File.Exists(Path.Combine(Path.Combine(cache, "pipelines"), PipelinesReady));
        }

        // The variables of a run: the folders, the rows that have a variable, then Further switches (which win).
        public static Dictionary<string, string> Environment_(Store s, Opt[] opts, string larp)
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string root = Root(larp), bin = Path.GetDirectoryName(larp);
            env["LARP_CACHE_DIR"] = Folder(s, "cache_dir", Path.Combine(root, "cache"));
            env["LARP_DATA_DIR"] = Folder(s, "data_dir", Path.Combine(root, "data"));
            // NVIDIA's and AMD's runtime files, never shipped in the repository: in dlss\ and fsr\ beside larp.exe.
            if (Directory.Exists(Path.Combine(bin, "dlss"))) env["LARP_DLSS_PATH"] = Path.Combine(bin, "dlss");
            if (Directory.Exists(Path.Combine(bin, "fsr"))) env["LARP_FSR_PATH"] = Path.Combine(bin, "fsr");
            string streamline = Folder(s, "streamline_dir", "");
            if (streamline.Length > 0) env["LARP_STREAMLINE_DIR"] = streamline;
            string bindings = SelectedPath(s, "bindings");
            if (bindings.Length > 0 && File.Exists(bindings)) env["LARP_CONTROLS_INI"] = bindings;
            foreach (Opt o in opts)
            {
                if (o.Env == null) continue;
                string v = o.Of(s);
                if (o.Sets != null) v = o.Sets[Array.IndexOf(o.Values, v)];
                if (v != null) env[o.Env] = v;
            }
            if (Is4GBMode(s))
            {
                env["LARP_VRAM_BUDGET_MB"] = "2700";
                if (!env.ContainsKey("LARP_TEXHEAP_BLOCK_MB")) env["LARP_TEXHEAP_BLOCK_MB"] = "8";
                env["LARP_TEXHEAP_SPARES"] = "1";
                env["LARP_TEXHEAP_COMPACT_MB"] = "160";
                env["LARP_ALIAS_SHARE"] = "1";
            }
            foreach (string item in ExtraItems(s.Get("extra", "")))
            {
                int eq = item.IndexOf('=');
                string name = item.Substring(0, eq).Trim().ToUpperInvariant();
                if (!name.StartsWith("LARP_")) name = "LARP_" + name;
                env[name] = item.Substring(eq + 1).Trim();
            }
            // Use the same package-relative destination for Play and the folder button,
            // including when saves are elsewhere or Further switches select a different folder.
            string screenshots;
            if (!env.TryGetValue("LARP_SCREENSHOTS_DIR", out screenshots))
                screenshots = Environment.GetEnvironmentVariable("LARP_SCREENSHOTS_DIR");
            env["LARP_SCREENSHOTS_DIR"] = Path.GetFullPath(Path.Combine(root,
                string.IsNullOrWhiteSpace(screenshots) ? "screenshots" : screenshots));
            return env;
        }

        public static string EnsureScreenshotsFolder(Store s, Opt[] opts, string runtime)
        {
            return Directory.CreateDirectory(Environment_(s, opts, runtime)["LARP_SCREENSHOTS_DIR"]).FullName;
        }

        // Further switches: one NAME=value a line, or several on one line separated by spaces
        // ("LARP_A=0 LARP_B=0" was read as one value in 1.2) when every word of it is NAME=value;
        // a line with a value holding spaces (a folder) stays one switch.
        public static List<string> ExtraItems(string text)
        {
            List<string> items = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.IndexOf('=') <= 0) continue;
                string[] words = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                bool each = words.Length > 1;
                foreach (string w in words) if (w.IndexOf('=') <= 0) { each = false; break; }
                if (each) items.AddRange(words); else items.Add(line);
            }
            return items;
        }

        // What Play would do, as text (vespera-launcher.exe --print-env): nothing is started or written.
        public static string Describe(Store s, Opt[] opts, string larp)
        {
            Pull(s, opts, IniFile(s, larp));
            StringBuilder b = new StringBuilder();
            b.AppendLine("> \"" + larp + "\" " + Arguments(s, opts, Environment_(s, opts, larp)["LARP_CACHE_DIR"]));
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, string> p in Environment_(s, opts, larp)) lines.Add(p.Key + "=" + p.Value);
            lines.Sort(StringComparer.Ordinal);
            foreach (string l in lines) b.AppendLine(l);
            b.AppendLine("# " + IniFile(s, larp));
            foreach (Opt o in opts) if (o.Ini != null) b.AppendLine(o.Ini + " = " + o.Of(s));
            foreach (Opt o in opts)
                if (o.Inis != null) b.AppendLine(string.Join(", ", o.Inis) + " = " + (o.Presets[Array.IndexOf(o.Values, o.Of(s))] == null ? "(left alone)" : string.Join(", ", o.Presets[Array.IndexOf(o.Values, o.Of(s))])));
            b.AppendLine("# the launcher's own");
            foreach (Opt o in opts) if (o.Ini == null && o.Env == null) b.AppendLine(o.Key + " = " + o.Of(s));
            return b.ToString();
        }
    }

    // What a report in the channels carries besides the logs' ZIP (MainForm.PrepareReport).
    static class Report
    {
        // The ZIP `zip-logs` wrote, from its last line ("Logs zipped (N KB, ...): <path>"; null: none).
        public static string Zip(string output)
        {
            foreach (string line in (output ?? "").Split('\n'))
            {
                string l = line.Trim();
                int at = l.IndexOf("): ", StringComparison.Ordinal);
                if (l.StartsWith("Logs zipped", StringComparison.Ordinal) && at > 0) return l.Substring(at + 3);
            }
            return null;
        }

        // The PC's facts on one line, in English (read by whoever looks at the report, in any language): the version,
        // the card and whether it has DXR 1.1, RAM, RAM plus page file, threads, NVIDIA's shader heap (`heapMB` as
        // Machine.HeapMB tells it; -2: not an NVIDIA card) and Windows' build. Logs cut short lack most of them.
        public static string Facts(string version, string card, double vram, double ram, double commit, int threads, int heapMB, string windows)
        {
            List<string> parts = new List<string>();
            parts.Add("Vespera " + version);
            parts.Add(card == null ? "GPU not detected" : string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0} ({1:0} GB){2}", card, vram, Machine.RayTracing(card) ? "" : ", no DXR 1.1"));
            parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "RAM {0:0} GB", Math.Ceiling(ram)));
            if (commit > 0) parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "RAM + page file {0:0} GB", commit));
            parts.Add(threads + " threads");
            if (heapMB != -2) parts.Add(heapMB < 0 ? "NVIDIA shader heap unknown" : "NVIDIA shader heap " + (heapMB == 0 ? 512 : heapMB) + " MiB");
            if (!string.IsNullOrEmpty(windows)) parts.Add("Windows " + windows);
            return string.Join(" · ", parts.ToArray());
        }

        // Windows' version and build as the registry tells it ("24H2, build 26100"; null: not told). .NET 4's
        // Environment.OSVersion stops at 6.2 without a manifest.
        public static string WindowsBuild()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k == null) return null;
                    object shown = k.GetValue("DisplayVersion"), build = k.GetValue("CurrentBuild");
                    if (build == null) return null;
                    return (shown != null ? shown + ", " : "") + "build " + build;
                }
            }
            catch (Exception) { return null; }
        }
    }

    // The game's executable, the file larp runs: game_scarlett_master.exe, in the game's folder beside its .rpf
    // archives (docs\launchers and docs\setup-and-quickstart.md name it too).
    static class GameExe
    {
        public const string Name = "game_scarlett_master.exe";

        public static string Hint() { return L.F("Archivo esperado: {0}, en la carpeta del juego junto a los archivos .rpf.", Name); }

        // A path field's text: the path shortened from the left so the file's name shows, or what to select.
        public static void Show(TextBox box, string path)
        {
            if (path.Length == 0) { box.Text = L.F("Selecciona {0}", Name); return; }
            string shown = string.Copy(path);
            int room = Math.Max(40, box.ClientSize.Width - Theme.S(8));
            TextRenderer.MeasureText(shown, box.Font, new Size(room, box.Height), TextFormatFlags.PathEllipsis | TextFormatFlags.ModifyString);
            int end = shown.IndexOf('\0');
            shown = end >= 0 ? shown.Substring(0, end) : shown;
            // The path cut before its file's name still wider than the box: the name alone.
            if (TextRenderer.MeasureText(shown, box.Font).Width > room) shown = Path.GetFileName(path);
            box.Text = shown;
        }

        // Asks for the executable, from the folder of `now`: the path picked, or null. `warn` is told when the file
        // picked is another one.
        public static string Pick(IWin32Window owner, string now, Action<string> warn)
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = L.T("Selecciona el ejecutable de tu copia de GAME TITLE");
                d.Filter = Name + "|" + Name + "|" + L.T("Ejecutables (*.exe)|*.exe");
                d.FileName = Name;
                if (now.Length > 0 && Directory.Exists(Path.GetDirectoryName(now))) d.InitialDirectory = Path.GetDirectoryName(now);
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                if (!string.Equals(Path.GetFileName(d.FileName), Name, StringComparison.OrdinalIgnoreCase))
                    warn(L.F("Elegiste {0}; el ejecutable esperado es {1}, en la carpeta del juego junto a los archivos .rpf.", Path.GetFileName(d.FileName), Name));
                return d.FileName;
            }
        }
    }

    class MainForm : ScaledForm
    {
        readonly Store store = Store.Load();
        readonly Opt[] opts = Settings.Options();
        readonly TextBox gameBox;
        readonly Notice status;
        readonly Button play, advanced, preset, preset4, check, update;

        public const string Author = "JonathanMXO";

        // "by JonathanMXO" beside a window's title (Theme.Header's, drawn at x, y).

        // This PC's facts for the help card: the card, its memory, the RAM, the threads and its frame generation,
        // green where they are enough and amber where they are tight (the thresholds the recommendations use).
        static Chips PcChips(Store store)
        {
            Chips chips = new Chips();
            double vram;
            string card = Machine.Card(out vram);
            double ram = Machine.RamGB();
            int threads = Environment.ProcessorCount, most;
            string fg = Machine.FrameGeneration(card, vram, store.Get("mfg_unlocker", "off") == "on", out most);
            if (card != null)
            {
                string name = card;
                foreach (string maker in new string[] { "NVIDIA GeForce ", "NVIDIA ", "AMD Radeon ", "Intel(R) " })
                    if (name.StartsWith(maker, StringComparison.OrdinalIgnoreCase)) { name = name.Substring(maker.Length); break; }
                chips.Add(name, Tone.Info);
            }
            if (vram > 0) chips.Add(L.F("{0:0} GB de VRAM", vram), vram < 8 ? Tone.Warn : Tone.Good);
            if (ram > 0) chips.Add(L.F("{0:0} GB de RAM", ram), ram < 20 ? Tone.Warn : Tone.Good);
            chips.Add(L.F("{0} hilos", threads), threads < 12 ? Tone.Warn : Tone.Good);
            chips.Add(fg == "dlss" ? L.F("Generación DLSS hasta {0}x", most) : fg == "fsr" ? L.T("Generación FSR 2x") : L.T("Sin generación de fotogramas"),
                fg != null ? Tone.Good : Tone.Warn);
            if (!Machine.RayTracing(card)) chips.Add(L.T("Sin trazado de rayos"), Tone.Warn);
            return chips;
        }

        // The project's channels, shown as buttons in the main window.
        public const string FluxerUrl = "https://fluxer.gg/i4K1jnZd", TelegramUrl = "https://t.me/+Lcnu3ad0yzgwODMx";
        static readonly Color FluxerBlue = Color.FromArgb(70, 65, 217), TelegramBlue = Color.FromArgb(42, 171, 238);
        readonly OptionsPanel main, picture;
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer();

        Process game;
        StreamWriter log;
        string logPath = "";
        IntPtr window = IntPtr.Zero;
        DateTime windowSeen;
        bool placed;
        bool quitting;     // closed while the game runs: end with it
        Release release;   // a newer signed release, once a check found one
        bool checking;
        HelpPane helpPane;   // the window's help card

        public MainForm()
        {
            Text = "Vespera Launcher";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            Pull();
            string set = Recommended.ApplyIfNew(store);
            const int m = 24, pad = 18, leftW = 536, gap = 12, helpW = 300, w = leftW - 2 * pad, full = leftW + gap + helpW, top = 88;
            Theme.Header(this, m, 24, "VESPERA", L.T("Vice Noir · Optimizado para 4-6 GB de VRAM · Usa tu propia copia del juego"), Author, 340);
            advanced = Theme.Button(L.T("Avanzado..."), Theme.GearMark);
            advanced.SetBounds(m + full - 118, 28, 118, 34);
            preset = Theme.Button(L.T("Perfil 6 GB (1080p)"), Theme.ChipMark);
            preset.SetBounds(advanced.Left - 8 - 172, 28, 172, 34);
            preset.Click += delegate
            {
                Settings.Apply6GB(store);
                Push();
                Fill();
                status.Say(L.F("Perfil de 6 GB aplicado: DLSS en Rendimiento, {0} fps y generación de fotogramas {1}.", store.Get("fps", "30"),
                    store.Get("framegen", "off") == "off" ? L.T("desactivada") : store.Get("framegen", "2x")), Tone.Good);
            };
            preset4 = Theme.Button(L.T("Perfil 4 GB (1080p)"), Theme.ChipMark);
            preset4.SetBounds(preset.Left - 8 - 172, 28, 172, 34);
            preset4.Click += delegate
            {
                Settings.Apply4GB(store);
                Push();
                Fill();
                status.Say(L.F("Perfil de 4 GB aplicado: {0} en Rendimiento, streaming 1800 MB, bloques de 8 MiB, 30 fps y generación de fotogramas desactivada.",
                    store.Get("upscaler", "dlss") == "dlss" ? "DLSS" : "FSR"), Tone.Good);
            };
            advanced.Click += delegate
            {
                using (AdvancedForm d = new AdvancedForm(this, store, opts)) d.ShowDialog(this);
                Pull();   // the data folder may be another one now
                Fill();
            };
            HelpPane help = new HelpPane();
            helpPane = help;
            help.Idle(L.T("Ajustes de Vespera"), L.T("Selecciona un ajuste para ver su efecto. Clic derecho sobre cualquier fila la devuelve a su valor por defecto.")
                + "\n\n" + L.T("Tu equipo (verde: va bien; ámbar: va justo):"), PcChips(store));
            // Under Play, where a player looks after a run that went wrong.
            Button logs = Theme.Button(L.T("Registros"), Theme.FolderMark);
            logs.Click += delegate
            {
                try { Process.Start("explorer.exe", "\"" + Settings.LogFolder(Store.LogDir) + "\""); }
                catch (Exception e) { status.Say(L.T("No se pudo abrir la carpeta de registros: ") + e.Message, Tone.Warn); }
            };
            EventHandler sayLogs = delegate { help.Set(L.T("Abrir registros"), L.T("Abre los registros de Vespera. Si el launcher se cierra al jugar, consulta play.log. Si permanece abierto, guarda un archivo por sesión y conserva los últimos ocho.")); };
            logs.Enter += sayLogs;
            logs.MouseEnter += sayLogs;
            string captureShortcut = L.T("F12 / ImprPant: captura PNG");
            Button captures = Theme.Button(L.T("Capturas"), Theme.PictureMark);
            captures.Click += delegate
            {
                try
                {
                    string runtime = Settings.LarpExe() ?? Application.ExecutablePath;
                    string folder = Settings.EnsureScreenshotsFolder(store, opts, runtime);
                    Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
                    status.Text = captureShortcut;
                }
                catch (Exception e) { status.Say(L.T("Error al abrir la carpeta de capturas: ") + e.Message, Tone.Warn); }
            };
            EventHandler sayCaptures = delegate { help.Set(L.T("Abrir capturas"), captureShortcut); };
            captures.Enter += sayCaptures;
            captures.MouseEnter += sayCaptures;
            Section gameCard = new Section(L.T("Juego"), Theme.GamepadMark);
            gameBox = PathRow(gameCard, L.T("Ejecutable"), pad, 38, w, PickGame);
            EventHandler sayGame = delegate { help.Set(L.T("Ejecutable"), GameExe.Hint()); };
            gameBox.Enter += sayGame;
            gameBox.MouseEnter += sayGame;
            main = new OptionsPanel(store, help, w, Settings.In(opts, Group.Main), delegate { Push(); main.Fill(); Summarize(); });   // the render sizes follow the resolution
            main.Location = new Point(pad, 38 + 34);
            gameCard.Controls.Add(main);
            gameCard.SetBounds(m, top, leftW, main.Bottom + 18);
            Section pictureCard = new Section(L.T("Imagen"), Theme.PictureMark);
            picture = new OptionsPanel(store, help, w, Settings.In(opts, Group.Picture), Push);
            picture.Location = new Point(pad, 38);
            pictureCard.Controls.Add(picture);
            pictureCard.SetBounds(m, gameCard.Bottom + gap, leftW, picture.Bottom + 18);
            play = Theme.Button(L.T("Jugar"), true);
            ((FlatButton)play).PlayMark = true;
            play.Font = Theme.Head;
            play.SetBounds(m + leftW + gap, pictureCard.Bottom - 64, helpW, 64);
            play.Click += delegate { Play(); };
            // The channels, above Play: news, help and reports.
            Button fluxer = Theme.Brand("Fluxer", FluxerBlue, delegate(Graphics g, Rectangle r, Color ink) { Theme.BubbleMark(g, r, ink, FluxerBlue); });
            Button telegram = Theme.Brand("Telegram", TelegramBlue, Theme.PlaneMark);
            int half = (helpW - 8) / 2;
            fluxer.SetBounds(m + leftW + gap, play.Top - gap - 34, half, 34);
            telegram.SetBounds(fluxer.Right + 8, fluxer.Top, helpW - half - 8, 34);
            Link(fluxer, help, FluxerUrl, L.T("Canal de Vespera en Fluxer: novedades, ayuda y reportes de la comunidad."));
            Link(telegram, help, TelegramUrl, L.T("Canal de Vespera en Telegram: novedades y avisos de cada versión."));
            // Above them, what a report there needs: the logs' ZIP and the PC's facts.
            Button report = Theme.Button(L.T("Preparar registros para reportar"), Theme.ShareMark);
            report.SetBounds(fluxer.Left, fluxer.Top - 8 - 34, helpW, 34);
            report.Click += delegate { PrepareReport(report); };
            EventHandler sayReport = delegate { help.Set(L.T("Preparar registros para reportar"), L.T("Crea un ZIP con tus registros (sin tu nombre de usuario de Windows), lo muestra en su carpeta y copia los datos de tu equipo. Adjunta el ZIP en Telegram o Fluxer, pega los datos (Ctrl+V) y cuenta qué pasó.")); };
            report.Enter += sayReport;
            report.MouseEnter += sayReport;
            Controls.Add(report);
            help.Place(m + leftW + gap, top, helpW, report.Top - gap - top);
            // The bottom row: the notice, wrapped on up to three lines, and the folders' buttons.
            status = new Notice();
            logs.SetBounds(m + full - 120, pictureCard.Bottom + gap + 11, 120, 32);
            captures.SetBounds(logs.Left - 8 - 116, logs.Top, 116, 32);
            status.SetBounds(m, pictureCard.Bottom + gap, captures.Left - m - 12, 54);
            // Beside the folders' buttons: a check for a newer signed release, which becomes "Update to ..." once
            // one is found.
            check = Theme.Button(L.T("Buscar actualización"), Theme.RefreshMark);
            check.SetBounds(captures.Left - 8 - 184, logs.Top, 184, 32);
            check.Click += delegate { CheckUpdate(true); };
            EventHandler sayCheck = delegate { help.Set(L.T("Buscar actualización"), L.T("Comprueba ahora si hay una versión nueva de Vespera.")); };
            check.Enter += sayCheck;
            check.MouseEnter += sayCheck;
            update = Theme.Button("", true);
            ((FlatButton)update).Mark = Theme.DownloadMark;
            update.Bounds = check.Bounds;
            update.Visible = false;
            update.Click += delegate { Install(); };
            status.Width = check.Left - status.Left - 12;
            ToolTip whole = new ToolTip();
            whole.SetToolTip(captures, captureShortcut);
            whole.SetToolTip(logs, L.T("Abrir registros"));
            status.TextChanged += delegate { whole.SetToolTip(status, status.Text); };
            Summarize();
            Controls.AddRange(new Control[] { gameCard, pictureCard, help, status, play, fluxer, telegram, advanced, preset, preset4, check, update, captures, logs });
            ClientSize = new Size(full + 2 * m, status.Bottom + 8);
            AcceptButton = play;
            ActiveControl = play;
            watch.Interval = 250;
            watch.Tick += delegate { Watch(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                store.Save();
                // larp writes to this launcher's pipe: the launcher stays (hidden) until the game ends.
                if (game != null) { e.Cancel = true; quitting = true; Hide(); }
            };
            ShowGame();
            Shown += delegate
            {
                ShowGame();   // at its scaled size, which the path is shortened to
                if (Settings.LarpExe() == null) status.Say(L.T("Coloca vespera.exe o larp.exe junto al launcher o en la carpeta bin."), Tone.Warn);
                else if (!File.Exists(Settings.SelectedPath(store, "game_exe"))) PickGame();
                string warning = Machine.Warning();
                if (status.Text.Length == 0) status.Say(set != null && warning.Length > 0 ? set + " " + warning : set ?? warning, warning.Length > 0 ? Tone.Warn : Tone.Info);
                if (Settings.Value(store, opts, "auto_update") == "on") CheckUpdate(false);
            };
        }

        // The game's settings.ini, read into the rows / written from them (nothing without larp.exe).
        void Pull() { string larp = Settings.LarpExe(); if (larp != null) Settings.Pull(store, opts, Settings.IniFile(store, larp)); }
        public void Push() { string larp = Settings.LarpExe(); if (larp != null) Settings.Push(store, opts, Settings.IniFile(store, larp)); }
        void Fill() { main.Fill(); picture.Fill(); Summarize(); }

        // Under Play, what it starts with: the upscaler and its mode, frame generation and the FPS limit.
        void Summarize()
        {
            string up = Settings.Value(store, opts, "upscaler"), mode = Settings.Value(store, opts, "upscaler_mode");
            string fg = Settings.Value(store, opts, "framegen"), fps = Settings.Value(store, opts, "fps");
            string[] modes = { "native", "ultra quality", "quality", "balanced", "performance", "ultra performance" };
            string[] modeNames = L.All(new string[] { "Nativa", "Calidad ultra", "Calidad", "Equilibrada", "Rendimiento", "Rendimiento ultra" });
            int at = Array.IndexOf(modes, mode);
            string upName = up == "dlss" ? "DLSS" : up == "fsr" ? "FSR" : up == "ditto" ? "DittoSR" : L.T("Interno");
            List<string> parts = new List<string>();
            parts.Add(at >= 0 ? upName + " " + modeNames[at] : upName);
            if (fg != null && fg != "off") parts.Add(L.F("generación {0}", fg));
            parts.Add(fps + " fps");
            ((FlatButton)play).Sub = string.Join(" · ", parts.ToArray());
        }

        // While larp runs (the game or a precompile) nothing is changed here: the game's F10 menu owns settings.ini.
        void Busy(bool on) { play.Enabled = advanced.Enabled = preset.Enabled = preset4.Enabled = check.Enabled = update.Enabled = main.Enabled = picture.Enabled = !on; }

        // A channel's button: opens its page in the browser; its line in the help card.
        void Link(Button b, HelpPane help, string url, string about)
        {
            b.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception e) { status.Say(L.T("No se pudo abrir el enlace: ") + e.Message, Tone.Warn); }
            };
            EventHandler say = delegate { help.Set(b.Text, about); };
            b.Enter += say;
            b.MouseEnter += say;
        }

        // `zip-logs`' ZIP (larp's and the launcher's logs, controls.ini and settings.ini, without the Windows user
        // name), shown selected in its folder, and the PC's facts on the clipboard (Report.Facts): what a report in
        // the channels needs, also from a player who never opened a console.
        void PrepareReport(Button b)
        {
            string runtime = Settings.LarpExe();
            if (runtime == null) { status.Say(L.T("No se encontró el ejecutable de Vespera."), Tone.Warn); return; }
            b.Enabled = false;
            status.Text = L.T("Preparando los registros…");
            string version = Updater.Installed(PackageRoot());
            ThreadPool.QueueUserWorkItem(delegate
            {
                string zip = null, error = null, facts = null;
                try
                {
                    ProcessStartInfo i = new ProcessStartInfo(runtime, "zip-logs") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = Settings.Root(runtime) };
                    using (Process p = Process.Start(i))
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit();
                        zip = Report.Zip(output);
                        if (zip == null || !File.Exists(zip)) { error = "zip-logs " + p.ExitCode; zip = null; }
                    }
                    double vram;
                    string card = Machine.Card(out vram);
                    facts = Report.Facts(version, card, vram, Machine.RamGB(), Machine.CommitLimitGB(), Environment.ProcessorCount,
                        Machine.Nvidia(card) ? Machine.HeapMB(runtime) : -2, Report.WindowsBuild());
                }
                catch (Exception e) { error = e.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        b.Enabled = true;
                        if (zip == null) { status.Say(L.T("No se pudieron preparar los registros: ") + error, Tone.Warn); return; }
                        try { Clipboard.SetText(facts); } catch (Exception) { }
                        try { Process.Start("explorer.exe", "/select,\"" + zip + "\""); } catch (Exception) { }
                        status.Say(L.T("Registros listos y datos de tu equipo copiados: adjunta el ZIP en Telegram o Fluxer, pega los datos (Ctrl+V) y cuenta qué pasó."), Tone.Good);
                    });
                }
                catch (InvalidOperationException) { }   // the window closed first
            });
        }

        // ---- updates ----

        // The package's folder: the launcher's own (where VERSION is and where an update puts its files).
        static string PackageRoot() { return Path.GetDirectoryName(Path.GetFullPath(Application.ExecutablePath)); }

        // Looks for a newer signed release without holding the window; `said`: asked for (its button), so the
        // status line also says when there is none or the check failed.
        public void CheckUpdate(bool said)
        {
            if (checking) return;
            checking = true;
            if (said) status.Text = L.T("Buscando actualizaciones...");
            string installed = Updater.Installed(PackageRoot());
            ThreadPool.QueueUserWorkItem(delegate
            {
                Release found = null;
                string error = null;
                try { found = Updater.Latest(installed); }
                catch (Exception e) { error = e.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        checking = false;
                        if (found != null)
                        {
                            release = found;
                            update.Text = L.F("Actualizar a {0}", found.Version);
                            // Its news in the help card, where a player reads before pressing.
                            helpPane.Set(L.F("Nueva versión: Vespera {0}", found.Version),
                                L.F("Pulsa «Actualizar a {0}» para instalarla. Solo se instala si su firma digital es la del proyecto.", found.Version)
                                + (string.IsNullOrEmpty(found.Notes) ? "" : "\n\n" + found.Notes));
                            check.Visible = false;
                            update.Visible = true;
                            if (said || status.Text.Length == 0) status.Say(L.F("Hay una versión nueva de Vespera: {0}. Pulsa «Actualizar» para instalarla.", found.Version), Tone.Good);
                        }
                        else if (said)
                            status.Say(error != null ? L.F("No se pudo buscar una actualización: {0}", error) : L.F("Vespera está al día ({0}).", installed), error != null ? Tone.Warn : Tone.Good);
                    });
                }
                catch (InvalidOperationException) { }   // the window closed meanwhile
            });
        }

        // Whether larp runs now, from this launcher or not (a run started by a launcher that closed on Play).
        static bool GameRuns()
        {
            foreach (string name in new string[] { "vespera", "larp" })
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    p.Dispose();
                    return true;
                }
            return false;
        }

        // The release found: asked, downloaded and checked, unpacked; then a copy of the launcher puts it in
        // place once this one has closed.
        void Install()
        {
            Release r = release;
            if (r == null) return;
            if (game != null || precompiling != null || GameRuns()) { status.Say(L.T("Cierra el juego antes de actualizar."), Tone.Warn); return; }
            if (MessageBox.Show(this, L.F("¿Instalar Vespera {0}?\n\n{1}\n\nSe descargan unos {2:0} MB. Tus ajustes, partidas, caché y registros se conservan. El launcher se cerrará y volverá a abrirse.",
                    r.Version, r.Notes, r.Size / 1048576.0), L.T("Actualización"), MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Busy(true);
            store.Save();
            string root = PackageRoot();
            long shown = -1;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string error = null;
                try
                {
                    string zip = Updater.Download(r, root, delegate(long got, long length)
                    {
                        long mb = got >> 20;
                        if (mb == shown) return;
                        shown = mb;
                        BeginInvoke((MethodInvoker)delegate { status.Text = L.F("Descargando {0}: {1:0} de {2:0} MB...", r.Version, got / 1048576.0, (length > 0 ? length : r.Size) / 1048576.0); });
                    });
                    BeginInvoke((MethodInvoker)delegate { status.Text = L.F("Comprobando e instalando {0}...", r.Version); });
                    Updater.Unpack(zip, root);
                    File.Delete(zip);
                }
                catch (Exception e) { error = e.Message; }
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (error == null)
                        {
                            try { Updater.Begin(root); Close(); return; }
                            catch (Exception e) { error = e.Message; }
                        }
                        Busy(false);
                        status.Say(L.F("La actualización no se instaló: {0}", error), Tone.Warn);
                    });
                }
                catch (InvalidOperationException) { }
            });
        }

        public static TextBox PathRow(Control host, string label, int x, int y, int w, Action pick)
        {
            return PathRow(host, label, x, y, w, OptionsPanel.LabelWidth, pick);
        }

        public static TextBox PathRow(Control host, string label, int x, int y, int w, int labelWidth, Action pick)
        {
            Label l = Theme.Label(label, Theme.Body, Theme.Text);
            l.AutoSize = false;
            l.AutoEllipsis = true;
            l.SetBounds(x + 10, y + 4, labelWidth - 18, 22);
            FieldBox field = new FieldBox(false);
            field.Box.ReadOnly = true;
            const int btnW = 92;
            field.SetBounds(x + labelWidth, y, w - labelWidth - btnW - 8, 28);
            Button b = Theme.Button(L.T("Cambiar..."), false);
            b.SetBounds(x + w - btnW, y, btnW, 28);
            b.Click += delegate { pick(); };
            host.Controls.AddRange(new Control[] { l, field, b });
            return field.Box;
        }

        void ShowGame()
        {
            GameExe.Show(gameBox, Settings.SelectedPath(store, "game_exe"));
        }

        // The game's executable itself (GameExe.Name; larp is given the file).
        void PickGame()
        {
            string picked = GameExe.Pick(this, Settings.SelectedPath(store, "game_exe"), delegate(string warning) { status.Say(warning, Tone.Warn); });
            if (picked == null) return;
            Settings.SelectPath(store, "game_exe", picked);
            store.Save();
            ShowGame();
        }

        public void LowEnd() { status.Text = Settings.LowEnd(store); Push(); Fill(); }

        public void ShaderHeap()
        {
            if (Machine.ReserveHeap(this, delegate(string result) { Busy(false); status.Text = result; })) Busy(true);
        }

        // larp.exe with `arguments` and a run's variables: only those, none taken over from the session this
        // was started in.
        static ProcessStartInfo Start(string larp, string arguments, Dictionary<string, string> env)
        {
            ProcessStartInfo i = new ProcessStartInfo(larp, arguments);
            i.UseShellExecute = false;
            i.WorkingDirectory = Settings.Root(larp);
            List<string> inherited = new List<string>();
            foreach (System.Collections.DictionaryEntry e in i.EnvironmentVariables)
                if (e.Key.ToString().StartsWith("LARP_", StringComparison.OrdinalIgnoreCase)) inherited.Add(e.Key.ToString());
            foreach (string k in inherited) i.EnvironmentVariables.Remove(k);
            foreach (KeyValuePair<string, string> p in env) i.EnvironmentVariables[p.Key] = p.Value;
            return i;
        }

        // ---- precompiling ----

        Process precompiling;

        // Preload recorded pipelines using the same run configuration as Play.
        public void Precompile(Action then)
        {
            if (game != null || precompiling != null) return;
            string larp = Settings.LarpExe();
            if (larp == null) { status.Say(L.T("Coloca vespera.exe o larp.exe junto al launcher o en la carpeta bin."), Tone.Warn); return; }
            string exe = Settings.SelectedPath(store, "game_exe");
            Dictionary<string, string> env = Settings.Environment_(store, opts, larp);
            if (!File.Exists(exe)) { status.Say(L.T("Selecciona primero el ejecutable de GAME TITLE."), Tone.Warn); return; }
            env["LARP_PRELOAD"] = "1";
            string args = Settings.Arguments(store, opts);
            try
            {
                Directory.CreateDirectory(env["LARP_CACHE_DIR"]);
                Process p2 = new Process();
                Push();
                p2.StartInfo = Start(larp, args, env);
                p2.EnableRaisingEvents = true;
                p2.Exited += delegate
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        int code = p2.ExitCode;
                        p2.Dispose();
                        precompiling = null;
                        Busy(false);
                        status.Say(code == 0 ? L.T("Precompilación terminada.") : L.F("La precompilación terminó con el código {0}. GAME TITLE compilará lo que falte.", code), code == 0 ? Tone.Good : Tone.Warn);
                        if (then != null) then();
                    });
                };
                p2.Start();
                precompiling = p2;
                Busy(true);
                status.Text = L.T("La consola muestra el progreso de la precompilación. Puedes cerrarla y continuar en la siguiente ejecución.");
            }
            catch (Exception e)
            {
                status.Say(L.T("No se pudo iniciar la precompilación: ") + e.Message, Tone.Warn);
                if (then != null) then();
            }
        }

        // ---- starting ----

        void Play()
        {
            if (game != null || precompiling != null || !play.Enabled) return;
            if (Settings.Value(store, opts, "precompile") == "on" && File.Exists(Settings.SelectedPath(store, "game_exe"))) Precompile(Launch);
            else Launch();
        }

        void Launch()
        {
            if (game != null) return;
            string larp = Settings.LarpExe();
            if (larp == null) { status.Say(L.T("Coloca vespera.exe o larp.exe junto al launcher o en la carpeta bin."), Tone.Warn); return; }
            if (!File.Exists(Settings.SelectedPath(store, "game_exe"))) { PickGame(); if (!File.Exists(Settings.SelectedPath(store, "game_exe"))) return; }
            Dictionary<string, string> env = Settings.Environment_(store, opts, larp);
            try
            {
                Directory.CreateDirectory(env["LARP_CACHE_DIR"]);
                Directory.CreateDirectory(env["LARP_DATA_DIR"]);
                Directory.CreateDirectory(Store.LogDir);
                Push();
                string arguments = Settings.Arguments(store, opts, env["LARP_CACHE_DIR"]);
                if (Settings.Value(store, opts, "close_on_play") == "on")
                {
                    int pid = Detached.Start(Start(larp, arguments, env), Path.Combine(Store.LogDir, "play.log"), Settings.Value(store, opts, "priority"));
                    // The launcher shows the start until the game's window is there (at most CloseWait), then closes.
                    ShowProgress(pid, true);
                    return;
                }
                // The last 8 logs are kept.
                string[] old = Directory.GetFiles(Store.LogDir, "larp-*.log");
                Array.Sort(old, StringComparer.Ordinal);
                for (int n = 0; n < old.Length - 7; n++) { try { File.Delete(old[n]); } catch (IOException) { } }
                logPath = Path.Combine(Store.LogDir, "larp-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                log = new StreamWriter(logPath, false, new UTF8Encoding(false));
                log.AutoFlush = true;
                List<string> parts = new List<string>();
                foreach (KeyValuePair<string, string> p in env) parts.Add(p.Key + "=" + p.Value);
                parts.Sort(StringComparer.Ordinal);
                log.WriteLine("# launcher " + Application.ProductVersion + "; display=" + Settings.Value(store, opts, "display") + " " + Settings.Value(store, opts, "window") + "; " + string.Join(" ", parts.ToArray()));
                log.WriteLine("> " + Path.GetFileName(larp) + " " + arguments);
                Process p2 = new Process();
                ProcessStartInfo i = Start(larp, arguments, env);
                i.CreateNoWindow = true;
                i.RedirectStandardOutput = true; i.RedirectStandardError = true;
                i.StandardOutputEncoding = Encoding.UTF8; i.StandardErrorEncoding = Encoding.UTF8;
                p2.StartInfo = i;
                StreamWriter w = log;
                DataReceivedEventHandler on = delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (w) { try { w.WriteLine(e.Data); } catch (ObjectDisposedException) { } }
                };
                p2.OutputDataReceived += on;
                p2.ErrorDataReceived += on;
                p2.Start();
                p2.BeginOutputReadLine(); p2.BeginErrorReadLine();
                game = p2;
                try
                {
                    string pr = Settings.Value(store, opts, "priority");
                    game.PriorityClass = pr == "high" ? ProcessPriorityClass.High : pr == "above" ? ProcessPriorityClass.AboveNormal : ProcessPriorityClass.Normal;
                }
                catch (Exception) { }
                window = IntPtr.Zero;
                placed = false;
                Busy(true);
                status.Text = L.T("Iniciando Vespera. La primera compilación de shaders puede tardar varios minutos. Registro: ") + logPath;
                ShowProgress(p2.Id, false);
                watch.Start();
            }
            catch (Exception e)
            {
                Ended(L.T("No se pudo iniciar Vespera: ") + e.Message, Tone.Warn);
            }
        }

        // ---- the start's progress ----

        LaunchProgress progress;
        readonly System.Windows.Forms.Timer progressWatch = new System.Windows.Forms.Timer();
        DateTime progressFrom;
        public static double CloseWait = 10;   // the tests' launcher closes sooner
        const double ShadersAfter = 8;

        // Over the window: the start's phases (starting, the shaders, opening the game) until the game's window
        // shows. `closing`: the launcher closes then, or after CloseWait seconds (it is not needed by the game);
        // else it stays and the progress goes when the window shows.
        void ShowProgress(int pid, bool closing)
        {
            if (progress == null)
            {
                progress = new LaunchProgress();
                progress.Bounds = ClientRectangle;
                Controls.Add(progress);
            }
            progress.Phase = 0;
            progress.Visible = true;
            progress.BringToFront();
            progressFrom = DateTime.Now;
            progressWatch.Stop();
            progressWatch.Interval = 250;
            progressWatch.Tick -= OnProgressTick;
            progressWatch.Tick += OnProgressTick;
            progressPid = pid;
            progressCloses = closing;
            progressWatch.Start();
        }

        int progressPid;
        bool progressCloses;
        DateTime windowAt = DateTime.MinValue;

        void OnProgressTick(object sender, EventArgs e)
        {
            double since = (DateTime.Now - progressFrom).TotalSeconds;
            bool gone = false, shown = false;
            try
            {
                using (Process p = Process.GetProcessById(progressPid))
                {
                    gone = p.HasExited;
                    shown = !gone && p.MainWindowHandle != IntPtr.Zero;
                }
            }
            catch (ArgumentException) { gone = true; }
            catch (InvalidOperationException) { gone = true; }
            if (shown && progress.Phase < 2) { progress.Phase = 2; windowAt = DateTime.Now; }
            else if (!shown && progress.Phase == 0 && since >= ShadersAfter) progress.Phase = 1;
            bool done = gone || (shown && (DateTime.Now - windowAt).TotalSeconds >= 1.5);
            if (progressCloses && (done || since >= CloseWait)) { progressWatch.Stop(); Close(); return; }
            if (!progressCloses && done) { progressWatch.Stop(); progress.Visible = false; }
        }

        void Ended(string text, Tone tone)
        {
            watch.Stop();
            progressWatch.Stop();
            if (progress != null) progress.Visible = false;
            if (game != null) { try { game.Dispose(); } catch (Exception) { } game = null; }
            if (log != null) { lock (log) { log.Dispose(); } log = null; }
            window = IntPtr.Zero;
            if (quitting) { Application.Exit(); return; }
            // What the F10 menu changed in this run shows in the rows.
            Pull();
            store.Save();
            Fill();
            Busy(false);
            status.Say(text, tone);
            WindowState = FormWindowState.Normal;
            Activate();
        }

        // The last "Error: ..." line larp wrote, with a space in front; "" if none.
        string LastError()
        {
            try
            {
                string found = "";
                using (FileStream f = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(f))
                {
                    string line;
                    while ((line = r.ReadLine()) != null)
                        if (line.StartsWith("Error: ", StringComparison.Ordinal)) found = line.Substring(7);
                }
                return found.Length > 0 ? " " + found : "";
            }
            catch (Exception) { return ""; }
        }

        // ---- while the game runs (every 250 ms) ----

        void Watch()
        {
            if (game == null) return;
            if (game.HasExited)
            {
                game.WaitForExit(); // Drain both redirected streams before closing the log.
                int code = 0;
                try { code = game.ExitCode; } catch (InvalidOperationException) { }
                Ended(L.F("Vespera terminó (código {0}).", code) + (code != 0 ? LastError() : "") + L.T(" Registro: ") + Path.GetFileName(logPath), code == 0 ? Tone.Info : Tone.Warn);
                return;
            }
            if (window == IntPtr.Zero)
            {
                game.Refresh();
                if (game.MainWindowHandle == IntPtr.Zero) return;
                window = game.MainWindowHandle;
                windowSeen = DateTime.Now;
                WindowState = FormWindowState.Minimized;
                return;
            }
            // Move a supervised window to the selected display once it is ready.
            double since = (DateTime.Now - windowSeen).TotalSeconds;
            if (!placed && since >= 2)
            {
                placed = true;
                Screen target = null;
                foreach (Screen s in Screen.AllScreens) if (s.DeviceName == Settings.Value(store, opts, "display")) target = s;
                if (target != null && Screen.FromHandle(window).DeviceName != target.DeviceName)
                {
                    Native.ShowWindow(window, 9);   // SW_RESTORE
                    Rectangle b = target.Bounds;
                    Native.SetWindowPos(window, IntPtr.Zero, b.X, b.Y, b.Width, b.Height, 0x0040);   // SWP_SHOWWINDOW
                }
            }

        }
    }

    // What few players change, in a window of its own: the rows of Group.Advanced, Further switches, the
    // folders, and the buttons for what Play otherwise does by itself.
    class AdvancedForm : ScaledForm
    {
        readonly Store store;
        readonly TextBox cacheBox, dataBox, streamlineBox, bindingsBox, extraBox;

        public AdvancedForm(MainForm main, Store store, Opt[] opts)
        {
            this.store = store;
            Text = L.T("Vespera · Ajustes avanzados");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Back;
            AutoScaleMode = AutoScaleMode.None;
            // Compact two-column layout sized to fit cleanly on 1080p at 125% DPI without shrinking or clipping.
            const int m = 24, pad = 18, leftW = 584, gap = 14, helpW = 316, w = leftW - 2 * pad, top = 76;
            const int rowsH = 344, foldersH = 186, pathLabelW = 148;
            Theme.Header(this, m, 20, L.T("AJUSTES AVANZADOS"), L.T("Opciones técnicas de memoria, vídeo, entrada y rutas de Vespera"));

            HelpPane help = new HelpPane();
            Section rows = new Section(L.T("Ajustes avanzados"), Theme.GearMark);
            GlassScroll rowsScroll = new GlassScroll();
            rowsScroll.SetBounds(pad - 4, 38, w + 8, rowsH - 52);
            int innerW = w - 18;
            OptionsPanel panel = new OptionsPanel(store, help, innerW, 240, Settings.In(opts, Group.Advanced), main.Push);
            panel.Location = new Point(4, 2);
            rowsScroll.Controls.Add(panel);
            rows.Controls.Add(rowsScroll);
            rows.SetBounds(m, top, leftW, rowsH);

            Section folders = new Section(L.T("Carpetas y archivos"), Theme.FolderMark);
            cacheBox = MainForm.PathRow(folders, L.T("Caché"), pad, 38, w, pathLabelW, delegate { PickFolder("cache_dir", L.T("Carpeta de cachés de Vespera (shaders y pipelines compilados). Cancela para volver al valor por defecto.")); });
            dataBox = MainForm.PathRow(folders, L.T("Datos"), pad, 38 + 34, w, pathLabelW, delegate { PickFolder("data_dir", L.T("Carpeta de partidas y settings.ini (también usada por F10). Cancela para volver al valor por defecto.")); });
            streamlineBox = MainForm.PathRow(folders, L.T("SDK de Streamline"), pad, 38 + 68, w, pathLabelW, PickStreamline);
            bindingsBox = MainForm.PathRow(folders, L.T("Controles (.ini)"), pad, 38 + 102, w, pathLabelW, PickBindings);
            folders.SetBounds(m, rows.Bottom + gap, leftW, foldersH);

            help.Place(m + leftW + gap, top, helpW, rowsH);

            Section extraCard = new Section(L.T("Variables extra"), Theme.ListMark);
            FieldBox extraField = new FieldBox(true);
            extraBox = extraField.Box;
            extraBox.ScrollBars = ScrollBars.Vertical;
            extraBox.Font = Theme.Mono;
            extraField.SetBounds(pad, 38, helpW - 2 * pad, foldersH - 54);
            extraBox.Text = store.Get("extra", "").Replace("\n", "\r\n");
            extraBox.Enter += delegate { help.Set(L.T("Variables extra"), L.T("Una línea CLAVE=valor (se añade LARP_ delante), por ejemplo REFLEX=boost. Tienen prioridad sobre las listas y bloquean esa opción en F10.")); };
            extraCard.Controls.Add(extraField);
            extraCard.SetBounds(m + leftW + gap, rows.Bottom + gap, helpW, foldersH);

            int y = folders.Bottom + 14;
            int x = m;
            // Each closes this window and is done by the main one, whose status line says how it went.
            Controls.Add(Do(help, ref x, y, 168, "Precompilar shaders", delegate { main.Precompile(null); },
                "Traduce shaders y compila los pipelines registrados en una ventana de consola con barra de progreso."));
            Controls.Add(Do(help, ref x, y, 126, "Memoria NVIDIA", main.ShaderHeap,
                "Reserva 2048 MiB para shaders en el controlador NVIDIA. Windows pedirá permisos de administrador."));
            Controls.Add(Do(help, ref x, y, 118, "Perfil ligero", main.LowEnd,
                "Ajuste rápido para equipos modestos: DLSS/FSR Rendimiento, texturas -1, 30 fps y sin generación de fotogramas."));
            Button close = Theme.Button(L.T("Cerrar"), true);
            close.SetBounds(m + leftW + gap + helpW - 110, y, 110, 32);
            close.Click += delegate { Close(); };
            Controls.AddRange(new Control[] { rows, folders, help, extraCard, close });
            ClientSize = new Size(leftW + gap + helpW + 2 * m, y + 32 + 18);
            CancelButton = close;
            ActiveControl = close;
            FormClosing += delegate { store.Set("extra", extraBox.Text.Replace("\r", "")); store.Save(); };
            ShowPaths();
        }

        // A button at x (moved on past it): its text in the help card while the mouse or the keyboard is on it.
        Button Do(HelpPane help, ref int x, int y, int width, string text, Action act, string about)
        {
            Button b = Theme.Button(L.T(text), false);
            b.SetBounds(x, y, width, 32);
            x += width + 8;
            EventHandler say = delegate { help.Set(L.T(text), L.T(about)); };
            b.MouseEnter += say;
            b.Enter += say;
            b.Click += delegate { Close(); act(); };
            return b;
        }

        void ShowPaths()
        {
            string larp = Settings.LarpExe();
            string root = larp != null ? Settings.Root(larp) : Path.GetDirectoryName(Application.ExecutablePath);
            cacheBox.Text = Settings.Folder(store, "cache_dir", L.F("(por defecto: {0})", Path.Combine(root, "cache")));
            dataBox.Text = Settings.Folder(store, "data_dir", L.F("(por defecto: {0})", Path.Combine(root, "data")));
            streamlineBox.Text = Settings.Folder(store, "streamline_dir", L.T("(carpeta streamline junto al ejecutable de Vespera)"));
            string bindings = Settings.SelectedPath(store, "bindings");
            bindingsBox.Text = bindings.Length > 0 && File.Exists(bindings) ? bindings : L.T("(controles predeterminados)");
        }

        // Cancel: back to the default.
        void PickFolder(string key, string about)
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = about;
                d.ShowNewFolderButton = true;
                Settings.SelectPath(store, key, d.ShowDialog(this) == DialogResult.OK ? Path.GetFullPath(d.SelectedPath) : "");
                store.Save();
                ShowPaths();
            }
        }

        // The folder of sl.interposer.dll: the folder given, or below it (an SDK's bin\x64).
        static string InterposerFolder(string folder, int depth)
        {
            try
            {
                if (File.Exists(Path.Combine(folder, "sl.interposer.dll"))) return folder;
                if (depth == 0) return null;
                foreach (string sub in Directory.GetDirectories(folder))
                {
                    string name = Path.GetFileName(sub).ToLowerInvariant();
                    if (name == "development" || name == "arm64" || name == "x86") continue;   // unsigned or other builds
                    string found = InterposerFolder(sub, depth - 1);
                    if (found != null) return found;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        // Cancel: larp's own place (a streamline folder beside larp.exe).
        void PickStreamline()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = L.T("Selecciona la carpeta del SDK de NVIDIA Streamline que contiene bin\\x64\\sl.interposer.dll, o la carpeta de la DLL. Si cancelas, se usará la carpeta streamline junto al ejecutable de Vespera.");
                d.ShowNewFolderButton = false;
                string found = "";
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    found = InterposerFolder(d.SelectedPath, 3);
                    if (found == null)
                    {
                        MessageBox.Show(this, L.T("No se encontró sl.interposer.dll en esa carpeta ni en sus subcarpetas."), "Vespera Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
                Settings.SelectPath(store, "streamline_dir", found);
                store.Save();
                ShowPaths();
            }
        }

        // larp's controls.ini (keys and mouse as a pad; mouse sensitivity and inverted Y are lines of it). Cancel: none.
        void PickBindings()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = L.T("Selecciona el archivo de controles de teclado y ratón (controls.ini). Si cancelas, se usarán los controles predeterminados.");
                d.Filter = L.T("Archivos de controles (*.ini)|*.ini|Todos los archivos (*.*)|*.*");
                Settings.SelectPath(store, "bindings", d.ShowDialog(this) == DialogResult.OK ? d.FileName : "");
                store.Save();
                ShowPaths();
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // What Play would start, for a look and for the tests: `vespera-launcher.exe --print-env > file`
            // (a window program: its text shows only where the output is redirected).
            if (args.Length > 0 && args[0] == "--print-env")
            {
                string larp = Settings.LarpExe();
                if (larp == null)
                {
                    Console.WriteLine("# Runtime not installed. Showing the package layout.");
                    larp = Path.Combine(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "bin"), "vespera.exe");
                }
                Console.Write(Settings.Describe(Store.Load(), Settings.Options(), larp));
                return;
            }
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // A copy in the temporary folder that puts an update in place (Updater.Begin), before the one-launcher
            // check: the launcher it replaces may still be closing.
            if (args.Length == 3 && args[0] == "--apply-update")
            {
                ApplyUpdate(args[1], args[2]);
                return;
            }
            L.Code = L.For(Store.Load().Get("language", ""));
            bool first;
            using (Mutex one = new Mutex(true, "VesperaLauncher-3f9a", out first))
            {
                if (!first)
                {
                    MessageBox.Show(L.T("Vespera Launcher ya está abierto."), "Vespera Launcher", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                // The first start: the language, the game and the essentials, before the main window.
                if (Setup.Needed(Store.Load()))
                {
                    Setup.Run();
                    L.Code = L.For(Store.Load().Get("language", ""));
                }
                Application.Run(new MainForm());
            }
        }

        static void ApplyUpdate(string root, string pid)
        {
            int id;
            string error = int.TryParse(pid, out id) ? Updater.Apply(root, id) : "bad process id";
            if (error == null) return;
            // The package's own settings (this copy runs from the temporary folder): its language for the message.
            if (Environment.GetEnvironmentVariable("LARP_LAUNCHER_DIR") == null) Environment.SetEnvironmentVariable("LARP_LAUNCHER_DIR", root);
            L.Code = L.For(Store.Load().Get("language", ""));
            MessageBox.Show(L.F("La actualización no se instaló: {0}", error), "Vespera Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            // The launcher as it is, so the player is not left without one.
            string launcher = Path.Combine(root, "vespera-launcher.exe");
            if (File.Exists(launcher))
                try { Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = false, WorkingDirectory = root }); }
                catch (Exception) { }
        }
    }
}
