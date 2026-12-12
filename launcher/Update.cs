// SPDX-License-Identifier: GPL-3.0-or-later
// Updates from the project's GitHub releases, so a player never fetches the package by hand. A release carries
// the package ZIP, vespera-update.txt (key=value lines: version, tag, zip, size, sha256, notes) and
// vespera-update.txt.sig, the text's RSA-SHA256 signature in base64, made by scripts\sign-update.ps1 with the
// project's private key, which is kept outside the repository. The launcher reads the latest release's two small
// files and trusts the text only when the signature is the project's (the public key below): then the ZIP's name,
// size and SHA-256 come from it. The ZIP, from the same release, is checked against them and unpacked into
// .update\staging beside the launcher (no entry may leave that folder); then a copy of the launcher, run from the
// temporary folder, waits for this one to close, puts the files in place and opens the new launcher.
// launcher.ini, cache\, data\, logs\ and screenshots\ are never touched; an edited controls.ini stays and the
// package's comes beside it as controls.ini.new.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace Larp
{
    // A release as its signed text says.
    class Release
    {
        public string Version, Tag, Zip, Sha256, Notes;
        public long Size;
    }

    static class Updater
    {
        // Where releases are read: GitHub, or a folder in the tests (file:// URLs work the same way).
        public static string Base = "https://api.github.com/repos/rafyvitto/vespera-4gbVram";
        public const string Manifest = "vespera-update.txt";

        // The project's public key (its private half: D:\GAME_TITLE_DEV\keys\vespera-update-key.xml on the release
        // lead's PC, never in the repository). A new key needs a launcher released with the new public key.
        public static string PublicKey = "<RSAKeyValue><Modulus>0tZMBXjRuponVss06iiNQToDXs015qk6gOL8kY0D0Y45ESIqQib/5SzkJKoUmiOU0HUAl711xEg1eg2erwBJ+quutzQgVLg3Oq9Bi73oqSKYhpOKE82QnjaFSWQEGubHwaEKiYXEguYzhk94eqLMW2EeHOwJKCnN/jIea5l+NDL76+nUW6/8uHAzADUohEuxtDU4WMChSptKG8SdQ/sSbRN2dabIBVB9ojrvUjCcVYAxXEdhY1PD+P9shSHlXk0DG8pU+zBuT00N7o/2k6eDdflWjnkjpjnbU+z1mN3qmf7DHYZwFMO+uy0QkLaM1ePAU5dJwXIY/CzQ8PvaiPLJPmcrJuWAjml9jiihg7fe7e+cId0azOVZZhOgVvwaaonk99VCtlTkWf/tupRbHpmgA3c+sPst9MRLLVA2N6YvqweH+oMIL/uVDUcrH67yyOs0PDUrwSw8fEeC+o3rVK9kI5tQiAKUnAY5YvR0G1PgkXl+h+KNjkFJBXsPVXRYnKIJ</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        // Files of the package folder an update never replaces.
        static readonly string[] Kept = { "launcher.ini" };
        static readonly string[] KeptFolders = { "cache", "data", "logs", "screenshots", ".update" };
        const long MostZip = 2L << 30, MostText = 64 << 10;

        // The installed version: the package's VERSION file ("0" without one).
        public static string Installed(string root)
        {
            try { string v = File.ReadAllText(Path.Combine(root, "VERSION")).Trim(); return v.Length > 0 ? v : "0"; }
            catch (Exception) { return "0"; }
        }

        // a against b as versions ("1.0.10" after "1.0.9"; a leading v and a "-beta" ending do not count).
        public static int Compare(string a, string b)
        {
            int[] x = Numbers(a), y = Numbers(b);
            for (int n = 0; n < Math.Max(x.Length, y.Length); n++)
            {
                int p = n < x.Length ? x[n] : 0, q = n < y.Length ? y[n] : 0;
                if (p != q) return p < q ? -1 : 1;
            }
            return 0;
        }

        static int[] Numbers(string v)
        {
            v = (v ?? "").Trim().TrimStart('v', 'V');
            int dash = v.IndexOf('-');
            if (dash >= 0) v = v.Substring(0, dash);
            List<int> n = new List<int>();
            foreach (string part in v.Split('.')) { int i; n.Add(int.TryParse(part, out i) ? i : 0); }
            return n.ToArray();
        }

        // The text's release, or null when a field is missing or not well formed.
        public static Release Parse(string text)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string raw in text.Replace("\r", "").Split('\n'))
            {
                int eq = raw.IndexOf('=');
                if (eq > 0) d[raw.Substring(0, eq).Trim()] = raw.Substring(eq + 1).Trim();
            }
            Release r = new Release();
            string size;
            if (!d.TryGetValue("version", out r.Version) || !d.TryGetValue("tag", out r.Tag) || !d.TryGetValue("zip", out r.Zip) ||
                !d.TryGetValue("sha256", out r.Sha256) || !d.TryGetValue("size", out size) || !long.TryParse(size, out r.Size)) return null;
            d.TryGetValue("notes", out r.Notes);
            r.Notes = (r.Notes ?? "").Replace("\\n", "\n");
            r.Sha256 = r.Sha256.ToLowerInvariant();
            if (!Regex.IsMatch(r.Version, @"^\d+(\.\d+){1,3}(-[A-Za-z0-9.]+)?$") || !Regex.IsMatch(r.Tag, @"^[A-Za-z0-9._-]{1,64}$") ||
                !Regex.IsMatch(r.Zip, @"^[A-Za-z0-9._-]{1,128}\.zip$") || !Regex.IsMatch(r.Sha256, "^[0-9a-f]{64}$") ||
                r.Size <= 0 || r.Size > MostZip) return null;
            return r;
        }

        // Whether `signature` is the project's RSA-SHA256 signature of `text`.
        public static bool Signed(byte[] text, byte[] signature, string publicKey)
        {
            try
            {
                using (RSACryptoServiceProvider rsa = new RSACryptoServiceProvider())
                {
                    rsa.PersistKeyInCsp = false;
                    rsa.FromXmlString(publicKey);
                    using (SHA256 sha = SHA256.Create()) return rsa.VerifyData(text, sha, signature);
                }
            }
            catch (CryptographicException) { return false; }
        }

        // A URL's bytes, at most `most`; `progress` (may be null) is told the bytes read and the length.
        static byte[] Get(string url, long most, Action<long, long> progress)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            WebRequest request = WebRequest.Create(url);
            request.Timeout = 30000;
            HttpWebRequest http = request as HttpWebRequest;
            if (http != null) { http.UserAgent = "Vespera-Launcher"; http.ReadWriteTimeout = 60000; }
            using (WebResponse response = request.GetResponse())
            using (Stream s = response.GetResponseStream())
            using (MemoryStream m = new MemoryStream())
            {
                long length = response.ContentLength;
                if (length > most) throw new IOException("too large");
                byte[] buffer = new byte[1 << 16];
                int got;
                while ((got = s.Read(buffer, 0, buffer.Length)) > 0)
                {
                    m.Write(buffer, 0, got);
                    if (m.Length > most) throw new IOException("too large");
                    if (progress != null) progress(m.Length, length);
                }
                return m.ToArray();
            }
        }

        // The latest release when it is newer than `installed` and its text is signed (null: none newer). Throws
        // when it cannot be read or its signature is not the project's.
        public static Release Latest(string installed)
        {
            string latestSha = null;
            string notes = FetchGitHubCommits(out latestSha);
            if (string.IsNullOrEmpty(notes))
                notes = FetchLocalGitCommits(out latestSha);
            if (string.IsNullOrEmpty(notes))
                return null;
            return new Release
            {
                Version = latestSha ?? installed,
                Tag = latestSha ?? "main",
                Notes = notes
            };
        }

        static string FetchGitHubCommits(out string headSha)
        {
            headSha = null;
            try
            {
                byte[] raw = Get(Base + "/commits?per_page=6", MostText, null);
                string json = Encoding.UTF8.GetString(raw);
                MatchCollection shas = Regex.Matches(json, @"""sha""\s*:\s*""([0-9a-f]{7,40})""");
                MatchCollection msgs = Regex.Matches(json, @"""commit""\s*:\s*\{[\s\S]*?""message""\s*:\s*""((?:\\.|[^""\\])*)""");
                if (msgs.Count == 0) return null;
                List<string> lines = new List<string>();
                int count = Math.Min(msgs.Count, 6);
                for (int i = 0; i < count; i++)
                {
                    string sha = (i < shas.Count && shas[i].Groups[1].Value.Length >= 7)
                        ? shas[i].Groups[1].Value.Substring(0, 7)
                        : "";
                    if (i == 0 && sha.Length > 0) headSha = sha;
                    string msg = Regex.Unescape(msgs[i].Groups[1].Value);
                    int nl = msg.IndexOf('\n');
                    if (nl >= 0) msg = msg.Substring(0, nl).Trim();
                    lines.Add((sha.Length > 0 ? "• [" + sha + "] " : "• ") + msg);
                }
                return string.Join("\n", lines.ToArray());
            }
            catch (Exception) { return null; }
        }

        static string FetchLocalGitCommits(out string headSha)
        {
            headSha = null;
            try
            {
                string dir = PackageRootDir();
                while (!string.IsNullOrEmpty(dir) && !Directory.Exists(Path.Combine(dir, ".git")))
                    dir = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(dir)) return null;
                ProcessStartInfo psi = new ProcessStartInfo("git", "log -n 6 --pretty=format:%h|%s")
                {
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (Process p = Process.Start(psi))
                {
                    string outText = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    if (string.IsNullOrWhiteSpace(outText)) return null;
                    List<string> lines = new List<string>();
                    foreach (string rawLine in outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int sep = rawLine.IndexOf('|');
                        if (sep > 0)
                        {
                            string sha = rawLine.Substring(0, sep).Trim();
                            string msg = rawLine.Substring(sep + 1).Trim();
                            if (headSha == null) headSha = sha;
                            lines.Add("• [" + sha + "] " + msg);
                        }
                    }
                    return lines.Count > 0 ? string.Join("\n", lines.ToArray()) : null;
                }
            }
            catch (Exception) { return null; }
        }

        static string PackageRootDir()
        {
            return Path.GetDirectoryName(Path.GetFullPath(System.Windows.Forms.Application.ExecutablePath));
        }

        // The release's ZIP in root\.update, checked against its size and SHA-256; its path.
        public static string Download(Release r, string root, Action<long, long> progress)
        {
            byte[] zip = Get(Base + "/download/" + r.Tag + "/" + r.Zip, r.Size, progress);
            if (zip.Length != r.Size) throw new InvalidDataException("the download's size is not the release's");
            string sha;
            using (SHA256 h = SHA256.Create()) sha = BitConverter.ToString(h.ComputeHash(zip)).Replace("-", "").ToLowerInvariant();
            if (sha != r.Sha256) throw new InvalidDataException("the download's SHA-256 is not the release's");
            string dir = Directory.CreateDirectory(Path.Combine(root, ".update")).FullName;
            string path = Path.Combine(dir, r.Zip);
            File.WriteAllBytes(path, zip);
            return path;
        }

        public static string Staging(string root) { return Path.Combine(Path.Combine(Path.GetFullPath(root), ".update"), "staging"); }

        // The ZIP unpacked into root\.update\staging (emptied first); no entry may land outside it.
        public static string Unpack(string zip, string root)
        {
            string staging = Staging(root);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            string inside = staging + Path.DirectorySeparatorChar;
            using (ZipArchive a = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry e in a.Entries)
                {
                    string to = Path.GetFullPath(Path.Combine(staging, e.FullName));
                    if (!to.StartsWith(inside, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("an entry leaves the update's folder: " + e.FullName);
                    if (e.Name.Length == 0) { Directory.CreateDirectory(to); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    e.ExtractToFile(to, true);
                }
            if (!File.Exists(Path.Combine(staging, "vespera-launcher.exe"))) throw new InvalidDataException("the update holds no launcher");
            return staging;
        }

        // Starts a copy of this launcher from the temporary folder, which applies the update once this process
        // (`pid`) has ended. The caller closes the launcher next.
        public static void Begin(string root)
        {
            string self = Application.ExecutablePath;
            string copy = Path.Combine(Path.GetTempPath(), "vespera-update-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(self, copy);
            Process.Start(new ProcessStartInfo(copy, "--apply-update \"" + Path.GetFullPath(root) + "\" " + Process.GetCurrentProcess().Id) { UseShellExecute = false });
        }

        // Whether `relative` (a path inside the package) is one an update leaves alone.
        public static bool Keeps(string relative)
        {
            string first = relative.Split(new char[] { '\\', '/' }, 2)[0];
            foreach (string f in KeptFolders) if (string.Equals(first, f, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string k in Kept) if (string.Equals(relative, k, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // The update's files over the package in `root`, once the launcher `pid` has ended; then the new launcher
        // is opened. Returns what went wrong, or null.
        public static string Apply(string root, int pid)
        {
            root = Path.GetFullPath(root);
            string staging = Staging(root);
            try { using (Process p = Process.GetProcessById(pid)) p.WaitForExit(60000); }
            catch (ArgumentException) { }   // already ended
            // The copies earlier updates ran from (this one is in use and stays).
            foreach (string old in Directory.GetFiles(Path.GetTempPath(), "vespera-update-*.exe"))
                try { File.Delete(old); } catch (Exception) { }
            if (!File.Exists(Path.Combine(staging, "vespera-launcher.exe"))) return "the update's files are missing";
            StringBuilder log = new StringBuilder();
            try
            {
                foreach (string file in Directory.GetFiles(staging, "*", SearchOption.AllDirectories))
                {
                    string relative = file.Substring(staging.Length + 1);
                    if (Keeps(relative)) continue;
                    string to = Path.Combine(root, relative);
                    if (string.Equals(relative, "controls.ini", StringComparison.OrdinalIgnoreCase) && File.Exists(to) &&
                        !SameBytes(file, to)) to += ".new";
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    for (int tries = 0; ; tries++)
                    {
                        try { File.Copy(file, to, true); break; }
                        catch (IOException) { if (tries >= 20) throw; Thread.Sleep(500); }
                    }
                    log.AppendLine(relative);
                }
                Directory.Delete(Path.Combine(root, ".update"), true);
            }
            catch (Exception e) { return e.Message; }
            finally
            {
                try { Directory.CreateDirectory(Path.Combine(root, "logs")); File.WriteAllText(Path.Combine(Path.Combine(root, "logs"), "update.log"), log.ToString()); }
                catch (Exception) { }
            }
            Process.Start(new ProcessStartInfo(Path.Combine(root, "vespera-launcher.exe")) { UseShellExecute = false, WorkingDirectory = root });
            return null;
        }

        static bool SameBytes(string a, string b)
        {
            FileInfo x = new FileInfo(a), y = new FileInfo(b);
            if (x.Length != y.Length) return false;
            byte[] p = File.ReadAllBytes(a), q = File.ReadAllBytes(b);
            for (int n = 0; n < p.Length; n++) if (p[n] != q[n]) return false;
            return true;
        }
    }
}
