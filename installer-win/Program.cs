using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace RunaCastInstaller
{
    internal static class NativeMethods
    {
        [DllImport("user32.dll")]
        internal static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        internal static void TryEnablePerMonitorV2Dpi()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (HANDLE)-4
                if (SetProcessDpiAwarenessContext(new IntPtr(-4)))
                {
                    return;
                }
            }
            catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        [DllImport("dwmapi.dll")]
        internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        internal static void TryEnableDarkTitleBar(IntPtr handle)
        {
            try
            {
                int useDark = 1;
                if (DwmSetWindowAttribute(handle, 20, ref useDark, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(handle, 19, ref useDark, sizeof(int));
                }
            }
            catch { }
        }
    }

    internal enum ClientKind
    {
        DiscordStable,
        DiscordPTB,
        DiscordCanary,
        DiscordCustom,
        Vesktop
    }

    internal sealed class DetectedClient
    {
        public ClientKind Kind;
        public string Id;
        public string DisplayName;
        public string Subtitle;
        public string RootPath;
        public string AppDir;
        public string UpdateExePath;
        public string ProcessName;
        public string ExeName;
        public bool IsPatched;
        public bool HasOpenAsar;
        public bool Selected = true;
    }

    internal sealed class RemoteManifest
    {
        public string Version;
        public string VencordVersion;
        public string Notes;
        public string ZipSha256;
        public long ZipSize;
    }

    internal sealed class InstallOptions
    {
        public string BaseUrl = "https://runacast.pages.dev/dl/rc_753d02a8e3d13eedf52b2659a99ed916";
        public bool InstallOpenAsar = false;
        public bool InstallBootGuard = false;
        public bool InstallTheme = true;
        public bool Relaunch = true;
        public bool ForceVesktop = true;
    }

    internal static class AsarEngine
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal static void WriteUtf8NoBom(string path, string text)
        {
            File.WriteAllText(path, text, Utf8NoBom);
        }

        internal static void MoveFileWithRetry(string source, string destination, int attempts = 8)
        {
            string backup = destination + ".runacast.bak";
            for (int i = 1; i <= attempts; i++)
            {
                bool movedOld = false;
                try
                {
                    if (!File.Exists(source))
                        throw new FileNotFoundException("Arquivo de origem nao encontrado.", source);

                    if (File.Exists(destination))
                    {
                        if (File.Exists(backup))
                        {
                            try { File.Delete(backup); } catch { }
                        }
                        File.Move(destination, backup);
                        movedOld = true;
                    }

                    File.Move(source, destination);

                    if (movedOld && File.Exists(backup))
                    {
                        try { File.Delete(backup); } catch { }
                    }
                    return;
                }
                catch
                {
                    if (movedOld && !File.Exists(destination) && File.Exists(backup))
                    {
                        try { File.Move(backup, destination); } catch { }
                    }
                    if (i >= attempts) throw;
                    Thread.Sleep(350);
                }
            }
        }

        internal static void CopyFileAtomicWithRetry(string source, string destination, int attempts = 8)
        {
            string tmp = destination + ".runacast.tmp";
            try
            {
                for (int i = 1; i <= attempts; i++)
                {
                    try
                    {
                        File.Copy(source, tmp, true);
                        break;
                    }
                    catch
                    {
                        if (i >= attempts) throw;
                        Thread.Sleep(350);
                    }
                }
                MoveFileWithRetry(tmp, destination, attempts);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        internal static void WriteBytesAtomic(string path, byte[] bytes)
        {
            string tmp = path + ".runacast.tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                MoveFileWithRetry(tmp, path);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        internal static bool IsValidAsar(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length < 16) return false;
                byte[] hdr = new byte[4];
                using (var fs = File.OpenRead(path))
                {
                    if (fs.Read(hdr, 0, 4) != 4) return false;
                }
                return hdr[0] == 4 && hdr[1] == 0 && hdr[2] == 0 && hdr[3] == 0;
            }
            catch { return false; }
        }

        internal static bool IsVencordAsar(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length < 16 || fi.Length > 8192) return false;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 16 || bytes[0] != 4 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
                    return false;
                string raw = Encoding.ASCII.GetString(bytes);
                return raw.Contains("patcher.js");
            }
            catch { return false; }
        }

        internal static bool IsOpenAsar(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length <= 8192 || fi.Length >= 524288) return false;
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 16 || bytes[0] != 4 || bytes[1] != 0 || bytes[2] != 0 || bytes[3] != 0)
                    return false;
                string raw = Encoding.ASCII.GetString(bytes);
                return raw.Contains("OpenAsar") || raw.Contains("oaVersion");
            }
            catch { return false; }
        }

        internal static bool IsVanillaAsar(string path)
        {
            if (!IsValidAsar(path) || IsVencordAsar(path) || IsOpenAsar(path)) return false;
            try { return new FileInfo(path).Length > 1048576; }
            catch { return false; }
        }

        internal static bool IsVencordPatched(string appDir)
        {
            if (string.IsNullOrEmpty(appDir)) return false;
            string appAsar = Path.Combine(appDir, "resources", "app.asar");
            string origAsar = Path.Combine(appDir, "resources", "_app.asar");
            return IsVencordAsar(appAsar) && IsValidAsar(origAsar) && !IsVencordAsar(origAsar);
        }

        internal static bool NeedsRepair(string appDir)
        {
            if (string.IsNullOrEmpty(appDir)) return false;
            string resDir = Path.Combine(appDir, "resources");
            string appAsar = Path.Combine(resDir, "app.asar");
            string origAsar = Path.Combine(resDir, "_app.asar");
            string backupAsar = Path.Combine(resDir, "app.asar.backup");
            if (!File.Exists(appAsar) && !File.Exists(origAsar)) return false;
            if (!IsVencordPatched(appDir)) return true;
            if (IsOpenAsar(origAsar) && IsVanillaAsar(backupAsar)) return true;
            return false;
        }

        internal static byte[] BuildVencordAsarStub(string patcherPath)
        {
            string escaped = patcherPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
            byte[] indexBytes = Utf8NoBom.GetBytes("require(\"" + escaped + "\")");
            byte[] pkgBytes = Utf8NoBom.GetBytes("{\n\t\"name\": \"discord\",\n\t\"main\": \"index.js\"\n}");
            string headerJson = "{\"files\":{\"index.js\":{\"size\":" + indexBytes.Length +
                                ",\"offset\":\"0\"},\"package.json\":{\"size\":" + pkgBytes.Length +
                                ",\"offset\":\"" + indexBytes.Length + "\"}}}";
            byte[] headerBytes = Utf8NoBom.GetBytes(headerJson);
            int padLen = (4 - (headerBytes.Length % 4)) % 4;
            int paddedLen = headerBytes.Length + padLen;

            using (var ms = new MemoryStream())
            {
                uint[] hdrUints = new uint[]
                {
                    4u,
                    (uint)(paddedLen + 8),
                    (uint)(paddedLen + 4),
                    (uint)headerBytes.Length
                };
                foreach (uint u in hdrUints)
                {
                    byte[] b = BitConverter.GetBytes(u);
                    ms.Write(b, 0, 4);
                }
                ms.Write(headerBytes, 0, headerBytes.Length);
                if (padLen > 0)
                {
                    ms.Write(new byte[padLen], 0, padLen);
                }
                ms.Write(indexBytes, 0, indexBytes.Length);
                ms.Write(pkgBytes, 0, pkgBytes.Length);
                return ms.ToArray();
            }
        }

        internal static void InstallVencordPatch(
            string appDir,
            string patcherPath,
            bool installOpenAsar,
            string openAsarCachePath,
            Action<string> log)
        {
            string resDir = Path.Combine(appDir, "resources");
            string appAsar = Path.Combine(resDir, "app.asar");
            string origAsar = Path.Combine(resDir, "_app.asar");
            string backupAsar = Path.Combine(resDir, "app.asar.backup");

            if (!File.Exists(appAsar) && !File.Exists(origAsar))
                throw new InvalidOperationException("app.asar nao encontrado em " + resDir);
            if (!File.Exists(patcherPath))
                throw new InvalidOperationException("patcher.js nao encontrado em " + patcherPath);

            // Remove legacy unpacked resources\app Vencord folder if present
            string legacyAppDir = Path.Combine(resDir, "app");
            if (Directory.Exists(legacyAppDir))
            {
                string legacyIdx = Path.Combine(legacyAppDir, "index.js");
                if (File.Exists(legacyIdx))
                {
                    try
                    {
                        if (File.ReadAllText(legacyIdx, Encoding.UTF8).Contains("patcher.js"))
                        {
                            Directory.Delete(legacyAppDir, true);
                        }
                    }
                    catch { }
                }
            }

            // Clean bogus non-vanilla app.asar.backup (e.g. Vencord stub copied by OpenAsar's auto-updater)
            if (File.Exists(backupAsar) && !IsVanillaAsar(backupAsar))
            {
                try { File.Delete(backupAsar); } catch { }
            }

            byte[] stubBytes = BuildVencordAsarStub(patcherPath);

            if (!File.Exists(appAsar))
            {
                if (IsValidAsar(origAsar) && !IsVencordAsar(origAsar))
                {
                    if (!installOpenAsar && IsOpenAsar(origAsar) && IsVanillaAsar(backupAsar))
                    {
                        MoveFileWithRetry(backupAsar, origAsar);
                        log("OpenAsar removido — Discord original restaurado em _app.asar.");
                    }
                    WriteBytesAtomic(appAsar, stubBytes);
                }
                else
                {
                    throw new InvalidOperationException("Estado inconsistente em " + resDir + " (app.asar ausente e _app.asar invalido).");
                }
            }
            else if (IsVencordAsar(appAsar))
            {
                if (!IsValidAsar(origAsar) || IsVencordAsar(origAsar))
                {
                    if (IsValidAsar(backupAsar) && !IsVencordAsar(backupAsar))
                    {
                        File.Copy(backupAsar, origAsar, true);
                    }
                    else
                    {
                        throw new InvalidOperationException("_app.asar ausente ou invalido em " + resDir);
                    }
                }
                if (!installOpenAsar && IsOpenAsar(origAsar) && IsVanillaAsar(backupAsar))
                {
                    MoveFileWithRetry(backupAsar, origAsar);
                    log("OpenAsar removido — Discord original restaurado em _app.asar.");
                }
                WriteBytesAtomic(appAsar, stubBytes);
            }
            else if (IsOpenAsar(appAsar))
            {
                if (!installOpenAsar && IsVanillaAsar(origAsar))
                {
                    // OpenAsar overwrote app.asar while clean vanilla Discord is intact in _app.asar — purge OpenAsar!
                    WriteBytesAtomic(appAsar, stubBytes);
                    log("OpenAsar removido de app.asar — Discord original preservado em _app.asar.");
                }
                else if (!installOpenAsar && IsVanillaAsar(backupAsar))
                {
                    MoveFileWithRetry(backupAsar, origAsar);
                    WriteBytesAtomic(appAsar, stubBytes);
                    log("OpenAsar removido — Discord original restaurado de app.asar.backup.");
                }
                else
                {
                    if (IsVanillaAsar(origAsar))
                    {
                        if (!IsVanillaAsar(backupAsar)) File.Copy(origAsar, backupAsar, true);
                    }
                    MoveFileWithRetry(appAsar, origAsar);
                    WriteBytesAtomic(appAsar, stubBytes);
                }
            }
            else if (IsValidAsar(appAsar))
            {
                MoveFileWithRetry(appAsar, origAsar);
                WriteBytesAtomic(appAsar, stubBytes);
            }
            else
            {
                if (IsValidAsar(origAsar) && !IsVencordAsar(origAsar))
                {
                    WriteBytesAtomic(appAsar, stubBytes);
                }
                else if (IsValidAsar(backupAsar) && !IsVencordAsar(backupAsar))
                {
                    File.Copy(backupAsar, origAsar, true);
                    WriteBytesAtomic(appAsar, stubBytes);
                }
                else
                {
                    throw new InvalidOperationException("app.asar invalido ou corrompido em " + resDir);
                }
            }

            // Best-effort OpenAsar into _app.asar (never touches app.asar)
            if (installOpenAsar && IsVencordAsar(appAsar) && File.Exists(origAsar) && !IsOpenAsar(origAsar))
            {
                string oaTmp = Path.Combine(resDir, "openasar.runacast.tmp");
                try
                {
                    string oaSource = null;
                    if (!string.IsNullOrEmpty(openAsarCachePath) && IsValidOpenAsarPackage(openAsarCachePath))
                    {
                        oaSource = openAsarCachePath;
                    }
                    else
                    {
                        log("Baixando OpenAsar opcional (validando host, tamanho e estrutura ASAR)...");
                        InstallerCore.DownloadFileWithAllowlist(
                            "https://github.com/GooseMod/OpenAsar/releases/download/nightly/app.asar",
                            oaTmp,
                            25000,
                            512 * 1024);
                        if (IsValidOpenAsarPackage(oaTmp))
                        {
                            string oaSha = InstallerCore.ComputeSha256(oaTmp);
                            log("OpenAsar validado (SHA-256: " + oaSha.Substring(0, 16) + "...).");
                            if (!string.IsNullOrEmpty(openAsarCachePath))
                            {
                                try { File.Copy(oaTmp, openAsarCachePath, true); } catch { }
                            }
                            oaSource = oaTmp;
                        }
                    }

                    if (!string.IsNullOrEmpty(oaSource))
                    {
                        long origLen = new FileInfo(origAsar).Length;
                        if (origLen > 1048576)
                        {
                            bool hasVanilla = IsValidAsar(backupAsar) && new FileInfo(backupAsar).Length > 1048576;
                            if (!hasVanilla) File.Copy(origAsar, backupAsar, true);
                        }
                        if (string.Equals(oaSource, oaTmp, StringComparison.OrdinalIgnoreCase))
                        {
                            MoveFileWithRetry(oaTmp, origAsar);
                        }
                        else
                        {
                            File.Copy(oaSource, oaTmp, true);
                            MoveFileWithRetry(oaTmp, origAsar);
                        }
                        log("OpenAsar aplicado com backup do Discord original.");
                    }
                    else
                    {
                        log("[AVISO] OpenAsar falhou na validacao — mantendo Discord original.");
                    }
                }
                catch (Exception ex)
                {
                    log("[AVISO] OpenAsar indisponivel agora (" + ex.Message + ") — RunaCast continua funcionando normalmente.");
                }
                finally
                {
                    try { if (File.Exists(oaTmp)) File.Delete(oaTmp); } catch { }
                }
            }

            if (!IsVencordPatched(appDir))
                throw new InvalidOperationException("Verificacao final do patch Vencord falhou em " + resDir);
        }

        internal static bool IsValidOpenAsarPackage(string path)
        {
            if (!IsValidAsar(path) || !IsOpenAsar(path)) return false;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 24 || bytes.Length >= 524288) return false;
                uint pickleSize = BitConverter.ToUInt32(bytes, 4);
                uint headerStrLen = BitConverter.ToUInt32(bytes, 12);
                if (headerStrLen < 12 || headerStrLen > 262144) return false;
                if (16L + headerStrLen > bytes.Length) return false;
                if (pickleSize < headerStrLen + 4) return false;
                string headerJson = Encoding.UTF8.GetString(bytes, 16, (int)headerStrLen);
                var js = new JavaScriptSerializer();
                var parsed = js.Deserialize<Dictionary<string, object>>(headerJson);
                return parsed != null && parsed.ContainsKey("files");
            }
            catch { return false; }
        }

        internal static bool UninstallVencordPatch(string appDir, Action<string> log)
        {
            if (string.IsNullOrEmpty(appDir) || !Directory.Exists(appDir)) return false;
            string resDir = Path.Combine(appDir, "resources");
            if (!Directory.Exists(resDir)) return false;

            string appAsar = Path.Combine(resDir, "app.asar");
            string origAsar = Path.Combine(resDir, "_app.asar");
            string backupAsar = Path.Combine(resDir, "app.asar.backup");
            string legacyAppDir = Path.Combine(resDir, "app");

            bool restored = false;

            if (Directory.Exists(legacyAppDir))
            {
                string legacyIdx = Path.Combine(legacyAppDir, "index.js");
                if (File.Exists(legacyIdx))
                {
                    try
                    {
                        if (File.ReadAllText(legacyIdx, Encoding.UTF8).Contains("patcher.js"))
                        {
                            Directory.Delete(legacyAppDir, true);
                            restored = true;
                        }
                    }
                    catch { }
                }
            }

            if (File.Exists(backupAsar) && !IsVanillaAsar(backupAsar))
            {
                try { File.Delete(backupAsar); } catch { }
            }

            if (IsVanillaAsar(backupAsar))
            {
                MoveFileWithRetry(backupAsar, appAsar);
                if (IsValidAsar(appAsar) && !IsVencordAsar(appAsar) && File.Exists(origAsar))
                {
                    try { File.Delete(origAsar); } catch { }
                }
                restored = true;
            }
            else if (IsValidAsar(origAsar) && !IsVencordAsar(origAsar))
            {
                MoveFileWithRetry(origAsar, appAsar);
                restored = true;
            }
            else if (IsVencordAsar(appAsar))
            {
                log("[AVISO] Backup original nao encontrado em " + appDir + " — reinstale o Discord se necessario.");
            }

            return restored;
        }
    }

    internal sealed class TimeoutWebClient : WebClient
    {
        private readonly int _timeoutMs;
        public TimeoutWebClient(int timeoutMs) { _timeoutMs = timeoutMs; }

        protected override WebRequest GetWebRequest(Uri address)
        {
            var req = base.GetWebRequest(address);
            if (req != null)
            {
                req.Timeout = _timeoutMs;
                var http = req as HttpWebRequest;
                if (http != null)
                {
                    http.ReadWriteTimeout = _timeoutMs;
                    http.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                }
            }
            return req;
        }
    }

    internal static class InstallerCore
    {
        internal const string InstallerVersion = "2.3.0";
        private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string BootGuardRegName = "RunaCastGuard";
        private const long MaxZipEntryBytes = 32L * 1024 * 1024;
        private const long MaxZipTotalBytes = 64L * 1024 * 1024;
        private static readonly HashSet<string> AllowedUpdateExactHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "runacast.pages.dev",
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "codeload.github.com"
        };
        private static readonly string[] AllowedUpdateHostSuffixes = new[]
        {
            ".r2.cloudflarestorage.com",
            ".githubusercontent.com"
        };
        private static readonly HashSet<string> AllowedZipEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "patcher.js",
            "preload.js",
            "renderer.js",
            "renderer.css",
            "vencordDesktopMain.js",
            "vencordDesktopPreload.js",
            "vencordDesktopRenderer.js",
            "vencordDesktopRenderer.css",
            "runacast-audio.exe",
            "runacast-video.exe",
            "RunaMidnight24.theme.css"
        };

        static InstallerCore()
        {
            try
            {
                // TLS 1.2 + TLS 1.3 (12288)
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288;
            }
            catch
            {
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            }
        }

        internal static bool IsAllowedUpdateHost(string host)
        {
            string h = (host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(h)) return false;
            IPAddress parsedIp;
            if (IPAddress.TryParse(h, out parsedIp) || h.Contains(":") || h.StartsWith("["))
                return false;
            if (AllowedUpdateExactHosts.Contains(h)) return true;
            foreach (string suffix in AllowedUpdateHostSuffixes)
            {
                if (h.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && h.Length > suffix.Length)
                    return true;
            }
            return false;
        }

        internal static Uri ValidateAllowedHttpsUri(string rawUrl)
        {
            Uri uri;
            if (!Uri.TryCreate((rawUrl ?? "").Trim(), UriKind.Absolute, out uri))
                throw new InvalidOperationException("URL invalida: " + rawUrl);
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Apenas HTTPS e permitido para downloads.");
            if (!string.IsNullOrEmpty(uri.UserInfo))
                throw new InvalidOperationException("URLs com credenciais embutidas nao sao permitidas.");
            if (!IsAllowedUpdateHost(uri.Host))
                throw new InvalidOperationException("Host nao autorizado para download: " + uri.Host);
            return uri;
        }

        private static byte[] DownloadBytesWithAllowlist(string rawUrl, int timeoutMs, long maxBytes, int maxRedirects = 5)
        {
            Uri current = ValidateAllowedHttpsUri(rawUrl);
            for (int hop = 0; hop <= maxRedirects; hop++)
            {
                var req = (HttpWebRequest)WebRequest.Create(current);
                req.Method = "GET";
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                req.UserAgent = "RunaCast-Universal-Installer/" + InstallerVersion;
                req.Headers.Add("Cache-Control", "no-cache");

                HttpWebResponse resp = null;
                try
                {
                    try
                    {
                        resp = (HttpWebResponse)req.GetResponse();
                    }
                    catch (WebException wex)
                    {
                        resp = wex.Response as HttpWebResponse;
                        if (resp == null) throw;
                    }

                    int code = (int)resp.StatusCode;
                    if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                    {
                        string loc = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(loc) || hop >= maxRedirects)
                            throw new InvalidOperationException("Redirecionamento HTTP invalido ou excessivo.");
                        Uri nextUri;
                        if (!Uri.TryCreate(current, loc, out nextUri))
                            throw new InvalidOperationException("URL de redirecionamento invalida.");
                        current = ValidateAllowedHttpsUri(nextUri.AbsoluteUri);
                        continue;
                    }

                    if (code < 200 || code >= 300)
                        throw new InvalidOperationException("Servidor retornou HTTP " + code + ".");

                    if (resp.ContentLength > 0 && resp.ContentLength > maxBytes)
                        throw new InvalidOperationException("Download excedeu o limite maximo seguro (" + maxBytes + " bytes).");

                    using (var stream = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        if (stream == null)
                            throw new InvalidOperationException("Resposta HTTP vazia.");
                        byte[] buf = new byte[16384];
                        long total = 0;
                        int read;
                        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += read;
                            if (total > maxBytes)
                                throw new InvalidOperationException("Download excedeu o limite maximo seguro (" + maxBytes + " bytes).");
                            ms.Write(buf, 0, read);
                        }
                        return ms.ToArray();
                    }
                }
                finally
                {
                    if (resp != null) resp.Dispose();
                }
            }
            throw new InvalidOperationException("Limite de redirecionamentos excedido.");
        }

        internal static string DownloadStringWithAllowlist(string rawUrl, int timeoutMs, long maxBytes = 512 * 1024)
        {
            byte[] data = DownloadBytesWithAllowlist(rawUrl, timeoutMs, maxBytes);
            return Encoding.UTF8.GetString(data);
        }

        internal static void DownloadFileWithAllowlist(string rawUrl, string destPath, int timeoutMs, long maxBytes = 32L * 1024 * 1024)
        {
            byte[] data = DownloadBytesWithAllowlist(rawUrl, timeoutMs, maxBytes);
            File.WriteAllBytes(destPath, data);
        }

        internal static TimeoutWebClient CreateWebClient(int timeoutMs)
        {
            var wc = new TimeoutWebClient(timeoutMs);
            wc.Encoding = Encoding.UTF8;
            wc.Headers.Add("User-Agent", "RunaCast-Universal-Installer/" + InstallerVersion);
            wc.Headers.Add("Cache-Control", "no-cache");
            return wc;
        }

        internal static string GetNewestDiscordAppDir(string branchRoot)
        {
            if (string.IsNullOrEmpty(branchRoot) || !Directory.Exists(branchRoot)) return null;
            string[] dirs;
            try { dirs = Directory.GetDirectories(branchRoot, "app-*"); }
            catch { return null; }
            if (dirs.Length == 0) return null;

            return dirs
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(di =>
                {
                    string raw = Regex.Replace(di.Name, "^app-", "");
                    Version v;
                    return Version.TryParse(raw, out v) ? v : new Version(0, 0, 0, 0);
                })
                .ThenByDescending(di => di.LastWriteTimeUtc)
                .Select(di => di.FullName)
                .FirstOrDefault(dir =>
                {
                    string res = Path.Combine(dir, "resources");
                    return File.Exists(Path.Combine(res, "app.asar")) || File.Exists(Path.Combine(res, "_app.asar"));
                });
        }

        internal static List<DetectedClient> DetectAllClients(IEnumerable<string> extraCustomPaths = null)
        {
            var list = new List<DetectedClient>();
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            var branches = new[]
            {
                new { Kind = ClientKind.DiscordStable, Folder = "Discord", Display = "Discord", Proc = "Discord", Exe = "Discord.exe" },
                new { Kind = ClientKind.DiscordPTB, Folder = "DiscordPTB", Display = "Discord PTB", Proc = "DiscordPTB", Exe = "DiscordPTB.exe" },
                new { Kind = ClientKind.DiscordCanary, Folder = "DiscordCanary", Display = "Discord Canary", Proc = "DiscordCanary", Exe = "DiscordCanary.exe" }
            };

            foreach (var b in branches)
            {
                string root = Path.Combine(localAppData, b.Folder);
                string appDir = GetNewestDiscordAppDir(root);
                if (string.IsNullOrEmpty(appDir)) continue;
                string res = Path.Combine(appDir, "resources");
                if (!File.Exists(Path.Combine(res, "app.asar")) && !File.Exists(Path.Combine(res, "_app.asar")))
                    continue;

                bool patched = AsarEngine.IsVencordPatched(appDir);
                bool hasOa = AsarEngine.IsOpenAsar(Path.Combine(res, "_app.asar")) || AsarEngine.IsOpenAsar(Path.Combine(res, "app.asar"));
                string verLabel = Path.GetFileName(appDir);

                list.Add(new DetectedClient
                {
                    Kind = b.Kind,
                    Id = b.Folder.ToLowerInvariant(),
                    DisplayName = b.Display,
                    Subtitle = verLabel + "  •  " + root,
                    RootPath = root,
                    AppDir = appDir,
                    UpdateExePath = Path.Combine(root, "Update.exe"),
                    ProcessName = b.Proc,
                    ExeName = b.Exe,
                    IsPatched = patched,
                    HasOpenAsar = hasOa,
                    Selected = true
                });
            }

            // Detect Windows Vesktop
            string vesktopConfig = Path.Combine(appData, "vesktop");
            string[] vesktopExeCandidates = new[]
            {
                Path.Combine(localAppData, "Programs", "vesktop", "Vesktop.exe"),
                Path.Combine(localAppData, "vesktop", "Vesktop.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Vesktop", "Vesktop.exe")
            };
            string vesktopExe = vesktopExeCandidates.FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(vesktopExe) || File.Exists(Path.Combine(vesktopConfig, "state.json")))
            {
                string distDir = Path.Combine(vesktopConfig, "runacast-win-dist");
                bool vPatched = IsVesktopPointingToRunaCast(vesktopConfig, distDir);
                list.Add(new DetectedClient
                {
                    Kind = ClientKind.Vesktop,
                    Id = "vesktop",
                    DisplayName = "Vesktop",
                    Subtitle = vesktopExe != null ? ("Vesktop Windows  •  " + Path.GetDirectoryName(vesktopExe)) : ("Config detectada  •  " + vesktopConfig),
                    RootPath = vesktopConfig,
                    AppDir = vesktopConfig,
                    UpdateExePath = vesktopExe,
                    ProcessName = "Vesktop",
                    ExeName = "Vesktop.exe",
                    IsPatched = vPatched,
                    HasOpenAsar = false,
                    Selected = true
                });
            }

            // Custom Discord folders added by user
            if (extraCustomPaths != null)
            {
                foreach (string rawPath in extraCustomPaths)
                {
                    var custom = TryResolveCustomDiscord(rawPath);
                    if (custom != null && !list.Any(c => string.Equals(c.AppDir, custom.AppDir, StringComparison.OrdinalIgnoreCase)))
                    {
                        list.Add(custom);
                    }
                }
            }

            return list;
        }

        internal static DetectedClient TryResolveCustomDiscord(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return null;
            string appDir = null;
            if (File.Exists(Path.Combine(folderPath, "resources", "app.asar")) || File.Exists(Path.Combine(folderPath, "resources", "_app.asar")))
            {
                appDir = folderPath;
            }
            else
            {
                appDir = GetNewestDiscordAppDir(folderPath);
            }
            if (string.IsNullOrEmpty(appDir)) return null;

            string res = Path.Combine(appDir, "resources");
            if (!File.Exists(Path.Combine(res, "app.asar")) && !File.Exists(Path.Combine(res, "_app.asar")))
                return null;

            bool patched = AsarEngine.IsVencordPatched(appDir);
            bool hasOa = AsarEngine.IsOpenAsar(Path.Combine(res, "_app.asar")) || AsarEngine.IsOpenAsar(Path.Combine(res, "app.asar"));
            string root = Path.GetDirectoryName(appDir) ?? appDir;

            return new DetectedClient
            {
                Kind = ClientKind.DiscordCustom,
                Id = "custom_" + Math.Abs(appDir.ToLowerInvariant().GetHashCode()),
                DisplayName = "Discord (Pasta personalizada)",
                Subtitle = appDir,
                RootPath = root,
                AppDir = appDir,
                UpdateExePath = File.Exists(Path.Combine(root, "Update.exe")) ? Path.Combine(root, "Update.exe") : null,
                ProcessName = "Discord",
                ExeName = "Discord.exe",
                IsPatched = patched,
                HasOpenAsar = hasOa,
                Selected = true
            };
        }

        internal static bool IsVesktopPointingToRunaCast(string vesktopRoot, string expectedDist)
        {
            try
            {
                string stateFile = Path.Combine(vesktopRoot, "state.json");
                if (!File.Exists(stateFile)) return false;
                var js = new JavaScriptSerializer();
                var dict = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(stateFile, Encoding.UTF8));
                if (dict == null || !dict.ContainsKey("vencordDir") || dict["vencordDir"] == null) return false;
                string cur = dict["vencordDir"].ToString();
                return string.Equals(Path.GetFullPath(cur), Path.GetFullPath(expectedDist), StringComparison.OrdinalIgnoreCase)
                       && File.Exists(Path.Combine(expectedDist, "vencordDesktopMain.js"));
            }
            catch { return false; }
        }

        internal static RemoteManifest FetchRemoteManifest(string baseUrl)
        {
            string normalized = (baseUrl ?? "").Trim().TrimEnd('/');
            ValidateAllowedHttpsUri(normalized);
            string url = normalized + "/latest.json";
            string raw = DownloadStringWithAllowlist(url, 20000, 512 * 1024);
            var js = new JavaScriptSerializer();
            var dict = js.Deserialize<Dictionary<string, object>>(raw);
            if (dict == null) throw new InvalidOperationException("Manifesto remoto invalido.");

            string sha = GetDictStr(dict, "zipSha256").Trim().ToLowerInvariant();
            if (!Regex.IsMatch(sha, "^[a-f0-9]{64}$"))
                throw new InvalidOperationException("Manifesto remoto sem hash SHA-256 valido.");

            long sz = 0;
            if (dict.ContainsKey("zipSize") && dict["zipSize"] != null)
                long.TryParse(dict["zipSize"].ToString(), out sz);

            return new RemoteManifest
            {
                Version = GetDictStr(dict, "version").Trim(),
                VencordVersion = GetDictStr(dict, "vencordVersion").Trim(),
                Notes = GetDictStr(dict, "notes").Trim(),
                ZipSha256 = sha,
                ZipSize = sz
            };
        }

        private static string GetDictStr(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict.TryGetValue(key, out val) && val != null ? val.ToString() : "";
        }

        internal static string ComputeSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static HashSet<string> CloseTargetProcesses(List<DetectedClient> clients, Action<string> log)
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var procNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "runacast-audio", "runacast-video" };
            foreach (var c in clients)
            {
                if (!string.IsNullOrEmpty(c.ProcessName)) procNames.Add(c.ProcessName);
            }

            // 1. Request graceful close first (friendlier to Windows & AV behavioral heuristics)
            foreach (string name in procNames)
            {
                try
                {
                    var procs = Process.GetProcessesByName(name);
                    if (procs.Length > 0)
                    {
                        running.Add(name);
                        log("Fechando " + name + " (" + procs.Length + " processo(s))...");
                        foreach (var p in procs)
                        {
                            try { p.CloseMainWindow(); } catch { }
                            try { p.Dispose(); } catch { }
                        }
                    }
                }
                catch { }
            }

            if (running.Count > 0)
            {
                // Wait up to 2.2s for graceful shutdown before ending remaining background/renderer workers
                for (int w = 0; w < 11; w++)
                {
                    bool anyAlive = false;
                    foreach (string name in running)
                    {
                        try
                        {
                            var still = Process.GetProcessesByName(name);
                            if (still.Length > 0) anyAlive = true;
                            foreach (var p in still) { try { p.Dispose(); } catch { } }
                        }
                        catch { }
                    }
                    if (!anyAlive) break;
                    Thread.Sleep(200);
                }

                foreach (string name in running)
                {
                    try
                    {
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try { p.Kill(); } catch { }
                            try { p.Dispose(); } catch { }
                        }
                    }
                    catch { }
                }
                Thread.Sleep(900);
            }
            return running;
        }

        internal static void InstallSelected(
            List<DetectedClient> selectedClients,
            InstallOptions opts,
            Action<int, string> progress,
            Action<string> log)
        {
            if (selectedClients == null || selectedClients.Count == 0)
                throw new InvalidOperationException("Selecione pelo menos um cliente Discord ou Vesktop para instalar.");

            string tempRoot = Path.Combine(Path.GetTempPath(), "runacast_setup_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tempRoot);

            try
            {
                progress(8, "Consultando ultima versao oficial do RunaCast...");
                log("Consultando manifesto em " + opts.BaseUrl + "/latest.json");
                var manifest = FetchRemoteManifest(opts.BaseUrl);
                string verLabel = string.IsNullOrEmpty(manifest.Version) ? "ultima" : ("v" + manifest.Version);
                string vcLabel = string.IsNullOrEmpty(manifest.VencordVersion) ? "" : (" (Vencord v" + manifest.VencordVersion + ")");
                log("Encontrado: RunaCast " + verLabel + vcLabel);

                progress(20, "Baixando pacote RunaCast " + verLabel + "...");
                string zipPath = Path.Combine(tempRoot, "runacast-dist.zip");
                string extractDir = Path.Combine(tempRoot, "extracted");
                Directory.CreateDirectory(extractDir);

                DownloadFileWithAllowlist(opts.BaseUrl.Trim().TrimEnd('/') + "/download", zipPath, 90000, 32L * 1024 * 1024);

                progress(38, "Validando integridade SHA-256...");
                string actualSha = ComputeSha256(zipPath);
                if (!string.Equals(actualSha, manifest.ZipSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Falha na verificacao SHA-256! Esperado: " + manifest.ZipSha256 + " | Recebido: " + actualSha);
                }
                log("SHA-256 verificado com sucesso: " + actualSha.Substring(0, 16) + "...");

                // Safe allowlisted zip extraction with aggregate + per-entry byte caps (anti zip-bomb)
                long totalExtractedBytes = 0;
                var seenZipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var archive = ZipFile.OpenRead(zipPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        string norm = (entry.FullName ?? "").Replace('\\', '/');
                        if (string.IsNullOrEmpty(norm) || norm.EndsWith("/") || norm.StartsWith("/")
                            || norm.Split('/').Contains(".."))
                            continue;
                        string fileName = Path.GetFileName(norm);
                        if (string.IsNullOrEmpty(fileName) || !AllowedZipEntryNames.Contains(fileName))
                            continue;
                        if (!seenZipNames.Add(fileName))
                            throw new InvalidOperationException("Entrada duplicada no pacote ZIP: " + fileName);
                        if (entry.Length < 0 || entry.Length > MaxZipEntryBytes)
                            throw new InvalidOperationException("Arquivo dentro do ZIP excedeu o limite seguro: " + fileName);
                        if (totalExtractedBytes + entry.Length > MaxZipTotalBytes)
                            throw new InvalidOperationException("Tamanho total descomprimido do ZIP excedeu o limite seguro (64 MB).");

                        string dest = Path.Combine(extractDir, fileName);
                        long entryBytes = 0;
                        using (var inStream = entry.Open())
                        using (var outStream = File.Create(dest))
                        {
                            byte[] copyBuf = new byte[16384];
                            int n;
                            while ((n = inStream.Read(copyBuf, 0, copyBuf.Length)) > 0)
                            {
                                entryBytes += n;
                                totalExtractedBytes += n;
                                if (entryBytes > MaxZipEntryBytes || totalExtractedBytes > MaxZipTotalBytes)
                                    throw new InvalidOperationException("Descompressao ZIP excedeu o limite maximo seguro (anti zip-bomb).");
                                outStream.Write(copyBuf, 0, n);
                            }
                        }
                    }
                }

                progress(50, "Fechando processos do Discord/Vesktop...");
                var wereRunning = CloseTargetProcesses(selectedClients, log);

                bool hasDiscord = selectedClients.Any(c => c.Kind != ClientKind.Vesktop);
                bool hasVesktop = selectedClients.Any(c => c.Kind == ClientKind.Vesktop);

                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string vencordDir = Path.Combine(appData, "Vencord");
                string vencordDist = Path.Combine(vencordDir, "dist");
                string vencordThemes = Path.Combine(vencordDir, "themes");
                string openAsarCache = Path.Combine(tempRoot, "openasar.asar");

                if (hasDiscord)
                {
                    if (!File.Exists(Path.Combine(extractDir, "patcher.js")))
                        throw new InvalidOperationException("Pacote baixado incompleto (patcher.js ausente).");

                    progress(62, "Instalando arquivos do RunaCast + Audio Anti-Eco...");
                    Directory.CreateDirectory(vencordDist);
                    foreach (string f in new[] { "patcher.js", "preload.js", "renderer.js", "renderer.css", "runacast-audio.exe", "runacast-video.exe" })
                    {
                        string src = Path.Combine(extractDir, f);
                        if (File.Exists(src))
                        {
                            AsarEngine.CopyFileAtomicWithRetry(src, Path.Combine(vencordDist, f));
                        }
                    }
                    AsarEngine.WriteUtf8NoBom(Path.Combine(vencordDist, "package.json"), "{\"main\":\"patcher.js\"}\n");
                    log("Arquivos instalados em " + vencordDist);

                    string patcherPath = Path.Combine(vencordDist, "patcher.js");
                    foreach (var client in selectedClients.Where(c => c.Kind != ClientKind.Vesktop))
                    {
                        progress(74, "Aplicando patch nativo em " + client.DisplayName + "...");
                        AsarEngine.InstallVencordPatch(client.AppDir, patcherPath, opts.InstallOpenAsar, openAsarCache, log);
                        bool oa = AsarEngine.IsOpenAsar(Path.Combine(client.AppDir, "resources", "_app.asar"));
                        log("Patch verificado: " + client.DisplayName + " (" + Path.GetFileName(client.AppDir) + ") [Vencord" + (oa ? " + OpenAsar" : "") + "]");
                    }

                    string themeSrc = Path.Combine(extractDir, "RunaMidnight24.theme.css");
                    if (opts.InstallTheme && File.Exists(themeSrc))
                    {
                        Directory.CreateDirectory(vencordThemes);
                        File.Copy(themeSrc, Path.Combine(vencordThemes, "RunaMidnight24.theme.css"), true);
                        log("Tema opcional RunaMidnight24.theme.css copiado (desativado por padrao).");
                    }

                    if (opts.InstallBootGuard)
                    {
                        InstallBootGuard(vencordDist, log);
                    }
                    else
                    {
                        RemoveBootGuard(log);
                    }
                }

                if (hasVesktop)
                {
                    foreach (var vClient in selectedClients.Where(c => c.Kind == ClientKind.Vesktop))
                    {
                        progress(84, "Instalando build RunaCast no Vesktop...");
                        InstallVesktopWindows(vClient.RootPath, extractDir, opts.InstallTheme, opts.ForceVesktop, log);
                    }
                }

                if (opts.Relaunch)
                {
                    progress(94, "Reabrindo seus aplicativos...");
                    RelaunchClients(selectedClients, wereRunning, log);
                }

                progress(100, "Pronto! RunaCast " + verLabel + " instalado com sucesso!");
                log("Concluido! Proximas atualizacoes aparecerao em 1 clique no topo do Discord.");
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }

        internal static void InstallVesktopWindows(string vesktopRoot, string extractDir, bool installTheme, bool force, Action<string> log)
        {
            string[] reqFiles = new[] { "vencordDesktopMain.js", "vencordDesktopPreload.js", "vencordDesktopRenderer.js", "vencordDesktopRenderer.css" };
            foreach (string req in reqFiles)
            {
                if (!File.Exists(Path.Combine(extractDir, req)))
                    throw new InvalidOperationException("Pacote sem artefato Vesktop obrigatorio: " + req);
            }

            Directory.CreateDirectory(vesktopRoot);
            string distDir = Path.Combine(vesktopRoot, "runacast-win-dist");
            string stageDir = Path.Combine(vesktopRoot, "runacast-win-dist.staging");
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
            Directory.CreateDirectory(stageDir);

            foreach (string f in reqFiles)
            {
                File.Copy(Path.Combine(extractDir, f), Path.Combine(stageDir, f), true);
            }
            string audioSrc = Path.Combine(extractDir, "runacast-audio.exe");
            if (File.Exists(audioSrc))
            {
                File.Copy(audioSrc, Path.Combine(stageDir, "runacast-audio.exe"), true);
            }
            string videoSrc = Path.Combine(extractDir, "runacast-video.exe");
            if (File.Exists(videoSrc))
            {
                File.Copy(videoSrc, Path.Combine(stageDir, "runacast-video.exe"), true);
            }
            AsarEngine.WriteUtf8NoBom(Path.Combine(stageDir, "package.json"), "{\"main\":\"vencordDesktopMain.js\"}\n");

            string backupDistDir = distDir + ".bak";
            if (Directory.Exists(backupDistDir)) Directory.Delete(backupDistDir, true);
            bool movedOldDist = false;
            try
            {
                if (Directory.Exists(distDir))
                {
                    Directory.Move(distDir, backupDistDir);
                    movedOldDist = true;
                }
                Directory.Move(stageDir, distDir);
            }
            catch
            {
                if (movedOldDist && !Directory.Exists(distDir) && Directory.Exists(backupDistDir))
                {
                    try { Directory.Move(backupDistDir, distDir); } catch { }
                }
                throw;
            }
            if (movedOldDist && Directory.Exists(backupDistDir))
            {
                try { Directory.Delete(backupDistDir, true); } catch { }
            }

            string stateFile = Path.Combine(vesktopRoot, "state.json");
            string backupDir = Path.Combine(vesktopRoot, "runacast-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backupDir);

            var js = new JavaScriptSerializer();
            Dictionary<string, object> data;
            if (File.Exists(stateFile))
            {
                File.Copy(stateFile, Path.Combine(backupDir, "state.json"), true);
                data = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(stateFile, Encoding.UTF8)) ?? new Dictionary<string, object>();
            }
            else
            {
                data = new Dictionary<string, object>();
            }

            string settingsFile = Path.Combine(vesktopRoot, "settings", "settings.json");
            if (File.Exists(settingsFile))
            {
                File.Copy(settingsFile, Path.Combine(backupDir, "settings.json.bak"), true);
            }

            object curObj;
            string cur = data.TryGetValue("vencordDir", out curObj) && curObj != null ? curObj.ToString() : "";
            if (!string.IsNullOrEmpty(cur) && !string.Equals(cur, distDir, StringComparison.OrdinalIgnoreCase) && !force)
            {
                throw new InvalidOperationException("Outra build personalizada esta ativa no Vesktop: " + cur);
            }

            data["vencordDir"] = distDir;
            string jsonOut = FormatSimpleJson(js.Serialize(data));
            AsarEngine.WriteBytesAtomic(stateFile, new UTF8Encoding(false).GetBytes(jsonOut + "\n"));
            log("Vesktop configurado em " + distDir + " (backup em " + backupDir + ")");

            string themeSrc = Path.Combine(extractDir, "RunaMidnight24.theme.css");
            if (installTheme && File.Exists(themeSrc))
            {
                string vThemes = Path.Combine(vesktopRoot, "themes");
                Directory.CreateDirectory(vThemes);
                File.Copy(themeSrc, Path.Combine(vThemes, "RunaMidnight24.theme.css"), true);
            }
        }

        internal static bool UninstallVesktopWindows(string vesktopRoot, Action<string> log)
        {
            string stateFile = Path.Combine(vesktopRoot, "state.json");
            if (!File.Exists(stateFile)) return false;

            var js = new JavaScriptSerializer();
            var data = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(stateFile, Encoding.UTF8));
            if (data == null || !data.ContainsKey("vencordDir") || data["vencordDir"] == null) return false;

            string cur = data["vencordDir"].ToString();
            string expectedDist = Path.Combine(vesktopRoot, "runacast-win-dist");
            if (!string.Equals(Path.GetFullPath(cur), Path.GetFullPath(expectedDist), StringComparison.OrdinalIgnoreCase))
            {
                log("[INFO] Vesktop nao apontava para RunaCast (" + cur + "); preservado.");
                return false;
            }

            string backupDir = Path.Combine(vesktopRoot, "runacast-backups", "uninstall-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backupDir);
            File.Copy(stateFile, Path.Combine(backupDir, "state.json"), true);

            data.Remove("vencordDir");
            string jsonOut = FormatSimpleJson(js.Serialize(data));
            AsarEngine.WriteBytesAtomic(stateFile, new UTF8Encoding(false).GetBytes(jsonOut + "\n"));
            log("Vesktop restaurado para Vencord original (backup em " + backupDir + ").");
            return true;
        }

        internal static int UninstallSelected(
            List<DetectedClient> selectedClients,
            bool relaunch,
            Action<int, string> progress,
            Action<string> log)
        {
            if (selectedClients == null || selectedClients.Count == 0)
                throw new InvalidOperationException("Nenhum cliente selecionado para restaurar.");

            progress(20, "Fechando Discord/Vesktop...");
            var wereRunning = CloseTargetProcesses(selectedClients, log);

            int restoredCount = 0;
            for (int i = 0; i < selectedClients.Count; i++)
            {
                var c = selectedClients[i];
                int pct = 35 + (int)(50.0 * (i + 1) / selectedClients.Count);
                progress(pct, "Restaurando " + c.DisplayName + "...");
                if (c.Kind == ClientKind.Vesktop)
                {
                    if (UninstallVesktopWindows(c.RootPath, log)) restoredCount++;
                }
                else
                {
                    if (AsarEngine.UninstallVencordPatch(c.AppDir, log))
                    {
                        log("Restaurado ao original: " + c.DisplayName + " (" + Path.GetFileName(c.AppDir) + ")");
                        restoredCount++;
                    }
                    else
                    {
                        log(c.DisplayName + " ja estava no estado original.");
                    }
                }
            }

            if (selectedClients.Any(c => c.Kind != ClientKind.Vesktop))
            {
                RemoveBootGuard(log);
            }

            if (relaunch)
            {
                progress(92, "Reabrindo aplicativo(s)...");
                RelaunchClients(selectedClients, wereRunning, log);
            }

            progress(100, restoredCount > 0
                ? ("Concluido! " + restoredCount + " instalacao(oes) restaurada(s) ao original.")
                : "Nenhum patch ativo encontrado — Discord ja esta original.");
            return restoredCount;
        }

        private static void RelaunchClients(List<DetectedClient> clients, HashSet<string> wereRunning, Action<string> log)
        {
            var launched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in clients)
            {
                if (wereRunning.Contains(c.ProcessName))
                {
                    if (LaunchClient(c, log)) launched.Add(c.Id);
                }
            }
            if (launched.Count == 0 && clients.Count > 0)
            {
                LaunchClient(clients[0], log);
            }
        }

        private static bool LaunchClient(DetectedClient c, Action<string> log)
        {
            try
            {
                if (c.Kind == ClientKind.Vesktop)
                {
                    if (!string.IsNullOrEmpty(c.UpdateExePath) && File.Exists(c.UpdateExePath))
                    {
                        Process.Start(new ProcessStartInfo(c.UpdateExePath) { UseShellExecute = true });
                        log("Iniciado: Vesktop");
                        return true;
                    }
                }
                else if (!string.IsNullOrEmpty(c.UpdateExePath) && File.Exists(c.UpdateExePath))
                {
                    Process.Start(new ProcessStartInfo(c.UpdateExePath, "--processStart " + c.ExeName) { UseShellExecute = true });
                    log("Iniciado: " + c.DisplayName);
                    return true;
                }
                else
                {
                    string directExe = Path.Combine(c.AppDir, c.ExeName);
                    if (File.Exists(directExe))
                    {
                        Process.Start(new ProcessStartInfo(directExe) { UseShellExecute = true });
                        log("Iniciado: " + c.DisplayName);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                log("[AVISO] Nao foi possivel reabrir " + c.DisplayName + ": " + ex.Message);
            }
            return false;
        }

        private static string FormatSimpleJson(string raw)
        {
            // Pretty-print simple JSON object safely
            var sb = new StringBuilder();
            int indent = 0;
            bool inStr = false;
            bool esc = false;
            foreach (char ch in raw)
            {
                if (inStr)
                {
                    sb.Append(ch);
                    if (esc) { esc = false; }
                    else if (ch == '\\') { esc = true; }
                    else if (ch == '"') { inStr = false; }
                }
                else
                {
                    if (ch == '"') { inStr = true; sb.Append(ch); }
                    else if (ch == '{' || ch == '[') { sb.Append(ch).Append('\n').Append(new string(' ', (++indent) * 4)); }
                    else if (ch == '}' || ch == ']') { sb.Append('\n').Append(new string(' ', Math.Max(0, --indent) * 4)).Append(ch); }
                    else if (ch == ',') { sb.Append(",\n").Append(new string(' ', indent * 4)); }
                    else if (ch == ':') { sb.Append(": "); }
                    else if (!char.IsWhiteSpace(ch)) { sb.Append(ch); }
                }
            }
            return sb.ToString();
        }

        internal static void InstallBootGuard(string vencordDist, Action<string> log)
        {
            try
            {
                Directory.CreateDirectory(vencordDist);
                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                string guardExe = Path.Combine(vencordDist, "RunaCast-Instalador.exe");
                if (!string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
                {
                    if (!string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(guardExe), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Copy(currentExe, guardExe, true);
                    }
                }
                if (File.Exists(guardExe))
                {
                    using (var key = Registry.CurrentUser.CreateSubKey(RunRegPath))
                    {
                        if (key != null)
                        {
                            key.SetValue(BootGuardRegName, "\"" + guardExe + "\" --ensure-patch", RegistryValueKind.String);
                        }
                    }
                    log("Protecao automatica no boot ativada (RunaCast sobrevive a reinicios e updates do Discord).");
                }
            }
            catch (Exception ex)
            {
                log("[AVISO] Nao foi possivel registrar protecao no boot: " + ex.Message);
            }
        }

        internal static void RemoveBootGuard(Action<string> log)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
                {
                    if (key != null && key.GetValue(BootGuardRegName) != null)
                    {
                        key.DeleteValue(BootGuardRegName, false);
                        log("Protecao automatica no boot removida.");
                    }
                }
            }
            catch { }

            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string guardExe = Path.Combine(appData, "Vencord", "dist", "RunaCast-Instalador.exe");
                string currentExe = Process.GetCurrentProcess().MainModule.FileName;
                if (File.Exists(guardExe) &&
                    (string.IsNullOrEmpty(currentExe) || !string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(guardExe), StringComparison.OrdinalIgnoreCase)))
                {
                    File.Delete(guardExe);
                }
            }
            catch { }
        }

        private static bool IsDiscordUpdaterRunning()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string[] discordRoots = new[]
                {
                    Path.Combine(localAppData, "Discord") + Path.DirectorySeparatorChar,
                    Path.Combine(localAppData, "DiscordPTB") + Path.DirectorySeparatorChar,
                    Path.Combine(localAppData, "DiscordCanary") + Path.DirectorySeparatorChar
                };
                foreach (var p in Process.GetProcessesByName("Update"))
                {
                    try
                    {
                        string path = p.MainModule != null ? p.MainModule.FileName : null;
                        if (!string.IsNullOrEmpty(path))
                        {
                            foreach (string root in discordRoots)
                            {
                                if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                                    return true;
                            }
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
                var bootstraps = Process.GetProcessesByName("updater_bootstrap");
                bool hasBootstrap = bootstraps.Length > 0;
                foreach (var p in bootstraps) { try { p.Dispose(); } catch { } }
                if (hasBootstrap) return true;
            }
            catch { }
            return false;
        }

        private static void AppendBootGuardLog(string logPath, List<string> logLines)
        {
            try
            {
                const long MaxLogBytes = 256 * 1024;
                if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
                {
                    string rotated = logPath + ".1";
                    try { if (File.Exists(rotated)) File.Delete(rotated); } catch { }
                    try { File.Move(logPath, rotated); } catch { }
                }
                File.AppendAllText(
                    logPath,
                    string.Join(Environment.NewLine, logLines) + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
        }

        private static void WaitForDiscordUpdater(int maxSeconds)
        {
            bool sawUpdater = false;
            for (int i = 0; i < maxSeconds * 2; i++)
            {
                if (!IsDiscordUpdaterRunning()) break;
                sawUpdater = true;
                Thread.Sleep(500);
            }
            if (sawUpdater) Thread.Sleep(1500);
        }

        private static bool RepairAnyUnpatchedDiscord(string patcherPath, Action<string> log)
        {
            var initialTargets = DetectAllClients()
                .Where(c => c.Kind != ClientKind.Vesktop && AsarEngine.NeedsRepair(c.AppDir))
                .ToList();
            if (initialTargets.Count == 0) return false;

            WaitForDiscordUpdater(45);

            var targets = DetectAllClients()
                .Where(c => c.Kind != ClientKind.Vesktop && AsarEngine.NeedsRepair(c.AppDir))
                .ToList();
            if (targets.Count == 0) return false;

            var wereRunning = CloseTargetProcesses(targets, log);
            foreach (var client in targets)
            {
                try
                {
                    AsarEngine.InstallVencordPatch(client.AppDir, patcherPath, false, null, log);
                    log("BootGuard reparou " + client.DisplayName + " (" + Path.GetFileName(client.AppDir) + ")");
                }
                catch (Exception ex)
                {
                    log("[ERRO] BootGuard falhou em " + client.DisplayName + ": " + ex.Message);
                }
            }

            if (wereRunning.Count > 0)
            {
                RelaunchClients(targets, wereRunning, log);
            }
            return true;
        }

        internal static int RunEnsurePatch(string branchFilter = null, int oldPid = 0)
        {
            bool createdNew = false;
            Mutex mutex = null;
            try
            {
                string safeBranch = string.IsNullOrWhiteSpace(branchFilter)
                    ? "All"
                    : Regex.Replace(branchFilter.Trim(), "[^A-Za-z0-9_-]", "");
                if (string.IsNullOrEmpty(safeBranch)) safeBranch = "All";
                try
                {
                    mutex = new Mutex(true, @"Local\RunaCast_EnsurePatch_Guard_" + safeBranch, out createdNew);
                    if (!createdNew) return 0;
                }
                catch (AbandonedMutexException) { }

                if (oldPid > 0)
                {
                    for (int i = 0; i < 90; i++)
                    {
                        try
                        {
                            using (var oldProc = Process.GetProcessById(oldPid))
                            {
                                if (oldProc.HasExited) break;
                            }
                        }
                        catch { break; }
                        Thread.Sleep(500);
                    }
                }

                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string vencordDist = Path.Combine(appData, "Vencord", "dist");
                string patcherPath = Path.Combine(vencordDist, "patcher.js");
                if (!File.Exists(patcherPath)) return 0;

                string logPath = Path.Combine(vencordDist, "boot_guard.log");
                var logLines = new List<string>();
                Action<string> log = msg =>
                {
                    logLines.Add("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + msg);
                };

                log("BootGuard iniciado (v" + InstallerVersion + ").");
                bool repairedPass1 = RepairAnyUnpatchedDiscord(patcherPath, log);

                // Brief watch window (15s) in case Windows startup Update.exe extracts a new app-* folder right after logon
                bool sawLateActivity = false;
                for (int sec = 0; sec < 15; sec++)
                {
                    Thread.Sleep(1000);
                    if (IsDiscordUpdaterRunning())
                    {
                        sawLateActivity = true;
                        WaitForDiscordUpdater(45);
                        break;
                    }
                    bool anyNeeds = DetectAllClients().Any(c => c.Kind != ClientKind.Vesktop && AsarEngine.NeedsRepair(c.AppDir));
                    if (anyNeeds)
                    {
                        sawLateActivity = true;
                        break;
                    }
                }

                bool repairedPass2 = false;
                if (sawLateActivity)
                {
                    repairedPass2 = RepairAnyUnpatchedDiscord(patcherPath, log);
                }

                if (!repairedPass1 && !repairedPass2)
                {
                    log("Todos os clientes Discord ja estavam com Vencord/RunaCast integro.");
                }

                AppendBootGuardLog(logPath, logLines);
                return 0;
            }
            catch
            {
                return 0;
            }
            finally
            {
                try { if (mutex != null) { mutex.ReleaseMutex(); mutex.Dispose(); } } catch { }
            }
        }

        internal static int RunSelfTest()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "runacast_selftest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(tmp);
            try
            {
                // 1. Test ASAR stub generation, install, verify, and uninstall on fake Discord app dir
                string appDir = Path.Combine(tmp, "Discord", "app-1.0.9999");
                string resDir = Path.Combine(appDir, "resources");
                Directory.CreateDirectory(resDir);

                // Create fake valid vanilla app.asar (> 1MB with ASAR magic header 04 00 00 00)
                byte[] fakeVanilla = new byte[1200000];
                fakeVanilla[0] = 4; fakeVanilla[1] = 0; fakeVanilla[2] = 0; fakeVanilla[3] = 0;
                File.WriteAllBytes(Path.Combine(resDir, "app.asar"), fakeVanilla);

                string fakePatcher = Path.Combine(tmp, "Vencord", "dist", "patcher.js");
                Directory.CreateDirectory(Path.GetDirectoryName(fakePatcher));
                AsarEngine.WriteUtf8NoBom(fakePatcher, "// test patcher\n");

                AsarEngine.InstallVencordPatch(appDir, fakePatcher, false, null, s => Console.WriteLine("  [TEST] " + s));
                if (!AsarEngine.IsVencordPatched(appDir))
                    throw new Exception("Self-test failed: IsVencordPatched returned false after install.");

                bool restored = AsarEngine.UninstallVencordPatch(appDir, s => Console.WriteLine("  [TEST] " + s));
                if (!restored || AsarEngine.IsVencordPatched(appDir))
                    throw new Exception("Self-test failed: Uninstall did not restore vanilla ASAR.");

                if (new FileInfo(Path.Combine(resDir, "app.asar")).Length != fakeVanilla.Length)
                    throw new Exception("Self-test failed: Restored app.asar size mismatch.");

                // 2. Test Vesktop state.json install & uninstall with backup
                string vesktopDir = Path.Combine(tmp, "vesktop");
                Directory.CreateDirectory(vesktopDir);
                AsarEngine.WriteUtf8NoBom(Path.Combine(vesktopDir, "state.json"), "{\"maximized\":true}\n");
                string fakeExtract = Path.Combine(tmp, "extract");
                Directory.CreateDirectory(fakeExtract);
                foreach (string f in new[] { "vencordDesktopMain.js", "vencordDesktopPreload.js", "vencordDesktopRenderer.js", "vencordDesktopRenderer.css", "runacast-audio.exe", "runacast-video.exe" })
                    AsarEngine.WriteUtf8NoBom(Path.Combine(fakeExtract, f), "// ok\n");

                InstallVesktopWindows(vesktopDir, fakeExtract, false, true, s => Console.WriteLine("  [TEST] " + s));
                if (!IsVesktopPointingToRunaCast(vesktopDir, Path.Combine(vesktopDir, "runacast-win-dist")))
                    throw new Exception("Self-test failed: Vesktop state.json not pointing to runacast-win-dist.");
                if (!File.Exists(Path.Combine(vesktopDir, "runacast-win-dist", "runacast-audio.exe")))
                    throw new Exception("Self-test failed: runacast-audio.exe was not copied into Vesktop runacast-win-dist.");
                if (!File.Exists(Path.Combine(vesktopDir, "runacast-win-dist", "runacast-video.exe")))
                    throw new Exception("Self-test failed: runacast-video.exe was not copied into Vesktop runacast-win-dist.");

                if (!UninstallVesktopWindows(vesktopDir, s => Console.WriteLine("  [TEST] " + s)))
                    throw new Exception("Self-test failed: Vesktop uninstall returned false.");

                if (IsVesktopPointingToRunaCast(vesktopDir, Path.Combine(vesktopDir, "runacast-win-dist")))
                    throw new Exception("Self-test failed: Vesktop still pointing after uninstall.");

                // 3. Test OpenAsar-overwrote-app.asar recovery (reboot wipe regression test)
                string oaAppDir = Path.Combine(tmp, "DiscordOA", "app-1.0.9274");
                string oaResDir = Path.Combine(oaAppDir, "resources");
                Directory.CreateDirectory(oaResDir);
                byte[] fakeOpenAsar = new byte[41443];
                fakeOpenAsar[0] = 4; fakeOpenAsar[1] = 0; fakeOpenAsar[2] = 0; fakeOpenAsar[3] = 0;
                byte[] oaSig = Encoding.ASCII.GetBytes("OpenAsar oaVersion");
                Buffer.BlockCopy(oaSig, 0, fakeOpenAsar, 64, oaSig.Length);
                File.WriteAllBytes(Path.Combine(oaResDir, "app.asar"), fakeOpenAsar);
                File.WriteAllBytes(Path.Combine(oaResDir, "_app.asar"), fakeVanilla);
                File.WriteAllBytes(Path.Combine(oaResDir, "app.asar.backup"), AsarEngine.BuildVencordAsarStub(fakePatcher));

                if (!AsarEngine.NeedsRepair(oaAppDir))
                    throw new Exception("Self-test failed: NeedsRepair returned false when OpenAsar overwrote app.asar.");

                AsarEngine.InstallVencordPatch(oaAppDir, fakePatcher, false, null, s => Console.WriteLine("  [TEST] " + s));
                if (!AsarEngine.IsVencordPatched(oaAppDir))
                    throw new Exception("Self-test failed: OpenAsar recovery did not patch app.asar.");
                if (!AsarEngine.IsVanillaAsar(Path.Combine(oaResDir, "_app.asar")))
                    throw new Exception("Self-test failed: OpenAsar recovery did not preserve vanilla _app.asar.");
                if (File.Exists(Path.Combine(oaResDir, "app.asar.backup")))
                    throw new Exception("Self-test failed: Bogus Vencord app.asar.backup was not removed.");
                if (AsarEngine.NeedsRepair(oaAppDir))
                    throw new Exception("Self-test failed: NeedsRepair still true after OpenAsar purge.");

                // 4. Test purging legacy OpenAsar from _app.asar back to vanilla app.asar.backup
                File.WriteAllBytes(Path.Combine(oaResDir, "_app.asar"), fakeOpenAsar);
                File.WriteAllBytes(Path.Combine(oaResDir, "app.asar.backup"), fakeVanilla);
                if (!AsarEngine.NeedsRepair(oaAppDir))
                    throw new Exception("Self-test failed: NeedsRepair returned false for legacy OpenAsar in _app.asar with vanilla backup.");

                AsarEngine.InstallVencordPatch(oaAppDir, fakePatcher, false, null, s => Console.WriteLine("  [TEST] " + s));
                if (!AsarEngine.IsVanillaAsar(Path.Combine(oaResDir, "_app.asar")) || AsarEngine.NeedsRepair(oaAppDir))
                    throw new Exception("Self-test failed: Legacy OpenAsar in _app.asar was not purged back to vanilla.");

                Console.WriteLine("SELF_TEST_OK: ASAR patch/restore + Vesktop + OpenAsar purge & reboot recovery passed.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SELF_TEST_FAIL: " + ex.Message);
                return 1;
            }
            finally
            {
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
            }
        }
    }

    internal sealed class GradientButton : Button
    {
        public Color ColorStart = Color.FromArgb(192, 132, 252);
        public Color ColorEnd = Color.FromArgb(236, 72, 153);
        public Color BorderColor = Color.FromArgb(244, 114, 182);
        public bool IsPrimary = true;
        public int CornerRadius = 11;
        private bool _hover;

        public GradientButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold);
            ForeColor = Color.White;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            var g = pevent.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(9, 9, 11));

            var rect = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var path = CreateRoundedPath(rect, CornerRadius))
            {
                if (!Enabled)
                {
                    using (var b = new SolidBrush(Color.FromArgb(34, 34, 44))) g.FillPath(b, path);
                    using (var p = new Pen(Color.FromArgb(52, 52, 66), 1f)) g.DrawPath(p, path);
                }
                else if (IsPrimary)
                {
                    Color c1 = _hover ? ControlPaint.Light(ColorStart, 0.08f) : ColorStart;
                    Color c2 = _hover ? ControlPaint.Light(ColorEnd, 0.08f) : ColorEnd;
                    using (var b = new LinearGradientBrush(rect, c1, c2, 18f)) g.FillPath(b, path);
                    using (var p = new Pen(BorderColor, 1f)) g.DrawPath(p, path);
                }
                else
                {
                    Color bg = _hover ? Color.FromArgb(34, 34, 46) : Color.FromArgb(22, 22, 30);
                    Color bd = _hover ? Color.FromArgb(148, 163, 184) : Color.FromArgb(58, 58, 74);
                    using (var b = new SolidBrush(bg)) g.FillPath(b, path);
                    using (var p = new Pen(bd, 1f)) g.DrawPath(p, path);
                }
            }

            Color textCol = Enabled ? ForeColor : Color.FromArgb(113, 113, 122);
            TextRenderer.DrawText(g, Text, Font, rect, textCol, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        internal static GraphicsPath CreateRoundedPath(Rectangle rect, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class ModernProgressBar : Control
    {
        private int _value;
        public int Value
        {
            get { return _value; }
            set { _value = Math.Max(0, Math.Min(100, value)); Invalidate(); }
        }

        public ModernProgressBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Height = 10;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(9, 9, 11));

            var track = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var trackPath = GradientButton.CreateRoundedPath(track, Math.Max(2, Height / 2 - 1)))
            using (var bg = new SolidBrush(Color.FromArgb(28, 28, 38)))
            {
                g.FillPath(bg, trackPath);
            }

            if (_value > 0)
            {
                int fillW = Math.Max(Height, (int)((Width - 1) * (_value / 100.0)));
                var fill = new Rectangle(0, 0, Math.Min(Width - 1, fillW), Height - 1);
                using (var fillPath = GradientButton.CreateRoundedPath(fill, Math.Max(2, Height / 2 - 1)))
                using (var brush = new LinearGradientBrush(fill, Color.FromArgb(192, 132, 252), Color.FromArgb(236, 72, 153), 0f))
                {
                    g.FillPath(brush, fillPath);
                }
            }
        }
    }

    internal sealed class InstallerForm : Form
    {
        private static readonly Color BgRoot = Color.FromArgb(9, 9, 11);
        private static readonly Color BgCard = Color.FromArgb(17, 17, 23);
        private static readonly Color BorderSubtle = Color.FromArgb(42, 42, 56);
        private static readonly Color TextPrimary = Color.FromArgb(248, 250, 252);
        private static readonly Color TextMuted = Color.FromArgb(161, 161, 170);
        private static readonly Color AccentPink = Color.FromArgb(244, 114, 182);
        private static readonly Color AccentGreen = Color.FromArgb(74, 222, 128);

        private readonly InstallOptions _initialOptions;
        private readonly List<string> _customFolders = new List<string>();
        private List<DetectedClient> _clients = new List<DetectedClient>();
        private bool _busy;

        private Label _lblRemoteVer;
        private FlowLayoutPanel _clientsPanel;
        private CheckBox _chkBootGuard;
        private CheckBox _chkTheme;
        private CheckBox _chkRelaunch;
        private GradientButton _btnInstall;
        private GradientButton _btnUninstall;
        private Button _btnAddFolder;
        private Button _btnRefresh;
        private ModernProgressBar _progressBar;
        private Label _lblStatus;
        private LinkLabel _lnkToggleLog;
        private LinkLabel _lnkCopyLog;
        private TextBox _txtLog;
        private Panel _logPanel;

        public InstallerForm(InstallOptions initialOptions = null)
        {
            _initialOptions = initialOptions ?? new InstallOptions();
            Text = "RunaCast — Instalador Universal (Windows)";
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            BackColor = BgRoot;
            ForeColor = TextPrimary;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 9.5f);
            ClientSize = new Size(560, 565);

            BuildUi();
            FormClosing += (s, e) =>
            {
                if (_busy)
                {
                    e.Cancel = true;
                    _lblStatus.Text = "Aguarde a operacao atual concluir antes de fechar.";
                }
            };
            Load += (s, e) =>
            {
                NativeMethods.TryEnableDarkTitleBar(Handle);
                RefreshClients();
                FetchRemoteVersionAsync();
            };
        }

        private void BuildUi()
        {
            // Header
            var header = new Panel { Dock = DockStyle.Top, Height = 82, BackColor = Color.FromArgb(14, 14, 20), Padding = new Padding(22, 14, 22, 12) };
            header.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                // Subtle bottom border
                using (var p = new Pen(BorderSubtle, 1)) g.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
                // Brand badge
                var badgeRect = new Rectangle(22, 17, 46, 46);
                using (var path = GradientButton.CreateRoundedPath(badgeRect, 12))
                using (var br = new LinearGradientBrush(badgeRect, Color.FromArgb(192, 132, 252), Color.FromArgb(236, 72, 153), 45f))
                {
                    g.FillPath(br, path);
                }
                // Stylized cat-ear crest
                using (var pen = new Pen(Color.White, 2.2f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    g.DrawLines(pen, new[]
                    {
                        new Point(33, 41), new Point(33, 29), new Point(40, 34),
                        new Point(50, 34), new Point(57, 29), new Point(57, 41)
                    });
                    g.DrawArc(pen, 33, 30, 24, 21, 0, 180);
                }
                using (var wb = new SolidBrush(Color.White))
                {
                    g.FillEllipse(wb, 39, 39, 3.5f, 3.5f);
                    g.FillEllipse(wb, 47.5f, 39, 3.5f, 3.5f);
                }
            };

            var lblTitle = new Label
            {
                Text = "RunaCast para Discord",
                Font = new Font("Segoe UI Semibold", 15f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(80, 16),
                AutoSize = true
            };
            var lblSub = new Label
            {
                Text = "Instalador universal • 1080p/1440p 60fps • Áudio anti-eco nativo",
                Font = new Font("Segoe UI", 9f),
                ForeColor = TextMuted,
                Location = new Point(81, 46),
                AutoSize = true
            };
            _lblRemoteVer = new Label
            {
                Text = "Verificando versão...",
                Font = new Font("Consolas", 8.5f, FontStyle.Bold),
                ForeColor = AccentPink,
                AutoSize = true,
                Location = new Point(410, 22),
                TextAlign = ContentAlignment.MiddleRight
            };
            header.Controls.AddRange(new Control[] { lblTitle, lblSub, _lblRemoteVer });
            Controls.Add(header);

            // Body container
            var body = new Panel { Location = new Point(22, 96), Size = new Size(516, 455), BackColor = BgRoot };
            Controls.Add(body);

            // Clients section header
            var lblClients = new Label
            {
                Text = "CLIENTES DETECTADOS NO SEU PC",
                Font = new Font("Segoe UI Semibold", 8.5f, FontStyle.Bold),
                ForeColor = TextMuted,
                Location = new Point(0, 2),
                AutoSize = true
            };
            _btnRefresh = MakeMiniButton("Reescanear", new Point(320, -2), 84);
            _btnRefresh.Click += (s, e) => RefreshClients();

            _btnAddFolder = MakeMiniButton("+ Pasta...", new Point(410, -2), 106);
            _btnAddFolder.Click += (s, e) => AddCustomFolder();

            body.Controls.AddRange(new Control[] { lblClients, _btnRefresh, _btnAddFolder });

            _clientsPanel = new FlowLayoutPanel
            {
                Location = new Point(0, 26),
                Size = new Size(516, 178),
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = BgCard,
                Padding = new Padding(8, 8, 8, 4)
            };
            _clientsPanel.Paint += (s, e) =>
            {
                using (var p = new Pen(BorderSubtle, 1))
                    e.Graphics.DrawRectangle(p, 0, 0, _clientsPanel.Width - 1, _clientsPanel.Height - 1);
            };
            body.Controls.Add(_clientsPanel);

            // Options box
            var optPanel = new Panel { Location = new Point(0, 214), Size = new Size(516, 86), BackColor = BgCard, Padding = new Padding(12, 8, 12, 8) };
            optPanel.Paint += (s, e) =>
            {
                using (var p = new Pen(BorderSubtle, 1))
                    e.Graphics.DrawRectangle(p, 0, 0, optPanel.Width - 1, optPanel.Height - 1);
            };

            _chkBootGuard = new CheckBox
            {
                Text = "Proteção extra no boot do Windows (opcional — evite se usar Kaspersky)",
                Checked = _initialOptions.InstallBootGuard,
                ForeColor = TextPrimary,
                AutoSize = true,
                Location = new Point(12, 10)
            };
            _chkTheme = new CheckBox
            {
                Text = "Copiar tema opcional Runa Midnight 24 (fica desativado até você ativar)",
                Checked = _initialOptions.InstallTheme,
                ForeColor = TextPrimary,
                AutoSize = true,
                Location = new Point(12, 34)
            };
            _chkRelaunch = new CheckBox
            {
                Text = "Abrir o Discord automaticamente ao concluir",
                Checked = _initialOptions.Relaunch,
                ForeColor = TextPrimary,
                AutoSize = true,
                Location = new Point(12, 58)
            };
            optPanel.Controls.AddRange(new Control[] { _chkBootGuard, _chkTheme, _chkRelaunch });
            body.Controls.Add(optPanel);

            // Action Buttons
            _btnInstall = new GradientButton
            {
                Text = "Instalar / Atualizar RunaCast",
                IsPrimary = true,
                Location = new Point(0, 312),
                Size = new Size(320, 46)
            };
            _btnInstall.Click += (s, e) => RunInstallAsync();

            _btnUninstall = new GradientButton
            {
                Text = "Restaurar Original",
                IsPrimary = false,
                Location = new Point(332, 312),
                Size = new Size(184, 46),
                Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold)
            };
            _btnUninstall.Click += (s, e) => RunUninstallAsync();

            body.Controls.AddRange(new Control[] { _btnInstall, _btnUninstall });

            // Progress & status
            _progressBar = new ModernProgressBar { Location = new Point(0, 372), Size = new Size(516, 10), Value = 0 };
            _lblStatus = new Label
            {
                Text = "Pronto. Clique em Instalar para configurar tudo automaticamente.",
                ForeColor = TextMuted,
                Location = new Point(0, 389),
                Size = new Size(516, 22),
                AutoEllipsis = true
            };
            body.Controls.AddRange(new Control[] { _progressBar, _lblStatus });

            // Footer links (toggle logs / copy log)
            _lnkToggleLog = new LinkLabel
            {
                Text = "Ver detalhes técnicos ▾",
                LinkColor = AccentPink,
                ActiveLinkColor = Color.White,
                Location = new Point(0, 420),
                AutoSize = true
            };
            _lnkToggleLog.Click += (s, e) => ToggleLogPanel();

            _lnkCopyLog = new LinkLabel
            {
                Text = "Copiar log",
                LinkColor = TextMuted,
                ActiveLinkColor = Color.White,
                Location = new Point(445, 420),
                AutoSize = true,
                Visible = false
            };
            _lnkCopyLog.Click += (s, e) =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(_txtLog.Text))
                    {
                        Clipboard.SetText(_txtLog.Text);
                        _lblStatus.Text = "Log copiado para a área de transferência.";
                    }
                }
                catch { }
            };
            body.Controls.AddRange(new Control[] { _lnkToggleLog, _lnkCopyLog });

            // Collapsible Log Panel
            _logPanel = new Panel { Location = new Point(22, 548), Size = new Size(516, 155), BackColor = BgRoot, Visible = false };
            _txtLog = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(12, 12, 17),
                ForeColor = Color.FromArgb(203, 213, 225),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 8.5f),
                Dock = DockStyle.Fill
            };
            _logPanel.Controls.Add(_txtLog);
            Controls.Add(_logPanel);
        }

        private Button MakeMiniButton(string text, Point loc, int width)
        {
            var b = new Button
            {
                Text = text,
                Location = loc,
                Size = new Size(width, 24),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(24, 24, 34),
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI", 8.5f),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = BorderSubtle;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private void ToggleLogPanel()
        {
            bool show = !_logPanel.Visible;
            _logPanel.Visible = show;
            _lnkCopyLog.Visible = show;
            _lnkToggleLog.Text = show ? "Ocultar detalhes técnicos ▴" : "Ver detalhes técnicos ▾";
            ClientSize = new Size(560, show ? 718 : 565);
        }

        private void SafeBeginInvoke(Action action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(action);
                }
            }
            catch (InvalidOperationException) { }
        }

        private void AppendLog(string line)
        {
            if (InvokeRequired) { SafeBeginInvoke(() => AppendLog(line)); return; }
            if (IsDisposed) return;
            _txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line + Environment.NewLine);
        }

        private void SetProgress(int pct, string status, Color? statusColor = null)
        {
            if (InvokeRequired) { SafeBeginInvoke(() => SetProgress(pct, status, statusColor)); return; }
            if (IsDisposed) return;
            _progressBar.Value = pct;
            _lblStatus.Text = status;
            _lblStatus.ForeColor = statusColor ?? TextMuted;
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _btnInstall.Enabled = !busy && _clients.Any(c => c.Selected);
            _btnUninstall.Enabled = !busy && _clients.Any(c => c.Selected);
            _btnAddFolder.Enabled = !busy;
            _btnRefresh.Enabled = !busy;
            _chkBootGuard.Enabled = !busy;
            _chkTheme.Enabled = !busy;
            _chkRelaunch.Enabled = !busy;
        }

        private void RefreshClients()
        {
            _clients = InstallerCore.DetectAllClients(_customFolders);
            _clientsPanel.SuspendLayout();
            while (_clientsPanel.Controls.Count > 0)
            {
                var ctrl = _clientsPanel.Controls[0];
                _clientsPanel.Controls.RemoveAt(0);
                ctrl.Dispose();
            }

            if (_clients.Count == 0)
            {
                var empty = new Panel { Size = new Size(494, 150), BackColor = Color.Transparent };
                var l1 = new Label
                {
                    Text = "Nenhum Discord ou Vesktop encontrado neste PC.",
                    Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold),
                    ForeColor = TextPrimary,
                    Location = new Point(12, 22),
                    AutoSize = true
                };
                var l2 = new Label
                {
                    Text = "Instale o Discord oficial primeiro ou clique em '+ Pasta...' para apontar uma instalação portátil.",
                    ForeColor = TextMuted,
                    Location = new Point(12, 48),
                    Size = new Size(468, 40)
                };
                var btnDl = MakeMiniButton("Baixar Discord Oficial", new Point(12, 96), 160);
                btnDl.Height = 30;
                btnDl.Click += (s, e) => { try { Process.Start("https://discord.com/download"); } catch { } };
                empty.Controls.AddRange(new Control[] { l1, l2, btnDl });
                _clientsPanel.Controls.Add(empty);
            }
            else
            {
                foreach (var client in _clients)
                {
                    var card = BuildClientCard(client);
                    _clientsPanel.Controls.Add(card);
                }
            }

            _clientsPanel.ResumeLayout();
            UpdateActionButtonState();
        }

        private Panel BuildClientCard(DetectedClient client)
        {
            var card = new Panel
            {
                Size = new Size(488, 52),
                BackColor = Color.FromArgb(24, 24, 34),
                Margin = new Padding(0, 0, 0, 6)
            };
            card.Paint += (s, e) =>
            {
                using (var p = new Pen(client.Selected ? Color.FromArgb(168, 85, 247) : BorderSubtle, 1))
                    e.Graphics.DrawRectangle(p, 0, 0, card.Width - 1, card.Height - 1);
            };

            var chk = new CheckBox
            {
                Checked = client.Selected,
                Location = new Point(12, 16),
                Size = new Size(18, 18),
                BackColor = Color.Transparent
            };
            chk.CheckedChanged += (s, e) =>
            {
                client.Selected = chk.Checked;
                card.Invalidate();
                UpdateActionButtonState();
            };

            var lblName = new Label
            {
                Text = client.DisplayName,
                Font = new Font("Segoe UI Semibold", 10f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(36, 7),
                AutoSize = true
            };
            var lblSub = new Label
            {
                Text = client.Subtitle,
                Font = new Font("Segoe UI", 8f),
                ForeColor = TextMuted,
                Location = new Point(36, 28),
                Size = new Size(320, 16),
                AutoEllipsis = true
            };

            string badgeText = client.IsPatched
                ? (client.HasOpenAsar ? "Ativo + OpenAsar" : "RunaCast Ativo")
                : "Pronto p/ instalar";
            Color badgeColor = client.IsPatched ? AccentGreen : Color.FromArgb(192, 132, 252);

            var lblBadge = new Label
            {
                Text = badgeText,
                Font = new Font("Segoe UI Semibold", 8f, FontStyle.Bold),
                ForeColor = badgeColor,
                Location = new Point(358, 16),
                Size = new Size(122, 18),
                TextAlign = ContentAlignment.MiddleRight
            };

            card.Click += (s, e) => { if (!_busy) chk.Checked = !chk.Checked; };
            lblName.Click += (s, e) => { if (!_busy) chk.Checked = !chk.Checked; };
            lblSub.Click += (s, e) => { if (!_busy) chk.Checked = !chk.Checked; };

            card.Controls.AddRange(new Control[] { chk, lblName, lblSub, lblBadge });
            return card;
        }

        private void UpdateActionButtonState()
        {
            var sel = _clients.Where(c => c.Selected).ToList();
            bool anySel = sel.Count > 0;
            bool allPatched = anySel && sel.All(c => c.IsPatched);
            _btnInstall.Text = allPatched ? "Atualizar / Reparar RunaCast" : "Instalar RunaCast Agora";
            if (!_busy)
            {
                _btnInstall.Enabled = anySel;
                _btnUninstall.Enabled = anySel;
            }
        }

        private void AddCustomFolder()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Selecione a pasta do Discord (ex: pasta que contem app-1.0.xxxx ou resources\\app.asar)";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    var found = InstallerCore.TryResolveCustomDiscord(dlg.SelectedPath);
                    if (found == null)
                    {
                        MessageBox.Show(this,
                            "Nao encontramos resources\\app.asar nessa pasta.\nSelecione a pasta principal do Discord ou a subpasta app-1.0.xxxx.",
                            "Pasta invalida", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    _customFolders.Add(dlg.SelectedPath);
                    RefreshClients();
                }
            }
        }

        private void FetchRemoteVersionAsync()
        {
            string baseUrl = _initialOptions.BaseUrl;
            Task.Run(() =>
            {
                try
                {
                    var m = InstallerCore.FetchRemoteManifest(baseUrl);
                    string txt = "v" + m.Version + (string.IsNullOrEmpty(m.VencordVersion) ? "" : " • VC " + m.VencordVersion);
                    SafeBeginInvoke(() =>
                    {
                        _lblRemoteVer.Text = txt;
                        _lblRemoteVer.Left = Math.Max(310, 538 - _lblRemoteVer.Width);
                    });
                }
                catch
                {
                    SafeBeginInvoke(() => { _lblRemoteVer.Text = "Online"; _lblRemoteVer.Left = 490; });
                }
            });
        }

        private void RunInstallAsync()
        {
            var selected = _clients.Where(c => c.Selected).ToList();
            if (selected.Count == 0) return;

            var opts = new InstallOptions
            {
                BaseUrl = _initialOptions.BaseUrl,
                InstallOpenAsar = _initialOptions.InstallOpenAsar,
                ForceVesktop = _initialOptions.ForceVesktop,
                InstallBootGuard = _chkBootGuard.Checked,
                InstallTheme = _chkTheme.Checked,
                Relaunch = _chkRelaunch.Checked
            };

            SetBusy(true);
            _txtLog.Clear();
            SetProgress(5, "Iniciando instalacao...");

            Task.Run(() =>
            {
                try
                {
                    InstallerCore.InstallSelected(selected, opts, (pct, msg) => SetProgress(pct, msg), AppendLog);
                    SafeBeginInvoke(() =>
                    {
                        SetProgress(100, "Pronto! RunaCast instalado com sucesso. Próximas atualizações são em 1 clique no Discord!", AccentGreen);
                        SetBusy(false);
                        RefreshClients();
                    });
                }
                catch (Exception ex)
                {
                    AppendLog("[ERRO] " + ex.Message);
                    SafeBeginInvoke(() =>
                    {
                        SetProgress(0, "Erro: " + ex.Message, Color.FromArgb(252, 165, 165));
                        if (!_logPanel.Visible) ToggleLogPanel();
                        SetBusy(false);
                        RefreshClients();
                    });
                }
            });
        }

        private void RunUninstallAsync()
        {
            var selected = _clients.Where(c => c.Selected).ToList();
            if (selected.Count == 0) return;

            var confirm = MessageBox.Show(this,
                "Isso vai remover o RunaCast/Vencord dos clientes selecionados e restaurar o Discord original.\nSuas conversas e servidores NÃO são apagados.\n\nDeseja continuar?",
                "Restaurar Discord Original", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (confirm != DialogResult.Yes) return;

            bool relaunch = _chkRelaunch.Checked;
            SetBusy(true);
            _txtLog.Clear();
            SetProgress(10, "Restaurando Discord original...");

            Task.Run(() =>
            {
                try
                {
                    int n = InstallerCore.UninstallSelected(selected, relaunch, (pct, msg) => SetProgress(pct, msg), AppendLog);
                    SafeBeginInvoke(() =>
                    {
                        SetProgress(100, n > 0 ? "Discord restaurado ao original com sucesso!" : "Discord ja estava original.", AccentGreen);
                        SetBusy(false);
                        RefreshClients();
                    });
                }
                catch (Exception ex)
                {
                    AppendLog("[ERRO] " + ex.Message);
                    SafeBeginInvoke(() =>
                    {
                        SetProgress(0, "Erro ao restaurar: " + ex.Message, Color.FromArgb(252, 165, 165));
                        if (!_logPanel.Visible) ToggleLogPanel();
                        SetBusy(false);
                        RefreshClients();
                    });
                }
            });
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            NativeMethods.TryEnablePerMonitorV2Dpi();

            bool silent = false;
            bool uninstall = false;
            bool selfTest = false;
            bool ensurePatch = false;
            string ensureBranch = null;
            int ensureOldPid = 0;
            var opts = new InstallOptions();

            foreach (string raw in args)
            {
                string a = (raw ?? "").Trim();
                if (a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)) selfTest = true;
                else if (a.Equals("--ensure-patch", StringComparison.OrdinalIgnoreCase)) ensurePatch = true;
                else if (a.StartsWith("--branch=", StringComparison.OrdinalIgnoreCase)) ensureBranch = a.Substring("--branch=".Length).Trim();
                else if (a.StartsWith("--old-pid=", StringComparison.OrdinalIgnoreCase)) int.TryParse(a.Substring("--old-pid=".Length).Trim(), out ensureOldPid);
                else if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
                else if (a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("/U", StringComparison.OrdinalIgnoreCase)) uninstall = true;
                else if (a.Equals("--with-openasar", StringComparison.OrdinalIgnoreCase)) opts.InstallOpenAsar = true;
                else if (a.Equals("--no-openasar", StringComparison.OrdinalIgnoreCase)) opts.InstallOpenAsar = false;
                else if (a.Equals("--with-boot-guard", StringComparison.OrdinalIgnoreCase)) opts.InstallBootGuard = true;
                else if (a.Equals("--no-boot-guard", StringComparison.OrdinalIgnoreCase)) opts.InstallBootGuard = false;
                else if (a.Equals("--no-theme", StringComparison.OrdinalIgnoreCase)) opts.InstallTheme = false;
                else if (a.Equals("--no-relaunch", StringComparison.OrdinalIgnoreCase)) opts.Relaunch = false;
                else if (a.StartsWith("--base-url=", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = a.Substring("--base-url=".Length).Trim().TrimEnd('/');
                    try
                    {
                        InstallerCore.ValidateAllowedHttpsUri(candidate);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("[ERRO] --base-url invalido: " + ex.Message);
                        return 1;
                    }
                    opts.BaseUrl = candidate;
                }
            }

            if (selfTest)
            {
                return InstallerCore.RunSelfTest();
            }

            if (ensurePatch)
            {
                return InstallerCore.RunEnsurePatch(ensureBranch, ensureOldPid);
            }

            if (silent)
            {
                try
                {
                    var clients = InstallerCore.DetectAllClients();
                    if (uninstall)
                    {
                        InstallerCore.UninstallSelected(clients, opts.Relaunch, (p, m) => Console.WriteLine("[" + p + "%] " + m), Console.WriteLine);
                    }
                    else
                    {
                        InstallerCore.InstallSelected(clients, opts, (p, m) => Console.WriteLine("[" + p + "%] " + m), Console.WriteLine);
                    }
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[ERRO] " + ex.Message);
                    return 1;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new InstallerForm(opts));
            return 0;
        }
    }
}
