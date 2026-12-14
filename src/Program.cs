// PokeIdle Multi - 4 contas num único processo WebView2 (perfis isolados).
// Compila com o csc do .NET Framework 4.x (C# 5) - ver build.ps1.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PokeIdleMulti
{
    static class Program
    {
        public const string DefaultUrl = "https://pokeidle.io/app";
        public const string Version = "1.4.0";
        public static int ShowMsg;

        [STAThread]
        static void Main(string[] args)
        {
            ShowMsg = Native.RegisterWindowMessage("PokeIdleMulti_ShowWindow");
            // depois de uma atualização: espera a versão antiga fechar antes de abrir
            int wi = Array.IndexOf(args, "--wait-pid");
            if (wi >= 0 && wi + 1 < args.Length)
            {
                int pid;
                if (int.TryParse(args[wi + 1], out pid))
                    try { System.Diagnostics.Process.GetProcessById(pid).WaitForExit(20000); } catch { }
            }
            bool created;
            string home = Environment.GetEnvironmentVariable("POKEIDLEMULTI_HOME") ?? "";
            string mutexName = "Local\\PokeIdleMulti_SingleInstance" + (home.Length > 0 ? "_" + home.GetHashCode().ToString("x") : "");
            using (var mutex = new Mutex(true, mutexName, out created))
            {
                if (!created)
                {
                    // Já está aberto (talvez na bandeja): só pede pra janela existente aparecer.
                    Native.PostMessage((IntPtr)0xFFFF, ShowMsg, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool startInTray = Array.IndexOf(args, "--tray") >= 0;
                AppUpdater.CleanupOld();
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POKEIDLEMULTI_HOME"))) Autostart.RefreshPath();
                Application.Run(new MainForm(startInTray));
                GC.KeepAlive(mutex);
            }
        }
    }

    static class Native
    {
        [DllImport("user32.dll")] public static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr h);
        const int PROCESS_SET_QUOTA = 0x0100, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        // Tira da RAM física as páginas que o processo não está usando agora; o Windows as
        // guarda no arquivo de paginação (SSD) e traz de volta sozinho quando forem acessadas.
        public static void TrimWorkingSet(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return;
            try { EmptyWorkingSet(h); } finally { CloseHandle(h); }
        }
        public const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;

        [ComImport, Guid("56FDF342-FD6D-11d0-958A-006097C9A090"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface ITaskbarList
        {
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
        }
        [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
        public class TaskbarList { }
    }

    // Atualização automática da extensão "/hunt for PokeIdle" pelo mesmo serviço que o Chrome usa.
    // A versão que vem com o app fica em <app>\extensions\hunt; as baixadas ficam em
    // %LOCALAPPDATA%\PokeIdleMulti\extensions\hunt-<versão>. Vale sempre a de versão mais alta.
    static class HuntUpdater
    {
        public const string ExtId = "mhnplloljgchpfpcpbhmcokmnefodjnh";
        public const string ExtName = "/hunt for PokeIdle";

        static string BundledDir { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "extensions", "hunt"); } }
        static string UpdatesRoot { get { return Path.Combine(Config.AppDir, "extensions"); } }

        public static Version ReadVersion(string dir)
        {
            try
            {
                string m = File.ReadAllText(Path.Combine(dir, "manifest.json"));
                var match = System.Text.RegularExpressions.Regex.Match(m, "\"version\"\\s*:\\s*\"([0-9.]+)\"");
                return match.Success ? new Version(match.Groups[1].Value) : null;
            }
            catch { return null; }
        }

        static System.Collections.Generic.List<string> Candidates()
        {
            var l = new System.Collections.Generic.List<string>();
            if (File.Exists(Path.Combine(BundledDir, "manifest.json"))) l.Add(BundledDir);
            try
            {
                if (Directory.Exists(UpdatesRoot))
                    foreach (var d in Directory.GetDirectories(UpdatesRoot, "hunt-*"))
                        if (ReadVersion(d) != null) l.Add(d);
            }
            catch { }
            return l;
        }

        /// A pasta da extensão a carregar: a de versão mais alta (atualizada ganha empate).
        public static string CurrentDir()
        {
            string best = null; Version bv = null;
            foreach (var d in Candidates())
            {
                var v = ReadVersion(d);
                if (v != null && (bv == null || v >= bv)) { best = d; bv = v; }
            }
            return best;
        }

        /// Apaga versões baixadas que ficaram para trás e restos de downloads (antes de carregar).
        public static void Cleanup()
        {
            try
            {
                if (!Directory.Exists(UpdatesRoot)) return;
                string cur = CurrentDir();
                foreach (var d in Directory.GetDirectories(UpdatesRoot))
                {
                    string n = Path.GetFileName(d);
                    if ((n.StartsWith("hunt-") && d != cur) || n.StartsWith("tmp-"))
                        try { Directory.Delete(d, true); } catch { }
                }
            }
            catch { }
        }

        /// Consulta a Chrome Web Store; se houver versão nova, baixa, confere o SHA-256, valida o
        /// manifesto e instala. Retorna a versão instalada, ou null se não havia atualização.
        /// Lança InvalidOperationException se a versão nova pedir mais permissões (não instala).
        public static async Task<string> CheckAndInstallAsync()
        {
            ServicePointManagerTls();
            string curDir = CurrentDir();
            Version cur = curDir == null ? new Version(0, 0) : ReadVersion(curDir);
            string fake = Environment.GetEnvironmentVariable("POKEIDLEMULTI_HUNT_FAKEVER"); // só para teste
            if (!string.IsNullOrEmpty(fake)) cur = new Version(fake);

            string checkUrl = "https://clients2.google.com/service/update2/crx?response=updatecheck&prodversion=140.0&acceptformat=crx3&x=" +
                Uri.EscapeDataString("id=" + ExtId + "&v=" + cur + "&uc");
            string xml;
            using (var wc = new System.Net.WebClient()) xml = await wc.DownloadStringTaskAsync(checkUrl);

            var uc = System.Text.RegularExpressions.Regex.Match(xml, "<updatecheck\\b[^>]*>");
            if (!uc.Success) return null;
            string tag = uc.Value;
            if (Attr(tag, "status") != "ok") return null;
            string codebase = Attr(tag, "codebase"), verStr = Attr(tag, "version"), sha = Attr(tag, "hash_sha256");
            Version ver;
            if (codebase == null || verStr == null || sha == null || !Version.TryParse(verStr, out ver) || ver <= cur) return null;
            var cbUri = new Uri(codebase);
            if (cbUri.Scheme != "https" || !(cbUri.Host.EndsWith(".google.com") || cbUri.Host.EndsWith(".googleusercontent.com") || cbUri.Host.EndsWith(".gvt1.com")))
                throw new InvalidOperationException("endereço de download inesperado: " + cbUri.Host);

            byte[] crx;
            using (var wc = new System.Net.WebClient()) crx = await wc.DownloadDataTaskAsync(cbUri);
            using (var h = System.Security.Cryptography.SHA256.Create())
            {
                string got = BitConverter.ToString(h.ComputeHash(crx)).Replace("-", "").ToLowerInvariant();
                if (got != sha.ToLowerInvariant()) throw new InvalidOperationException("o arquivo baixado não confere (SHA-256)");
            }
            // CRX3: "Cr24" + versão(4) + tamanho do cabeçalho(4) + cabeçalho + zip
            if (crx.Length < 16 || Encoding.ASCII.GetString(crx, 0, 4) != "Cr24" || BitConverter.ToUInt32(crx, 4) != 3)
                throw new InvalidOperationException("formato de pacote desconhecido");
            int off = 12 + (int)BitConverter.ToUInt32(crx, 8);

            Directory.CreateDirectory(UpdatesRoot);
            string tmp = Path.Combine(UpdatesRoot, "tmp-" + Guid.NewGuid().ToString("N"));
            string final = Path.Combine(UpdatesRoot, "hunt-" + ver);
            try
            {
                Directory.CreateDirectory(tmp);
                string zip = tmp + ".zip";
                using (var fs = File.Create(zip)) fs.Write(crx, off, crx.Length - off);
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, tmp);
                File.Delete(zip);
                foreach (var d in Directory.GetDirectories(tmp, "_*")) Directory.Delete(d, true); // pastas "_" são reservadas

                string manifest = File.ReadAllText(Path.Combine(tmp, "manifest.json"));
                CheckManifest(manifest, ver);
                if (Directory.Exists(final)) Directory.Delete(final, true);
                Directory.Move(tmp, final);
            }
            finally
            {
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
                try { if (File.Exists(tmp + ".zip")) File.Delete(tmp + ".zip"); } catch { }
            }
            return ver.ToString();
        }

        // Instala sozinho só se a extensão continuar sem permissões extras e restrita ao pokeidle.io —
        // o mesmo caso em que o Chrome atualiza sem perguntar nada.
        static void CheckManifest(string json, Version expected)
        {
            var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
            var m = ser.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json);
            object name, version;
            if (!m.TryGetValue("name", out name) || (string)name != ExtName) throw new InvalidOperationException("nome da extensão mudou");
            if (!m.TryGetValue("version", out version) || new Version((string)version) != expected) throw new InvalidOperationException("versão não confere");
            foreach (var key in new[] { "permissions", "host_permissions", "optional_permissions", "optional_host_permissions", "externally_connectable", "background" })
            {
                object v;
                if (m.TryGetValue(key, out v))
                {
                    var arr = v as System.Collections.ICollection;
                    if (arr == null || arr.Count > 0) throw new InvalidOperationException("a versão nova pede permissões novas (" + key + ")");
                }
            }
            object cs;
            if (m.TryGetValue("content_scripts", out cs))
                foreach (System.Collections.Generic.Dictionary<string, object> entry in (System.Collections.IEnumerable)cs)
                {
                    object matches;
                    if (!entry.TryGetValue("matches", out matches)) continue;
                    foreach (object pat in (System.Collections.IEnumerable)matches)
                        if ((string)pat != "https://pokeidle.io/*")
                            throw new InvalidOperationException("a versão nova roda em outro site (" + pat + ")");
                }
        }

        static string Attr(string tag, string name)
        {
            var m = System.Text.RegularExpressions.Regex.Match(tag, "\\b" + name + "=\"([^\"]*)\"");
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value) : null;
        }

        static void ServicePointManagerTls()
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
        }
    }


    // Atualização do próprio app pelas releases do GitHub. O exe e as DLLs em uso não podem ser
    // sobrescritos, mas podem ser renomeados: os antigos viram *.old (apagados na próxima abertura)
    // e os novos são copiados no lugar. Se algo falhar no meio, tudo volta como estava.
    static class AppUpdater
    {
        public const string Repo = "KaikeGold/PokeIdleMulti";
        static string ApiUrl
        {
            get
            {
                string over = Environment.GetEnvironmentVariable("POKEIDLEMULTI_UPDATE_URL"); // só para testes
                return string.IsNullOrEmpty(over) ? "https://api.github.com/repos/" + Repo + "/releases/latest" : over;
            }
        }
        static string AppDir { get { return Path.GetDirectoryName(Application.ExecutablePath); } }

        public class Release { public Version Ver; public string Tag, ZipUrl, Sha256, Notes; }

        public static Version Parse(string tag)
        {
            Version v;
            return Version.TryParse((tag ?? "").TrimStart('v', 'V'), out v) ? v : null;
        }

        /// Release mais nova que a versão atual, ou null.
        public static async Task<Release> CheckAsync()
        {
            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            string json;
            using (var wc = new System.Net.WebClient())
            {
                wc.Headers.Add("User-Agent", "PokeIdleMulti-updater");
                wc.Headers.Add("Accept", "application/vnd.github+json");
                wc.Encoding = Encoding.UTF8;
                json = await wc.DownloadStringTaskAsync(ApiUrl);
            }
            var ser = new System.Web.Script.Serialization.JavaScriptSerializer();
            var m = ser.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json);
            object tag, assets, body;
            if (!m.TryGetValue("tag_name", out tag)) return null;
            var ver = Parse(tag as string);
            if (ver == null || ver <= new Version(Program.Version)) return null;
            var r = new Release { Ver = ver, Tag = (string)tag };
            if (m.TryGetValue("body", out body)) r.Notes = body as string;
            if (m.TryGetValue("assets", out assets))
                foreach (System.Collections.Generic.Dictionary<string, object> a in (System.Collections.IEnumerable)assets)
                {
                    object name, url, digest;
                    if (!a.TryGetValue("name", out name) || !((string)name).EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    if (a.TryGetValue("browser_download_url", out url)) r.ZipUrl = (string)url;
                    if (a.TryGetValue("digest", out digest) && digest is string && ((string)digest).StartsWith("sha256:"))
                        r.Sha256 = ((string)digest).Substring(7).ToLowerInvariant();
                    break;
                }
            return r.ZipUrl == null ? null : r;
        }

        /// Baixa, confere e instala por cima da pasta do app. Depois disso é só reiniciar.
        public static async Task InstallAsync(Release r)
        {
            var uri = new Uri(r.ZipUrl);
            bool testUrl = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POKEIDLEMULTI_UPDATE_URL"));
            if (!testUrl && (uri.Scheme != "https" || !(uri.Host == "github.com" || uri.Host.EndsWith(".githubusercontent.com"))))
                throw new InvalidOperationException("endereço de download inesperado: " + uri.Host);
            byte[] zip;
            using (var wc = new System.Net.WebClient())
            {
                wc.Headers.Add("User-Agent", "PokeIdleMulti-updater");
                zip = await wc.DownloadDataTaskAsync(uri);
            }
            if (r.Sha256 != null)
                using (var h = System.Security.Cryptography.SHA256.Create())
                    if (BitConverter.ToString(h.ComputeHash(zip)).Replace("-", "").ToLowerInvariant() != r.Sha256)
                        throw new InvalidOperationException("o arquivo baixado não confere (SHA-256)");

            string tmp = Path.Combine(Config.AppDir, "update-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmp);
                File.WriteAllBytes(tmp + ".zip", zip);
                System.IO.Compression.ZipFile.ExtractToDirectory(tmp + ".zip", tmp);
                // o zip pode ter os arquivos na raiz ou dentro de uma pasta
                string src = tmp;
                if (!File.Exists(Path.Combine(src, "PokeIdleMulti.exe")))
                {
                    var subs = Directory.GetDirectories(tmp);
                    if (subs.Length == 1 && File.Exists(Path.Combine(subs[0], "PokeIdleMulti.exe"))) src = subs[0];
                    else throw new InvalidOperationException("o pacote não contém o PokeIdleMulti.exe");
                }
                await Task.Run(delegate { Replace(src, AppDir); });
            }
            finally
            {
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
                try { if (File.Exists(tmp + ".zip")) File.Delete(tmp + ".zip"); } catch { }
            }
        }

        static void Replace(string src, string dst)
        {
            var moved = new System.Collections.Generic.List<string[]>(); // {destino, .old}
            var created = new System.Collections.Generic.List<string>();
            try
            {
                foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                {
                    string rel = f.Substring(src.Length).TrimStart('\\');
                    string target = Path.Combine(dst, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    if (File.Exists(target))
                    {
                        string old = target + ".old";
                        for (int i = 2; File.Exists(old); i++)
                        {
                            try { File.Delete(old); } catch { old = target + "." + i + ".old"; }
                        }
                        File.Move(target, old);
                        moved.Add(new[] { target, old });
                    }
                    else created.Add(target);
                    File.Copy(f, target);
                }
            }
            catch
            {
                foreach (var c in created) try { File.Delete(c); } catch { }
                for (int i = moved.Count - 1; i >= 0; i--)
                    try { if (File.Exists(moved[i][0])) File.Delete(moved[i][0]); File.Move(moved[i][1], moved[i][0]); } catch { }
                throw;
            }
        }

        /// Apaga os *.old de uma atualização anterior (já não estão mais em uso).
        public static void CleanupOld()
        {
            try
            {
                foreach (var f in Directory.GetFiles(AppDir, "*.old", SearchOption.AllDirectories))
                    try { File.Delete(f); } catch { }
            }
            catch { }
        }

        public static void Restart()
        {
            var psi = new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath,
                "--wait-pid " + System.Diagnostics.Process.GetCurrentProcess().Id) { UseShellExecute = false, WorkingDirectory = AppDir };
            System.Diagnostics.Process.Start(psi);
        }
    }

    // Entrada em HKCU\...\Run: abre o app minimizado na bandeja ao entrar no Windows.
    static class Autostart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "PokeIdleMulti";
        static string Command { get { return "\"" + Application.ExecutablePath + "\" --tray"; } }

        public static bool IsEnabled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && k.GetValue(Name) != null;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (on) k.SetValue(Name, Command);
                    else if (k.GetValue(Name) != null) k.DeleteValue(Name);
                }
            }
            catch (Exception ex) { MessageBox.Show("Não foi possível alterar a inicialização com o Windows:\n" + ex.Message); }
        }

        // Se a pasta do app mudou de lugar, atualiza o caminho salvo.
        public static void RefreshPath()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Key, true))
                {
                    if (k == null) return;
                    var v = k.GetValue(Name) as string;
                    if (v != null && v != Command) k.SetValue(Name, Command);
                }
            }
            catch { }
        }
    }

    class Config
    {
        public string Url = Program.DefaultUrl;
        public string[] Names = { "Conta 1", "Conta 2", "Conta 3", "Conta 4" };
        public string[] Pages = { "", "", "", "" };      // última URL de cada conta
        public string[] Scrolls = { "", "", "", "" };    // "x,y" da última rolagem
        public bool[] Muted = { false, false, false, false };
        public bool[] ViewOff = { false, false, false, false }; // visualização desligada (página segue rodando)
        public int[] Volume = { 100, 100, 100, 100 }; // volume de cada conta, 0-100
        public int RenderScale = 100; // resolução interna das contas, em % (100, 75, 50)
        public int Focus = -1; // -1 = grade
        public int Count = 4;  // quantas contas abrir (1-4; o jogo permite até 4 por usuário)
        public int Tab = 0;    // 0 = Contas, 1 = Lives
        // Lives: cada conta do jogo tem a sua Twitch e a sua Kick (perfis separados) e até 5 lives.
        public const int MaxLives = 5, MaxPerPlatform = 3;
        public int LiveAcc = 0;                                   // conta mostrada na aba Lives
        public int[] LiveSlots = { 2, 2, 2, 2 };                  // quantas lives cada conta tem (0-5)
        public bool[] LiveOn = { false, false, false, false };    // lives da conta ligadas (rodam mesmo fora da aba)
        public bool[] LiveAuto = { false, false, false, false };  // Auto: mantém as lives nos oficiais ao vivo com pontos
        public string[][] LiveCh = NewLiveCh();                   // "twitch:canal" / "kick:canal"
        public string[] TwitchUser = { "", "", "", "" };          // login vinculado (só para mostrar e checar duplicata)
        public string[] KickUser = { "", "", "", "" };
        public int LiveAudio = -1;  // conta*5+live que toca som (as outras ficam mudas); -1 = nenhuma
        public int LiveFocus = -1;  // live em foco na conta mostrada
        static string[][] NewLiveCh() { var r = new string[4][]; for (int i = 0; i < 4; i++) r[i] = new[] { "", "", "", "", "" }; return r; }
        public System.Collections.Generic.List<string> LiveFavs = new System.Collections.Generic.List<string>();
        public bool PauseHidden = true; // contas não exibidas (bandeja / atrás do foco) param de desenhar
        public bool FreezeInTray = false; // congela todas as contas enquanto o app está na bandeja
        public bool MinimalRam { get { return true; } } // sempre manda a memória ociosa para o SSD (pagefile)
        public bool HuntExt { get { return true; } } // extensão "/hunt for PokeIdle" sempre ligada
        public int Fps = 30;            // limite de FPS das contas visíveis
        public bool ReduceMotion = true; // pede ao site "prefers-reduced-motion" (corta animações decorativas)
        public bool TrayTipShown = false;
        public string Window = ""; // x,y,w,h,max

        public static string AppDir { get { return Dir; } }
        static string Dir
        {
            get
            {
                string over = Environment.GetEnvironmentVariable("POKEIDLEMULTI_HOME");
                if (!string.IsNullOrEmpty(over)) return over;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PokeIdleMulti");
            }
        }
        public static string DataDir { get { return Path.Combine(Dir, "WebView2Data"); } }
        static string FilePath { get { return Path.Combine(Dir, "config.ini"); } }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (!File.Exists(FilePath)) return c;
                foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq < 0) continue;
                    string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
                    if (k == "url") c.Url = v;
                    else if (k == "focus") int.TryParse(v, out c.Focus);
                    else if (k == "count") { int n; if (int.TryParse(v, out n)) c.Count = Math.Max(1, Math.Min(4, n)); }
                    else if (k == "tab") c.Tab = v == "1" ? 1 : 0;
                    else if (k == "liveacc") { int n; if (int.TryParse(v, out n)) c.LiveAcc = Math.Max(0, Math.Min(3, n)); }
                    else if (k == "liveaudio") int.TryParse(v, out c.LiveAudio);
                    else if (k == "livefocus") int.TryParse(v, out c.LiveFocus);
                    else if (k.Length == 5 && k.StartsWith("lch") && "0123".IndexOf(k[3]) >= 0 && "01234".IndexOf(k[4]) >= 0)
                        c.LiveCh[k[3] - '0'][k[4] - '0'] = v;
                    else if (k == "livefavs") { foreach (var f in v.Split('|')) if (f.Trim().Length > 0 && !c.LiveFavs.Contains(f.Trim())) c.LiveFavs.Add(f.Trim()); }
                    else if (k == "pausehidden") c.PauseHidden = v != "0";
                    else if (k == "reducemotion") c.ReduceMotion = v != "0";
                    else if (k == "freezetray") c.FreezeInTray = v == "1";
                    else if (k == "renderscale") { int rs; if (int.TryParse(v, out rs)) c.RenderScale = Math.Max(25, Math.Min(100, rs)); }
                    else if (k == "fps") { int.TryParse(v, out c.Fps); if (c.Fps < 5 || c.Fps > 240) c.Fps = 30; }
                    else if (k == "traytip") c.TrayTipShown = v == "1";
                    else if (k == "window") c.Window = v;
                    else if (k.Length >= 5 && "0123".IndexOf(k[k.Length - 1]) >= 0)
                    {
                        int i = k[k.Length - 1] - '0';
                        string kind = k.Substring(0, k.Length - 1);
                        if (kind == "name") c.Names[i] = v;
                        else if (kind == "mute") c.Muted[i] = v == "1";
                        else if (kind == "viewoff") c.ViewOff[i] = v == "1";
                        else if (kind == "volume") { int vol; if (int.TryParse(v, out vol)) c.Volume[i] = Math.Max(0, Math.Min(100, vol)); }
                        else if (kind == "page") c.Pages[i] = v;
                        else if (kind == "scroll") c.Scrolls[i] = v;
                        else if (kind == "liveslots") { int n; if (int.TryParse(v, out n)) c.LiveSlots[i] = Math.Max(0, Math.Min(MaxLives, n)); }
                        else if (kind == "liveon") c.LiveOn[i] = v == "1";
                        else if (kind == "liveauto") c.LiveAuto[i] = v == "1";
                        else if (kind == "twuser") c.TwitchUser[i] = v;
                        else if (kind == "kkuser") c.KickUser[i] = v;
                    }
                }
                if (c.Focus < -1 || c.Focus >= c.Count) c.Focus = -1;
                if (c.LiveFocus < -1 || c.LiveFocus >= MaxLives) c.LiveFocus = -1;
                if (c.LiveAudio < -1 || c.LiveAudio >= 4 * MaxLives) c.LiveAudio = -1;
                // versão anterior abria a landing page; o jogo fica em /app
                if (c.Url.TrimEnd('/') == "https://pokeidle.io" || c.Url.Length == 0) c.Url = Program.DefaultUrl;
            }
            catch { }
            return c;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.AppendLine("url=" + Url);
                sb.AppendLine("focus=" + Focus);
                sb.AppendLine("count=" + Count);
                sb.AppendLine("tab=" + Tab);
                sb.AppendLine("liveacc=" + LiveAcc);
                sb.AppendLine("liveaudio=" + LiveAudio);
                sb.AppendLine("livefocus=" + LiveFocus);
                sb.AppendLine("livefavs=" + string.Join("|", LiveFavs.ToArray()));
                sb.AppendLine("pausehidden=" + (PauseHidden ? "1" : "0"));
                sb.AppendLine("fps=" + Fps);
                sb.AppendLine("reducemotion=" + (ReduceMotion ? "1" : "0"));
                sb.AppendLine("freezetray=" + (FreezeInTray ? "1" : "0"));
                sb.AppendLine("renderscale=" + RenderScale);
                sb.AppendLine("traytip=" + (TrayTipShown ? "1" : "0"));
                sb.AppendLine("window=" + Window);
                for (int i = 0; i < 4; i++)
                {
                    sb.AppendLine("name" + i + "=" + Names[i]);
                    sb.AppendLine("mute" + i + "=" + (Muted[i] ? "1" : "0"));
                    sb.AppendLine("viewoff" + i + "=" + (ViewOff[i] ? "1" : "0"));
                    sb.AppendLine("volume" + i + "=" + Volume[i]);
                    sb.AppendLine("page" + i + "=" + Pages[i]);
                    sb.AppendLine("scroll" + i + "=" + Scrolls[i]);
                    sb.AppendLine("liveslots" + i + "=" + LiveSlots[i]);
                    sb.AppendLine("liveon" + i + "=" + (LiveOn[i] ? "1" : "0"));
                    sb.AppendLine("liveauto" + i + "=" + (LiveAuto[i] ? "1" : "0"));
                    sb.AppendLine("twuser" + i + "=" + TwitchUser[i]);
                    sb.AppendLine("kkuser" + i + "=" + KickUser[i]);
                    for (int s = 0; s < MaxLives; s++) sb.AppendLine("lch" + i + s + "=" + LiveCh[i][s]);
                }
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Encoding.UTF8);
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                else File.Move(tmp, FilePath);
            }
            catch { }
        }
    }

    // ---------- DirectComposition (só o necessário para ampliar a imagem do WebView) ----------
    [StructLayout(LayoutKind.Sequential)]
    struct D2DMatrix3x2 { public float M11, M12, M21, M22, Dx, Dy; }

    [ComImport, Guid("c37ea93a-e7aa-450d-b16f-9746cb0407f3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDCompositionDevice
    {
        [PreserveSig] int Commit();
        [PreserveSig] int WaitForCommitCompletion();
        [PreserveSig] int GetFrameStatistics(IntPtr stats);
        [PreserveSig] int CreateTargetForHwnd(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool topmost, out IDCompositionTarget target);
        [PreserveSig] int CreateVisual(out IDCompositionVisual visual);
    }

    [ComImport, Guid("eacdd04c-117e-4e17-88f4-d1b12b0e3d89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDCompositionTarget
    {
        [PreserveSig] int SetRoot(IDCompositionVisual visual);
    }

    [ComImport, Guid("4d93059d-097b-4651-9a60-f0f25116e2f3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDCompositionVisual
    {
        [PreserveSig] int SetOffsetXAnim(IntPtr animation);   // 3
        [PreserveSig] int SetOffsetX(float x);                // 4
        [PreserveSig] int SetOffsetYAnim(IntPtr animation);   // 5
        [PreserveSig] int SetOffsetY(float y);                // 6
        [PreserveSig] int SetTransformObj(IntPtr transform);  // 7
        [PreserveSig] int SetTransform(ref D2DMatrix3x2 m);   // 8
        [PreserveSig] int SetTransformParent(IntPtr visual);  // 9
        [PreserveSig] int SetEffect(IntPtr effect);           // 10
        [PreserveSig] int SetBitmapInterpolationMode(int mode); // 11 (0 = vizinho mais próximo, 1 = linear)
    }

    static class DComp
    {
        [DllImport("dcomp.dll")] public static extern int DCompositionCreateDevice2(IntPtr renderingDevice, ref Guid iid, out IntPtr device);
        [DllImport("user32.dll")] public static extern IntPtr SetCursor(IntPtr hCursor);
        [DllImport("user32.dll")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT e);
        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT { public int cbSize; public uint dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }
        public static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }
    }

    // Hospeda o WebView2 de uma conta. Escala 1 = modo normal (janela do próprio Chromium).
    // Escala < 1 = "resolução interna reduzida": a página é desenhada numa superfície menor e o
    // compositor do Windows (DirectComposition) amplia na tela; o mouse é repassado com as coordenadas
    // convertidas. Menos pixels para rasterizar e compor por quadro = menos GPU.
    class WebHost : Control
    {
        public readonly double RenderScale;
        CoreWebView2Controller ctl;
        CoreWebView2CompositionController comp;
        IDCompositionDevice dev;
        IDCompositionTarget target;
        IDCompositionVisual visual;
        Form hookedForm;
        bool tracking;

        public event EventHandler ZoomFactorChanged;
        // Lives: a página continua "visível" para o Chromium mesmo com o painel escondido (outra aba,
        // outra conta, bandeja). Página escondida pausa/adia o vídeo, e aí a live não conta.
        public bool AlwaysVisible;

        public WebHost(double scale)
        {
            RenderScale = scale >= 0.99 ? 1 : Math.Max(0.25, scale);
            SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Selectable, true);
            BackColor = Color.Black;
            TabStop = true;
        }

        public CoreWebView2 CoreWebView2 { get { return ctl == null ? null : ctl.CoreWebView2; } }
        public double ZoomFactor
        {
            get { return ctl == null ? 1 : ctl.ZoomFactor; }
            set { if (ctl != null) ctl.ZoomFactor = value; }
        }
        // Largura/altura (px físicos) em que a página é realmente desenhada.
        public int RenderWidth { get { return RenderScale >= 1 ? Width : Math.Max(1, (int)Math.Round(Width * RenderScale)); } }
        // mesma proporção da largura, para o layout continuar 1920x1080
        public int RenderHeight { get { return RenderScale >= 1 || Width < 1 ? Height : Math.Max(1, (int)Math.Round(Height * (double)RenderWidth / Width)); } }

        public async Task EnsureCoreWebView2Async(CoreWebView2Environment env, CoreWebView2ControllerOptions opts)
        {
            if (ctl != null) return;
            if (RenderScale >= 1)
                ctl = await env.CreateCoreWebView2ControllerAsync(Handle, opts);
            else
            {
                comp = await env.CreateCoreWebView2CompositionControllerAsync(Handle, opts);
                ctl = comp;
                SetupComposition();
                comp.CursorChanged += delegate { if (ClientRectangle.Contains(PointToClient(MousePosition))) DComp.SetCursor(comp.Cursor); };
            }
            if (IsDisposed) { ctl.Close(); ctl = null; return; }
            ctl.DefaultBackgroundColor = Color.Black;
            ctl.ZoomFactorChanged += delegate { if (ZoomFactorChanged != null) ZoomFactorChanged(this, EventArgs.Empty); };
            ctl.AcceleratorKeyPressed += OnAccelerator;
            ctl.MoveFocusRequested += delegate(object s, CoreWebView2MoveFocusRequestedEventArgs e)
            {
                // Tab saindo da página: devolve o foco para o formulário
                var f = FindForm(); if (f != null) f.SelectNextControl(this, e.Reason == CoreWebView2MoveFocusReason.Next, true, true, true);
                e.Handled = true;
            };
            hookedForm = FindForm();
            if (hookedForm != null) hookedForm.Move += OnFormMove;
            if (comp != null)
            {
                // CSS px por px físico = RasterizationScale x Zoom. Com a superfície RenderScale vezes menor,
                // a rasterização cai na mesma proporção e o layout continua 1920x1080 com o mesmo zoom.
                ctl.ShouldDetectMonitorScaleChanges = false;
                ApplyRaster();
            }
            SyncBounds();
            ctl.IsVisible = Visible || AlwaysVisible;
        }

        void SetupComposition()
        {
            Guid iid = typeof(IDCompositionDevice).GUID;
            IntPtr p;
            DComp.Check(DComp.DCompositionCreateDevice2(IntPtr.Zero, ref iid, out p));
            try { dev = (IDCompositionDevice)Marshal.GetObjectForIUnknown(p); }
            finally { Marshal.Release(p); }
            DComp.Check(dev.CreateTargetForHwnd(Handle, true, out target));
            DComp.Check(dev.CreateVisual(out visual));
            DComp.Check(target.SetRoot(visual));
            visual.SetBitmapInterpolationMode(1); // linear: amplia suave em vez de pixelado
            comp.RootVisualTarget = visual;
            DComp.Check(dev.Commit());
        }

        void SyncBounds()
        {
            if (ctl == null || Width < 1 || Height < 1) return;
            int rw = RenderWidth, rh = RenderHeight;
            ApplyRaster();
            ctl.Bounds = new Rectangle(0, 0, rw, rh);
            if (visual != null)
            {
                var m = new D2DMatrix3x2 { M11 = (float)Width / rw, M22 = (float)Height / rh };
                visual.SetTransform(ref m);
                dev.Commit();
            }
        }

        void ApplyRaster()
        {
            if (comp == null) return;
            double r = (DeviceDpi / 96.0) * ((double)RenderWidth / Math.Max(1, Width));
            if (Width < 1) r = (DeviceDpi / 96.0) * RenderScale;
            if (Math.Abs(ctl.RasterizationScale - r) > 0.0005) ctl.RasterizationScale = r;
        }

        protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); ApplyRaster(); }

        void OnFormMove(object s, EventArgs e) { if (ctl != null) try { ctl.NotifyParentWindowPositionChanged(); } catch { } }

        void OnAccelerator(object s, CoreWebView2AcceleratorKeyPressedEventArgs e)
        {
            if (e.KeyEventKind != CoreWebView2KeyEventKind.KeyDown && e.KeyEventKind != CoreWebView2KeyEventKind.SystemKeyDown) return;
            var f = FindForm() as MainForm;
            if (f != null && f.HandleHotkey((Keys)e.VirtualKey | ModifierKeys)) e.Handled = true;
        }

        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); SyncBounds(); }
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (ctl != null) try { ctl.IsVisible = Visible || AlwaysVisible; } catch { }
        }
        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            if (ctl != null) try { ctl.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); } catch { }
        }

        static int Lo(IntPtr v) { return (short)((long)v & 0xFFFF); }
        static int Hi(IntPtr v) { return (short)(((long)v >> 16) & 0xFFFF); }

        protected override void WndProc(ref Message m)
        {
            if (comp != null)
            {
                const int WM_SETCURSOR = 0x20, WM_MOUSEMOVE = 0x200, WM_LAST = 0x20E, WM_MOUSELEAVE = 0x2A3;
                const int WM_MOUSEWHEEL = 0x20A, WM_MOUSEHWHEEL = 0x20E, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONDBLCLK = 0x20D;
                int msg = m.Msg;
                if (msg == WM_SETCURSOR && Lo(m.LParam) == 1) { DComp.SetCursor(comp.Cursor); m.Result = (IntPtr)1; return; }
                if (msg == WM_MOUSELEAVE)
                {
                    tracking = false;
                    try { comp.SendMouseInput(CoreWebView2MouseEventKind.Leave, CoreWebView2MouseEventVirtualKeys.None, 0, Point.Empty); } catch { }
                    return;
                }
                if (msg >= WM_MOUSEMOVE && msg <= WM_LAST)
                {
                    Point pt;
                    uint data = 0;
                    if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
                    {
                        pt = PointToClient(new Point(Lo(m.LParam), Hi(m.LParam))); // roda vem em coordenadas de tela
                        data = unchecked((uint)Hi(m.WParam));
                    }
                    else
                    {
                        pt = new Point(Lo(m.LParam), Hi(m.LParam));
                        if (msg >= WM_XBUTTONDOWN && msg <= WM_XBUTTONDBLCLK) data = (uint)Hi(m.WParam);
                    }
                    if (msg == WM_MOUSEMOVE && !tracking)
                    {
                        var t = new DComp.TRACKMOUSEEVENT { cbSize = Marshal.SizeOf(typeof(DComp.TRACKMOUSEEVENT)), dwFlags = 2 /*TME_LEAVE*/, hwndTrack = Handle };
                        tracking = DComp.TrackMouseEvent(ref t);
                    }
                    bool down = msg == 0x201 || msg == 0x204 || msg == 0x207 || msg == WM_XBUTTONDOWN || msg == 0x203 || msg == 0x206 || msg == 0x209 || msg == WM_XBUTTONDBLCLK;
                    bool up = msg == 0x202 || msg == 0x205 || msg == 0x208 || msg == 0x20C;
                    if (down) { if (!Focused) Focus(); Capture = true; }
                    var vk = (CoreWebView2MouseEventVirtualKeys)(Lo(m.WParam) & 0xFFFF);
                    if (up && (vk & (CoreWebView2MouseEventVirtualKeys.LeftButton | CoreWebView2MouseEventVirtualKeys.RightButton | CoreWebView2MouseEventVirtualKeys.MiddleButton | CoreWebView2MouseEventVirtualKeys.XButton1 | CoreWebView2MouseEventVirtualKeys.XButton2)) == 0)
                        Capture = false;
                    if (Width > 0 && Height > 0)
                        pt = new Point((int)Math.Floor(pt.X * (double)RenderWidth / Width), (int)Math.Floor(pt.Y * (double)RenderHeight / Height));
                    try { comp.SendMouseInput((CoreWebView2MouseEventKind)msg, vk, data, pt); } catch { }
                    return;
                }
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (hookedForm != null) { hookedForm.Move -= OnFormMove; hookedForm = null; }
                if (ctl != null) { try { ctl.Close(); } catch { } ctl = null; comp = null; }
                if (visual != null) { Marshal.ReleaseComObject(visual); visual = null; }
                if (target != null) { Marshal.ReleaseComObject(target); target = null; }
                if (dev != null) { Marshal.ReleaseComObject(dev); dev = null; }
            }
            base.Dispose(disposing);
        }
    }

    class Pane : Panel
    {
        // Resolução virtual que cada conta "enxerga", independente do tamanho do painel.
        public const int VirtualW = 1920, VirtualH = 1080;

        public readonly int Index;
        public WebHost Web; // recriado quando a conta é descarregada (fecha o processo e libera a RAM)
        public bool ExtensionsChecked; // instalação da extensão já conferida nesta sessão
        CoreWebView2Environment env;
        readonly Panel view;
        readonly TextBox nameBox;
        readonly Button muteBtn, backBtn, fwdBtn, viewBtn;
        readonly TrackBar volBar;
        readonly Label fpsLabel;
        bool fpsBusy;

        // Lê o contador de quadros da página (chamado 1x/s com a janela aberta).
        public async void PollFps()
        {
            var core = Web.CoreWebView2;
            if (core == null || !Web.Visible || core.IsSuspended) { SetFpsText(""); return; }
            if (fpsBusy) return;
            fpsBusy = true;
            try
            {
                string r = await core.ExecuteScriptAsync("window.__pimReadFps?window.__pimReadFps():-1");
                int v;
                if (int.TryParse(r, out v) && v >= 0) SetFpsText(v + " fps");
            }
            catch { }
            finally { fpsBusy = false; }
        }

        public void SetFpsText(string t) { if (fpsLabel.Text != t) fpsLabel.Text = t; }
        readonly System.Windows.Forms.Timer volTimer = new System.Windows.Forms.Timer { Interval = 120 };
        readonly Label offLabel;
        bool lastHidden;
        readonly MainForm owner;
        bool restoredScroll;

        static readonly Color HeaderBg = Color.FromArgb(32, 34, 40);
        static readonly Color Fg = Color.FromArgb(220, 220, 225);

        public Pane(MainForm owner, int index)
        {
            this.owner = owner;
            Index = index;
            Padding = new Padding(1);
            BackColor = Color.FromArgb(50, 52, 60);

            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, Height = 28, BackColor = HeaderBg,
                WrapContents = false, Padding = new Padding(2, 2, 2, 0)
            };
            nameBox = new TextBox
            {
                Width = 100, Text = owner.Cfg.Names[index], BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(45, 47, 55), ForeColor = Fg, Margin = new Padding(2, 1, 6, 0)
            };
            nameBox.TextChanged += delegate { owner.Cfg.Names[Index] = nameBox.Text; owner.SaveSoon(); };
            header.Controls.Add(nameBox);

            backBtn = Btn("◀", "Voltar (Alt+←)", delegate { if (Web.CoreWebView2 != null && Web.CoreWebView2.CanGoBack) Web.CoreWebView2.GoBack(); });
            fwdBtn = Btn("▶", "Avançar (Alt+→)", delegate { if (Web.CoreWebView2 != null && Web.CoreWebView2.CanGoForward) Web.CoreWebView2.GoForward(); });
            header.Controls.Add(backBtn);
            header.Controls.Add(fwdBtn);
            header.Controls.Add(Btn("⟳", "Recarregar (F5)", delegate { if (Web.CoreWebView2 != null) Web.CoreWebView2.Reload(); }));
            header.Controls.Add(Btn("⌂", "Ir para a página inicial do jogo", delegate { owner.GoHome(this); }));
            muteBtn = Btn("", "Mutar / desmutar", delegate { ToggleMute(); });
            header.Controls.Add(muteBtn);
            volBar = new TrackBar
            {
                AutoSize = false, Width = 70, Height = 22, Minimum = 0, Maximum = 100, TickStyle = TickStyle.None,
                SmallChange = 5, LargeChange = 10, Value = owner.Cfg.Volume[index], BackColor = HeaderBg,
                Margin = new Padding(0, 1, 2, 0), TabStop = false
            };
            volBar.ValueChanged += delegate
            {
                owner.Cfg.Volume[Index] = volBar.Value;
                owner.Tips.SetToolTip(volBar, "Volume desta conta: " + volBar.Value + "%");
                volTimer.Stop(); volTimer.Start(); // aplica quando parar de arrastar
                owner.SaveSoon();
            };
            volTimer.Tick += delegate { volTimer.Stop(); ApplyVolume(); };
            owner.Tips.SetToolTip(volBar, "Volume desta conta: " + volBar.Value + "%");
            header.Controls.Add(volBar);
            viewBtn = Btn("", "Ligar / desligar a visualização desta conta.\nDesligada, ela não é desenhada (economiza CPU/GPU), mas o jogo continua aberto e rodando.", delegate { ToggleView(); });
            header.Controls.Add(viewBtn);
            header.Controls.Add(Btn("⛶", "Focar esta conta / voltar à grade (Ctrl+" + (index + 1) + ")", delegate { owner.ToggleFocus(Index); }));
            header.Controls.Add(Btn("🛠", "DevTools", delegate { if (Web.CoreWebView2 != null) Web.CoreWebView2.OpenDevToolsWindow(); }));
            fpsLabel = new Label
            {
                AutoSize = false, Width = 58, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Text = "",
                ForeColor = Color.FromArgb(140, 200, 140), Font = new Font("Consolas", 9f), Margin = new Padding(6, 1, 0, 0)
            };
            owner.Tips.SetToolTip(fpsLabel, "Quadros por segundo que o jogo está desenhando nesta conta");
            header.Controls.Add(fpsLabel);
            backBtn.Enabled = fwdBtn.Enabled = false;

            view = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            Web = NewHost();
            view.Controls.Add(Web);
            offLabel = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Visible = false,
                ForeColor = Color.FromArgb(150, 150, 160), BackColor = Color.FromArgb(18, 19, 23),
                Font = new Font("Segoe UI", 10f), Cursor = Cursors.Hand,
                Text = "Visualização desligada\nO jogo continua rodando em segundo plano.\n\nClique para ligar"
            };
            offLabel.Click += delegate { ToggleView(); };
            view.Controls.Add(offLabel);
            view.Resize += delegate { FitView(); };
            Controls.Add(view);
            Controls.Add(header);
            UpdateMuteBtn();
            UpdateViewBtn();
        }

        Button Btn(string text, string tip, EventHandler click)
        {
            var b = new Button
            {
                Text = text, Width = 26, Height = 22, FlatStyle = FlatStyle.Flat,
                ForeColor = Fg, BackColor = Color.FromArgb(45, 47, 55), Margin = new Padding(1, 1, 1, 0),
                Font = new Font("Segoe UI Symbol", 8.5f), TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            owner.Tips.SetToolTip(b, tip);
            return b;
        }

        // Encaixa o WebView em 16:9 dentro do painel e ajusta o zoom para que a página
        // tenha sempre um viewport de 1920x1080 CSS px (como um monitor 1080p a 100%).
        void FitView()
        {
            int W = view.ClientSize.Width, H = view.ClientSize.Height;
            if (W < 16 || H < 9) return;
            double s = Math.Min((double)W / VirtualW, (double)H / VirtualH);
            int w = Math.Max(1, (int)Math.Round(VirtualW * s)), h = Math.Max(1, (int)Math.Round(VirtualH * s));
            Web.Bounds = new Rectangle((W - w) / 2, (H - h) / 2, w, h);
            ApplyScale();
        }

        void ApplyScale()
        {
            if (Web.CoreWebView2 == null || Web.Width < 16) return;
            double dpi = DeviceDpi / 96.0;
            double z = Math.Max(0.25, Web.Width / (VirtualW * dpi)); // a redução da resolução é feita pela RasterizationScale
            if (Math.Abs(Web.ZoomFactor - z) > 0.0005) Web.ZoomFactor = z;
        }

        // Sempre pede o ambiente ao MainForm: se o navegador inteiro fechou (todas as contas
        // descarregadas) ou caiu, ele cria um novo em vez de usar um que já morreu.
        public async Task InitAsync()
        {
            var env = await owner.GetEnvAsync();
            this.env = env;
            restoredScroll = false;
            var opts = env.CreateCoreWebView2ControllerOptions();
            opts.ProfileName = "conta" + (Index + 1); // perfil isolado: cookies, localStorage, IndexedDB separados
            await Web.EnsureCoreWebView2Async(env, opts);

            var core = Web.CoreWebView2;
            // a extensão tem de estar no perfil antes da 1ª navegação (os scripts dela rodam no document_start)
            await owner.EnsureExtensionsAsync(this, core.Profile);
            var s = core.Settings;
            s.IsStatusBarEnabled = false;
            s.IsZoomControlEnabled = false;      // escala fixa: Ctrl+roda/Ctrl+/- não mudam
            s.IsPinchZoomEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = true;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            core.IsMuted = owner.Cfg.Muted[Index];
            await core.AddScriptToExecuteOnDocumentCreatedAsync(FpsLimiterJs);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(StreamWatchJs);
            volScriptId = null;
            ApplyVolume(); // define window.__pimVol antes do script de volume
            await core.AddScriptToExecuteOnDocumentCreatedAsync(VolumeJs);
            core.DOMContentLoaded += delegate { ApplyFps(); };
            ApplyMotion();
            core.NavigationStarting += delegate(object o, CoreWebView2NavigationStartingEventArgs e)
            {
                // link de canal da Twitch/Kick clicado no jogo: abre nas lives desta conta, não no lugar do jogo
                // (login/autorização da Twitch para vincular no jogo continua aqui mesmo)
                if (LiveSources.ParseChannelLink(e.Uri) != null)
                {
                    e.Cancel = true;
                    string u = e.Uri;
                    BeginInvoke((Action)delegate { owner.OpenLiveFromGame(Index, u); });
                    return;
                }
                ApplyMotion(); notLoginSince = DateTime.MaxValue;
            };

            // Popups (ex.: login) abrem dentro do mesmo painel em vez de criar outra janela.
            // Links da Twitch/Kick vão para a aba Lives desta conta.
            core.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
            {
                e.Handled = true;
                if (LiveSources.ParseChannelLink(e.Uri) != null)
                {
                    string u = e.Uri;
                    BeginInvoke((Action)delegate { owner.OpenLiveFromGame(Index, u); });
                    return;
                }
                core.Navigate(e.Uri);
            };
            core.DocumentTitleChanged += delegate { owner.Tips.SetToolTip(nameBox, core.DocumentTitle); };
            core.HistoryChanged += delegate { backBtn.Enabled = core.CanGoBack; fwdBtn.Enabled = core.CanGoForward; };
            core.SourceChanged += delegate { RememberPage(); };
            core.NavigationCompleted += delegate(object o, CoreWebView2NavigationCompletedEventArgs e)
            {
                ApplyScale();
                ApplyFps();
                RememberPage();
                if (!restoredScroll && e.IsSuccess) { restoredScroll = true; RestoreScroll(); }
            };
            core.IsMutedChanged += delegate { UpdateMuteBtn(); };
            core.ProcessFailed += delegate(object o, CoreWebView2ProcessFailedEventArgs e)
            {
                var kind = e.ProcessFailedKind;
                // navegador inteiro: o MainForm recria o ambiente e todas as contas
                if (kind == CoreWebView2ProcessFailedKind.BrowserProcessExited) return;
                // só a página desta conta travou ou fechou (o captcha e outros iframes se recuperam sozinhos)
                if (kind != CoreWebView2ProcessFailedKind.RenderProcessExited && kind != CoreWebView2ProcessFailedKind.RenderProcessUnresponsive) return;
                Log("processo da página falhou: " + kind + " / " + e.Reason);
                BeginInvoke((Action)delegate { RecoverPage(core, kind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive); });
            };
            Web.ZoomFactorChanged += delegate { ApplyScale(); }; // se algo mexer no zoom, volta ao valor fixo

            FitView();
            string start = owner.Cfg.Pages[Index];
            if (!IsGamePage(start)) start = owner.Cfg.Url;
            Navigate(start);
        }

        public void Navigate(string url)
        {
            if (Web.CoreWebView2 == null || string.IsNullOrWhiteSpace(url)) return;
            try { Web.CoreWebView2.Navigate(url); }
            catch (ArgumentException) { MessageBox.Show(owner, "URL inválida: " + url); }
        }

        static bool IsGamePage(string u)
        {
            return !string.IsNullOrEmpty(u) && (u.StartsWith("http://") || u.StartsWith("https://"));
        }

        void RememberPage()
        {
            string src = Web.CoreWebView2 == null ? null : Web.CoreWebView2.Source;
            if (IsGamePage(src) && owner.Cfg.Pages[Index] != src)
            {
                owner.Cfg.Pages[Index] = src;
                owner.SaveSoon();
            }
        }

        // Chamado periodicamente: guarda a rolagem atual (janela + maior container rolado).
        public async Task CaptureScrollAsync()
        {
            if (Web.CoreWebView2 == null) return;
            try
            {
                var t = Web.CoreWebView2.ExecuteScriptAsync("window.scrollX+','+window.scrollY");
                if (await Task.WhenAny(t, Task.Delay(3000)) != t) return;
                string r = (t.Result ?? "").Trim('"');
                if (r.Length > 0 && r != "null" && owner.Cfg.Scrolls[Index] != r)
                {
                    owner.Cfg.Scrolls[Index] = r;
                    owner.SaveSoon();
                }
            }
            catch { }
        }

        void RestoreScroll()
        {
            string sc = owner.Cfg.Scrolls[Index];
            if (string.IsNullOrEmpty(sc) || sc == "0,0") return;
            var parts = sc.Split(',');
            double x, y;
            if (parts.Length != 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            // o jogo carrega conteúdo aos poucos, então tenta por alguns segundos
            string js = string.Format(CultureInfo.InvariantCulture,
                "(function(x,y){{var n=0,t=setInterval(function(){{window.scrollTo(x,y);" +
                "if(++n>40||(Math.abs(window.scrollY-y)<2&&Math.abs(window.scrollX-x)<2))clearInterval(t);}},250);}})({0},{1});", x, y);
            try { var ignored = Web.CoreWebView2.ExecuteScriptAsync(js); } catch { }
        }

        public void ToggleMute()
        {
            owner.Cfg.Muted[Index] = !owner.Cfg.Muted[Index];
            if (Web.CoreWebView2 != null) Web.CoreWebView2.IsMuted = owner.Cfg.Muted[Index];
            UpdateMuteBtn();
            owner.SaveSoon();
        }

        public void SetMute(bool m)
        {
            if (owner.Cfg.Muted[Index] != m) ToggleMute();
        }

        void UpdateMuteBtn()
        {
            muteBtn.Text = owner.Cfg.Muted[Index] ? "🔇" : "🔊";
            owner.UpdateMuteAllBtn();
        }

        public void ToggleView() { SetViewOff(!owner.Cfg.ViewOff[Index]); }

        public void SetViewOff(bool off)
        {
            owner.Cfg.ViewOff[Index] = off;
            UpdateViewBtn();
            SetHiddenState(lastHidden);
            owner.SaveSoon();
        }

        void UpdateViewBtn()
        {
            bool off = owner.Cfg.ViewOff[Index];
            viewBtn.Text = "👁";
            viewBtn.ForeColor = off ? Color.FromArgb(90, 90, 100) : Fg;
            viewBtn.BackColor = off ? Color.FromArgb(70, 40, 40) : Color.FromArgb(45, 47, 55);
        }

        // Conta não exibida: WebView invisível = Chromium para de desenhar (sem GPU, sem rAF),
        // mas a página continua carregada, conectada e com timers rodando, igual aba em 2º plano.
        public void SetHiddenState(bool hidden)
        {
            lastHidden = hidden;
            bool off = owner.Cfg.ViewOff[Index];
            bool pause = off || (hidden && owner.Cfg.PauseHidden);
            if (Web.Visible == pause) Web.Visible = !pause;
            if (offLabel.Visible != off) offLabel.Visible = off;
            if (!pause) FitView();
            if (Web.CoreWebView2 != null)
            {
                try
                {
                    if (!pause && Web.CoreWebView2.IsSuspended) Web.CoreWebView2.Resume();
                    Web.CoreWebView2.MemoryUsageTargetLevel = pause
                        ? CoreWebView2MemoryUsageTargetLevel.Low
                        : CoreWebView2MemoryUsageTargetLevel.Normal;
                }
                catch { }
            }
            UpdateStatus();
            var ignored = UpdateFreezeAsync();
        }

        // ---------- congelamento (suspensão total da página) ----------
        // Conta oculta parada na tela de login: não tem nada para progredir, mas o captcha da
        // Cloudflare refaz um desafio pesado a cada ~2 min. Então ela é congelada (0% CPU) até
        // voltar a ser exibida. Opcionalmente, todas as contas congelam enquanto o app está na bandeja.
        string frozenReason; // null, "login" ou "bandeja"
        bool freezeBusy;

        public bool IsShown { get { return Web.Visible; } }

        public async Task UpdateFreezeAsync()
        {
            if (freezeBusy) return;
            if (frozenReason == "descarregada")
            {
                // conta descarregada voltou a ser exibida: recria o navegador dela
                if (!Web.Visible || env == null) return;
                freezeBusy = true;
                try
                {
                    frozenReason = null;
                    Log("exibida de novo -> recarregando");
                    await InitAsync();
                }
                catch (Exception ex) { Log("erro ao recriar: " + ex.Message); }
                finally { freezeBusy = false; UpdateStatus(); }
                return;
            }
            var core = Web.CoreWebView2;
            if (core == null) return;
            freezeBusy = true;
            try
            {
                if (Web.Visible)
                {
                    if (core.IsSuspended) core.Resume();
                    frozenReason = null;
                    return;
                }
                bool trayFreeze = owner.TrayFreezeActive;
                if (core.IsSuspended)
                {
                    // congelada só por causa da bandeja e a opção foi desligada -> descongela
                    if (frozenReason == "bandeja" && !trayFreeze) { core.Resume(); frozenReason = null; }
                    else return;
                }
                // Só conta como "tela de login" se o campo de senha estiver realmente na tela
                // (o jogo mantém formulários escondidos no DOM mesmo logado).
                var atLogin = await IsLoginScreenAsync(core);
                if (!atLogin.HasValue) { Log("check timeout"); return; } // tenta no próximo ciclo
                NoteLoginState(atLogin.Value);
                if (atLogin.Value && !Web.Visible)
                {
                    // Tela de login oculta: descarrega a página inteira (libera RAM e acaba com o
                    // captcha). Ao exibir a conta de novo, a página é recarregada.
                    frozenReason = "descarregada";
                    Log("login oculto -> descarregada");
                    Unload();
                    return;
                }
                if (trayFreeze && !Web.Visible)
                {
                    bool ok = await core.TrySuspendAsync();
                    Log("TrySuspend bandeja = " + ok);
                    if (ok) frozenReason = "bandeja";
                }
            }
            catch (Exception ex) { Log("erro: " + ex.Message); }
            finally
            {
                freezeBusy = false;
                UpdateStatus();
            }
        }


        // ---------- recuperação automática ----------
        readonly System.Collections.Generic.List<DateTime> recoveries = new System.Collections.Generic.List<DateTime>();

        void RecoverPage(CoreWebView2 core, bool unresponsive)
        {
            if (core != Web.CoreWebView2) return; // já foi recriada
            recoveries.RemoveAll(delegate(DateTime t) { return (DateTime.Now - t).TotalMinutes > 10; });
            if (recoveries.Count >= 3)
            {
                owner.Notify(Title + " travou de novo", "Ela já foi recarregada 3 vezes em 10 minutos. Recarregue manualmente quando quiser (botão ⟳).", ToolTipIcon.Warning);
                return;
            }
            recoveries.Add(DateTime.Now);
            try { core.Reload(); } catch { var ig = RecreateAsync(); }
            owner.Notify(Title + (unresponsive ? " parou de responder" : " fechou sozinha"), "A página foi recarregada automaticamente.", ToolTipIcon.Info);
        }

        // Todo o navegador caiu: recria esta conta no ambiente novo.
        public async Task RecoverBrowserAsync()
        {
            if (env == null) return;
            frozenReason = null;
            Unload();
            Web.Visible = !lastHidden || !owner.Cfg.PauseHidden;
            try { await InitAsync(); } catch (Exception ex) { Log("erro ao recuperar: " + ex.Message); }
            SetHiddenState(lastHidden);
        }

        public string Title { get { string n = owner.Cfg.Names[Index]; return string.IsNullOrWhiteSpace(n) ? "Conta " + (Index + 1) : n; } }

        // ---------- conta deslogada ----------
        // true = logada, false = na tela de login, null = ainda não se sabe
        bool? loggedIn;

        const string LoginCheckJs =
            "document.readyState!='complete'?'loading':[].some.call(document.querySelectorAll('input[type=password]'),function(i){" +
            "var r=i.getBoundingClientRect(),s=getComputedStyle(i);" +
            "return r.width>0&&r.height>0&&s.visibility!='hidden'&&s.display!='none'&&i.offsetParent!==null;})";

        // null se não deu para checar agora
        async Task<bool?> IsLoginScreenAsync(CoreWebView2 core)
        {
            var check = core.ExecuteScriptAsync(LoginCheckJs);
            if (await Task.WhenAny(check, Task.Delay(3000)) != check) return null;
            if (check.Result == "true") return true;
            if (check.Result == "\"loading\"") { notLoginSince = DateTime.MaxValue; return null; }
            if (check.Result == "false") return false;
            return null;
        }

        DateTime notLoginSince = DateTime.MaxValue;

        // Só conta como "logada" depois de 30 s seguidos sem a tela de login (enquanto a página
        // carrega, o formulário ainda não apareceu e isso não pode virar um aviso falso).
        void NoteLoginState(bool atLogin)
        {
            if (atLogin)
            {
                if (loggedIn == true)
                    owner.NotifyLoggedOut(Title);
                loggedIn = false;
                notLoginSince = DateTime.MaxValue;
                return;
            }
            if (notLoginSince == DateTime.MaxValue) notLoginSince = DateTime.Now;
            if ((DateTime.Now - notLoginSince).TotalSeconds >= 30) loggedIn = true;
        }

        // Chamado periodicamente para contas exibidas (as ocultas são vistas por UpdateFreezeAsync).
        public async Task CheckLoginAsync()
        {
            var core = Web.CoreWebView2;
            if (core == null || core.IsSuspended) return;
            try
            {
                var r = await IsLoginScreenAsync(core);
                if (r.HasValue) NoteLoginState(r.Value);
            }
            catch { }
        }

        // Destrói o WebView desta conta (o Chromium fecha o processo dela) e deixa um novo,
        // ainda não inicializado, no lugar. Ele só é criado de verdade quando a conta for exibida.
        void Unload()
        {
            var old = Web;
            Web = NewHost(); Web.Visible = false;
            view.Controls.Add(Web);
            view.Controls.Remove(old);
            old.Dispose();
            backBtn.Enabled = fwdBtn.Enabled = false;
            FitView();
        }

        WebHost NewHost() { return new WebHost(owner.Cfg.RenderScale / 100.0); }

        // Conta desativada no seletor "Contas": fecha o navegador dela (libera RAM/CPU).
        // Os dados (login, página, rolagem) ficam no perfil e voltam quando ela for reativada.
        public void CloseAccount()
        {
            frozenReason = null;
            Unload();
            SetFpsText("");
        }

        public async Task ReopenAsync()
        {
            Web.Visible = true;
            frozenReason = null;
            try { await InitAsync(); } catch (Exception ex) { Log("erro ao reabrir: " + ex.Message); }
            SetHiddenState(lastHidden);
        }

        // Troca a resolução interna: recria o navegador desta conta (recarrega a página).
        public async Task RecreateAsync()
        {
            if (Web.CoreWebView2 == null || env == null) return; // descarregada: usa a nova escala quando voltar
            bool vis = Web.Visible;
            Unload();
            Web.Visible = vis;
            frozenReason = null;
            try { await InitAsync(); } catch (Exception ex) { Log("erro ao recriar: " + ex.Message); }
            SetHiddenState(lastHidden);
        }

        void Log(string msg)
        {
            string f = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
            if (string.IsNullOrEmpty(f)) return;
            try { File.AppendAllText(f, DateTime.Now.ToString("HH:mm:ss") + " conta" + (Index + 1) + ": " + msg + Environment.NewLine); } catch { }
        }

        string PageToRestore()
        {
            string u = owner.Cfg.Pages[Index];
            return IsGamePage(u) ? u : owner.Cfg.Url;
        }

        void UpdateStatus()
        {
            bool frozen = (Web.CoreWebView2 != null && Web.CoreWebView2.IsSuspended) || frozenReason == "descarregada";
            nameBox.BackColor = frozen ? Color.FromArgb(35, 50, 80) : Color.FromArgb(45, 47, 55);
            string baseText = "Visualização desligada\nO jogo continua rodando em segundo plano.\n\nClique para ligar";
            if (frozenReason == "descarregada")
                baseText = "Visualização desligada\nConta estava na tela de login: página descarregada\npara não gastar CPU/RAM (o captcha pesa a cada 2 min).\n\nClique para ligar e recarregar";
            if (offLabel.Text != baseText) offLabel.Text = baseText;
        }

        // IMPORTANTE: os scripts injetados só podem mexer na página principal. Nos iframes (ex.: o captcha
        // Cloudflare Turnstile) funções nativas alteradas são detectadas e a verificação falha.
        // Limita requestAnimationFrame ao FPS escolhido (o jogo desenha em canvas a cada frame;
        // num monitor de 120-180 Hz isso multiplicava o custo de CPU/GPU por 4 contas).
        // Só escuta (não altera nada) as mensagens que o jogo já recebe do servidor e guarda a lista de
        // streamers oficiais da Twitch/Kick desta conta (ao vivo, com pontos, espectadores) e qual
        // Twitch/Kick está vinculada no jogo. O app lê isso para o dropdown e o modo Auto das lives.
        public const string StreamWatchJs =
            "(function(){if(window!==window.top||window.__pimWs)return;window.__pimWs=1;var W=window.WebSocket;if(!W)return;" +
            "function pick(o,k){if(!o)return null;return{login:String(o.login||''),vinc:!!(o.vinculado!=null?o.vinculado:o.login)," +
              "of:(Array.isArray(o.oficiais)?o.oficiais:[]).map(function(c){return{c:String(c[k]||c.login||c.slug||''),n:String(c.nome||''),v:!!c.aoVivo,a:!!c.ativo,e:+c.espectadores||0}})}}" +
            "function onMsg(ev){var d=ev.data;if(typeof d!=='string'||(d.indexOf('\"twitch\"')<0&&d.indexOf('\"kick\"')<0))return;" +
              "try{var m=JSON.parse(d),e=m&&m.estado;if(!e)return;var s=window.__pimStream||(window.__pimStream={});" +
              "if(e.twitch!==undefined)s.tw=pick(e.twitch,'login');if(e.kick!==undefined)s.kk=pick(e.kick,'slug');s.at=Date.now();}catch(x){}}" +
            "function P(u,p){var ws=arguments.length>1?new W(u,p):new W(u);try{ws.addEventListener('message',onMsg);}catch(x){}return ws;}" +
            "P.prototype=W.prototype;P.CONNECTING=0;P.OPEN=1;P.CLOSING=2;P.CLOSED=3;window.WebSocket=P;})();";

        // Lista de streamers oficiais vista pelo script acima (JSON), ou null.
        public async Task<string> ReadStreamInfoAsync()
        {
            var core = Web.CoreWebView2;
            if (core == null || core.IsSuspended || frozenReason != null) return null;
            try
            {
                var t = core.ExecuteScriptAsync("JSON.stringify(window.__pimStream||null)");
                if (await Task.WhenAny(t, Task.Delay(3000)) != t) return null;
                return t.Result;
            }
            catch { return null; }
        }

        public const string FpsLimiterJs =
            "(function(){if(window!==window.top||window.__pimFpsInstalled)return;window.__pimFpsInstalled=true;" +
            "var orig=window.requestAnimationFrame.bind(window),cbs=new Map(),id=0,pending=false,last=0;" +
            "function tick(t){var fps=window.__pimFps||60;var iv=1000/fps;" +
            "if(fps<240&&t-last<iv-2){orig(tick);return;}last=t;pending=false;var list=cbs;cbs=new Map();if(list.size)window.__pimFrames=(window.__pimFrames||0)+1;" +
            "list.forEach(function(cb){try{cb(t);}catch(e){setTimeout(function(){throw e;});}});}" +
            "window.requestAnimationFrame=function(cb){var i=++id;cbs.set(i,cb);if(!pending){pending=true;orig(tick);}return i;};" +
            "window.cancelAnimationFrame=function(i){cbs.delete(i);};" +
            // contador de FPS: quadros desenhados desde a última leitura / tempo decorrido
            "window.__pimReadFps=function(){var n=performance.now(),f=window.__pimFrames||0,t0=window.__pimFpsT||n;" +
            "window.__pimFrames=0;window.__pimFpsT=n;return n-t0>200?Math.round(f*1000/(n-t0)):-1;};})();";

        // Volume por conta: o WebView2 só sabe mutar, então um script na página multiplica o volume
        // de <audio>/<video> e põe um ganho entre o Web Audio do jogo e a saída de som.
        public const string VolumeJs =
            "(function(){if(window!==window.top||window.__pimVolInstalled)return;window.__pimVolInstalled=true;" +
            "if(typeof window.__pimVol!='number')window.__pimVol=1;" +
            "var clamp=function(v){return Math.max(0,Math.min(1,v));};" +
            // <audio>/<video>: o volume que o jogo pede fica guardado; o real é pedido x volume da conta
            "var d=Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype,'volume');var base=new WeakMap();var els=[];" +
            "function track(el){if(!base.has(el)){base.set(el,d.get.call(el));els.push(new WeakRef(el));}}" +
            "function apply(el){track(el);d.set.call(el,clamp(base.get(el)*window.__pimVol));}" +
            "Object.defineProperty(HTMLMediaElement.prototype,'volume',{configurable:true,enumerable:true," +
            "get:function(){return base.has(this)?base.get(this):d.get.call(this);}," +
            "set:function(v){track(this);base.set(this,v);d.set.call(this,clamp(v*window.__pimVol));}});" +
            "var play=HTMLMediaElement.prototype.play;HTMLMediaElement.prototype.play=function(){try{apply(this);}catch(e){}return play.apply(this,arguments);};" +
            // Web Audio: tudo que ia direto para a saída passa por um ganho da conta
            "var gains=[];var con=AudioNode.prototype.connect,dis=AudioNode.prototype.disconnect;" +
            "function master(ctx){if(!ctx.__pimGain){var g=ctx.createGain();g.gain.value=window.__pimVol;con.call(g,ctx.destination);ctx.__pimGain=g;gains.push(new WeakRef(g));}return ctx.__pimGain;}" +
            "AudioNode.prototype.connect=function(dst){if(typeof AudioDestinationNode!='undefined'&&dst instanceof AudioDestinationNode&&this!==dst.context.__pimGain){var a=[].slice.call(arguments);a[0]=master(dst.context);con.apply(this,a);return dst;}return con.apply(this,arguments);};" +
            "AudioNode.prototype.disconnect=function(dst){if(typeof AudioDestinationNode!='undefined'&&dst instanceof AudioDestinationNode&&dst.context.__pimGain&&this!==dst.context.__pimGain){var a=[].slice.call(arguments);a[0]=dst.context.__pimGain;return dis.apply(this,a);}return dis.apply(this,arguments);};" +
            "window.__pimApplyVol=function(v){window.__pimVol=v;" +
            "els.forEach(function(r){var el=r.deref();if(el)try{apply(el);}catch(e){}});" +
            "document.querySelectorAll('audio,video').forEach(function(el){try{apply(el);}catch(e){}});" +
            "gains.forEach(function(r){var g=r.deref();if(g)g.gain.value=v;});};" +
            "})();";

        string volScriptId;

        // Grava o volume para os próximos documentos (antes dos scripts do jogo) e aplica no atual.
        public async void ApplyVolume()
        {
            var core = Web.CoreWebView2;
            if (core == null) return;
            string v = (owner.Cfg.Volume[Index] / 100.0).ToString(CultureInfo.InvariantCulture);
            try
            {
                if (volScriptId != null) core.RemoveScriptToExecuteOnDocumentCreated(volScriptId);
                volScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync("if(window===window.top)window.__pimVol=" + v + ";");
                var ignored = core.ExecuteScriptAsync("window.__pimApplyVol?window.__pimApplyVol(" + v + "):(window.__pimVol=" + v + ");");
            }
            catch { }
        }

        public void ApplyMotion()
        {
            if (Web.CoreWebView2 == null) return;
            string json = "{\"features\":[{\"name\":\"prefers-reduced-motion\",\"value\":\"" + (owner.Cfg.ReduceMotion ? "reduce" : "") + "\"}]}";
            try { var ignored = Web.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", json); } catch { }
        }

        public void ApplyFps()
        {
            if (Web.CoreWebView2 == null) return;
            try { var ignored = Web.CoreWebView2.ExecuteScriptAsync("window.__pimFps=" + owner.Cfg.Fps + ";"); } catch { }
        }
    }

    // ---------- lives (Twitch e Kick) ----------
    // Cada conta do jogo tem a sua própria Twitch e a sua própria Kick, em perfis separados do
    // navegador ("twitch1".."twitch4", "kick1".."kick4"). As lives abrem a página real do canal
    // (twitch.tv/canal, kick.com/canal) com esse login, que é o que a Twitch e a Kick reconhecem
    // como "assistindo" (pontos do canal, bônus de streamer oficial).
    static class LiveSources
    {
        public class Source { public string P, C; public string Label { get { return Name(P) + ": " + C; } } }

        static readonly System.Text.RegularExpressions.Regex NameRx = new System.Text.RegularExpressions.Regex("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,60}$");

        public static string Name(string p) { return p == "kick" ? "Kick" : "Twitch"; }
        public static string Profile(string p, int acc) { return (p == "kick" ? "kick" : "twitch") + (acc + 1); }
        public static string Home(string p) { return p == "kick" ? "https://kick.com" : "https://www.twitch.tv"; }

        // "twitch:canal" / "kick:canal" (como fica salvo), só "canal" (usa a plataforma escolhida)
        // ou um link de twitch.tv / kick.com.
        public static Source Parse(string input, string defPlatform)
        {
            string t = (input ?? "").Trim();
            if (t.Length == 0) return null;
            if (t.StartsWith("kick:", StringComparison.OrdinalIgnoreCase)) return Named("kick", t.Substring(5).Trim());
            if (t.StartsWith("twitch:", StringComparison.OrdinalIgnoreCase)) return Named("twitch", t.Substring(7).Trim());
            if (!t.Contains(".") && !t.Contains("/")) return Named(defPlatform == "kick" ? "kick" : "twitch", t);
            if (!t.Contains("://")) t = "https://" + t;
            Uri u;
            if (!Uri.TryCreate(t, UriKind.Absolute, out u)) return null;
            string host = u.Host.ToLowerInvariant();
            var seg = u.AbsolutePath.Trim('/').Split('/');
            if (seg.Length > 0 && seg[0] == "popout" && seg.Length > 1) seg = new[] { seg[1] };
            if (host == "twitch.tv" || host.EndsWith(".twitch.tv")) return seg[0] != "videos" ? Named("twitch", seg[0]) : null;
            if (host == "kick.com" || host.EndsWith(".kick.com")) return Named("kick", seg[0]);
            return null;
        }

        static readonly string[] Reserved = {
            "directory", "videos", "settings", "p", "downloads", "jobs", "login", "signup", "search", "subscriptions",
            "wallet", "drops", "inventory", "turbo", "prime", "store", "messages", "friends", "following", "browse",
            "categories", "category", "dashboard", "terms-of-service", "privacy-policy", "community-guidelines", "help",
            "popout", "embed", "clips", "moderator", "u", "user", "oauth2", "authorize", "passport-callback", "activate", "creators", "brand", "privacy", "legal", "verify", "auth" };

        // Só links de canal (twitch.tv/canal, kick.com/canal); clipes, categorias etc. devolvem null.
        public static Source ParseChannelLink(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out u)) return null;
            string h = u.Host.ToLowerInvariant();
            if (h != "twitch.tv" && h != "www.twitch.tv" && h != "m.twitch.tv" && h != "kick.com" && h != "www.kick.com") return null;
            var seg = u.AbsolutePath.Trim('/').Split('/');
            if (seg[0].Length == 0 || Array.IndexOf(Reserved, seg[0].ToLowerInvariant()) >= 0) return null;
            if (seg.Length > 1 && seg[1] != "" && seg[1] != "about" && seg[1] != "chat") return null; // ex.: /canal/clip/..., /canal/videos
            return Named(h.EndsWith("kick.com") ? "kick" : "twitch", seg[0]);
        }

        static Source Named(string p, string name)
        {
            return NameRx.IsMatch(name ?? "") ? new Source { P = p, C = name.ToLowerInvariant() } : null;
        }

        public static string Url(Source s)
        {
            return s.P == "kick" ? "https://kick.com/" + Uri.EscapeDataString(s.C) : "https://www.twitch.tv/" + Uri.EscapeDataString(s.C);
        }

        // Roda nas páginas das lives: começa na qualidade mais baixa (leve; dá para trocar no player)
        // e sem o mudo do player (o som é cortado pelo app, sem o site saber: player mudo pode não contar).
        // Também esconde os menus laterais/de cima para sobrar espaço para o vídeo e o chat.
        public const string PageJs =
            "try{var h=location.hostname;" +
            "if(/(^|\\.)twitch\\.tv$/.test(h)){" +
              "if(!localStorage.getItem('video-quality'))localStorage.setItem('video-quality',JSON.stringify({default:'160p30'}));" +
              "localStorage.setItem('video-muted',JSON.stringify({default:false}));}" +
            "else if(/(^|\\.)kick\\.com$/.test(h)&&window.top===window){" +
              "localStorage.setItem('ambient_mode_enabled',JSON.stringify({state:{isOn:false},version:0}));}" +
            "var css=/(^|\\.)twitch\\.tv$/.test(h)?" +
              "'.top-nav,#side-nav,[data-a-target=\"side-nav-bar\"],[data-a-target=\"side-nav-bar-collapsed\"]{display:none!important}" +
              ".twilight-main,.top-nav__menu~*{padding-top:0!important}'" +
              ":'#sidebar-wrapper,nav.fixed.top-0{display:none!important}.header-space{padding-top:0!important;margin-top:0!important;--navbar-height:0px!important}';" +
            "var add=function(){if(document.head&&!document.getElementById('pim-css')){var s=document.createElement('style');s.id='pim-css';s.textContent=css;document.head.appendChild(s);}};" +
            "if(window.top===window){add();document.addEventListener('DOMContentLoaded',add);}" +
            "}catch(e){}";
    }

    // Janela para entrar (ou trocar) na Twitch/Kick de uma conta do jogo. Usa o perfil próprio
    // daquela conta: o login fica só ali, sem misturar com as outras contas.
    class LinkForm : Form
    {
        readonly MainForm owner;
        readonly int acc;
        readonly string platform;
        readonly WebView2 web;

        public LinkForm(MainForm owner, int acc, string platform)
        {
            this.owner = owner; this.acc = acc; this.platform = platform;
            Text = "Entrar na " + LiveSources.Name(platform) + " da " + owner.Cfg.Names[acc];
            Icon = owner.Icon;
            Size = new Size(1000, 760);
            StartPosition = FormStartPosition.CenterParent;
            var info = new Label
            {
                Dock = DockStyle.Top, Height = 44, Padding = new Padding(10, 6, 10, 0),
                BackColor = Color.FromArgb(40, 60, 100), ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f),
                Text = "Entre com a conta da " + LiveSources.Name(platform) + " que será usada SÓ pela " + owner.Cfg.Names[acc] +
                    " (cada conta do jogo precisa da sua). Depois de entrar, é só fechar esta janela." +
                    (platform == "kick" ? "  Na Kick, clique em \"Entrar\" / \"Log In\" no canto de cima." : "")
            };
            web = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(web);
            Controls.Add(info);
            Shown += async delegate
            {
                try
                {
                    var env = await owner.GetEnvAsync();
                    var opts = env.CreateCoreWebView2ControllerOptions();
                    opts.ProfileName = LiveSources.Profile(platform, acc);
                    await web.EnsureCoreWebView2Async(env, opts);
                    web.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
                    // pop-ups de login (ex.: "entrar com Google") abrem nesta mesma janela
                    web.CoreWebView2.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
                    {
                        e.Handled = true;
                        if (e.Uri.StartsWith("https://")) web.CoreWebView2.Navigate(e.Uri);
                    };
                    web.CoreWebView2.Navigate(platform == "kick" ? "https://kick.com/" : "https://www.twitch.tv/login");
                }
                catch (Exception ex) { MessageBox.Show(this, "Não foi possível abrir:\n" + ex.Message, Text); Close(); }
            };
        }
    }

    class LivePane : Panel
    {
        public readonly int Acc, Slot;
        public int Key { get { return Acc * Config.MaxLives + Slot; } }
        readonly MainForm owner;
        readonly Panel view;
        readonly ComboBox platBox, chanBox;
        readonly Button favBtn, audioBtn;
        readonly Label infoLbl, msgLbl;
        WebHost web;
        bool loading;
        string loadedKey; // o que está aberto agora, para não recarregar à toa

        static readonly Color HeaderBg = Color.FromArgb(32, 34, 40);
        static readonly Color Fg = Color.FromArgb(220, 220, 225);

        public bool Loaded { get { return web != null; } }
        string Saved { get { return owner.Cfg.LiveCh[Acc][Slot]; } }
        public string Platform { get { var s = LiveSources.Parse(Saved, "twitch"); return s == null ? "" : s.P; } }

        public LivePane(MainForm owner, int acc, int slot)
        {
            this.owner = owner;
            Acc = acc; Slot = slot;
            Padding = new Padding(1);
            BackColor = Color.FromArgb(50, 52, 60);
            Visible = false;
            var header = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 28, BackColor = HeaderBg, WrapContents = false, Padding = new Padding(2, 2, 2, 0) };
            var src = LiveSources.Parse(Saved, "twitch");
            platBox = new ComboBox
            {
                Width = 66, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 47, 55), ForeColor = Fg, Margin = new Padding(2, 1, 2, 0)
            };
            platBox.Items.AddRange(new object[] { "Twitch", "Kick" });
            platBox.SelectedIndex = src != null && src.P == "kick" ? 1 : 0;
            owner.Tips.SetToolTip(platBox, "Plataforma desta live");
            header.Controls.Add(platBox);
            chanBox = new ComboBox
            {
                Width = 140, DropDownStyle = ComboBoxStyle.DropDown, FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 47, 55), ForeColor = Fg, Margin = new Padding(0, 1, 4, 0),
                Text = src != null ? src.C : ""
            };
            owner.Tips.SetToolTip(chanBox, "Nome do canal (ou cole o link da live). Enter para abrir.\nA lista mostra os favoritos.");
            chanBox.DropDown += delegate { FillFavs(); };
            chanBox.KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Open(); } };
            chanBox.SelectionChangeCommitted += delegate
            {
                var it = chanBox.SelectedItem as ChanItem;
                string pick = it != null ? it.Channel : null;
                BeginInvoke((Action)delegate { if (pick != null) chanBox.Text = pick; Open(); });
            };
            header.Controls.Add(chanBox);
            header.Controls.Add(Btn("▶", "Abrir esta live", delegate { Open(); }));
            favBtn = Btn("☆", "Adicionar/remover dos favoritos", delegate { ToggleFav(); });
            header.Controls.Add(favBtn);
            audioBtn = Btn("", "Tocar o som desta live (as outras ficam mudas)", delegate { owner.SetLiveAudio(owner.Cfg.LiveAudio == Key ? -1 : Key); });
            header.Controls.Add(audioBtn);
            header.Controls.Add(Btn("⟳", "Recarregar esta live", delegate { if (web != null && web.CoreWebView2 != null) web.CoreWebView2.Reload(); else owner.UpdateLivesActive(); }));
            header.Controls.Add(Btn("⛶", "Focar esta live / voltar à grade (Ctrl+" + (slot + 1) + ")", delegate { owner.ToggleLiveFocus(Slot); }));
            infoLbl = new Label { AutoSize = true, ForeColor = Color.FromArgb(150, 150, 160), Margin = new Padding(6, 5, 0, 0) };
            header.Controls.Add(infoLbl);

            view = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            view.Resize += delegate { ApplyZoom(); };
            msgLbl = new Label
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.FromArgb(150, 150, 160),
                BackColor = Color.FromArgb(18, 19, 23), Font = new Font("Segoe UI", 10f)
            };
            view.Controls.Add(msgLbl);
            Controls.Add(view);
            Controls.Add(header);
            UpdateButtons();
            ShowIdle();
        }

        Button Btn(string text, string tip, EventHandler click)
        {
            var b = new Button
            {
                Text = text, Width = 26, Height = 22, FlatStyle = FlatStyle.Flat, ForeColor = Fg,
                BackColor = Color.FromArgb(45, 47, 55), Margin = new Padding(1, 1, 1, 0), Font = new Font("Segoe UI Symbol", 8.5f), TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            owner.Tips.SetToolTip(b, tip);
            return b;
        }

        void ShowMsg(string t) { msgLbl.Text = t; msgLbl.Visible = true; msgLbl.BringToFront(); }

        // A página "enxerga" uns 1280 px de largura mesmo num painel pequeno: assim a Twitch/Kick
        // mostram o layout de PC (vídeo + chat) em vez do de celular.
        void ApplyZoom()
        {
            if (web == null || web.CoreWebView2 == null || view.Width < 50 || !Visible) return;
            double z = Math.Max(0.35, Math.Min(1.0, view.Width / 1280.0));
            if (Math.Abs(web.ZoomFactor - z) > 0.005) web.ZoomFactor = z;
        }

        // mensagem quando a live não está aberta (explica o porquê)
        public void ShowIdle()
        {
            if (web != null) return;
            var src = LiveSources.Parse(Saved, "twitch");
            string why = owner.LiveBlockReason(Acc, src == null ? null : src.P);
            if (src == null) ShowMsg("Escolha Twitch ou Kick, digite o canal acima e tecle Enter.");
            else if (why != null) ShowMsg(src.Label + "\n\n" + why);
            else ShowMsg(src.Label + "\n\nLives desta conta desligadas. Use \"▶ Ligar lives\" acima.");
            infoLbl.Text = "";
        }

        // item do dropdown: mostra status/espectadores, mas o que vai para a caixa é só o canal
        class ChanItem
        {
            public string Channel, Display;
            public override string ToString() { return Display; }
        }

        // Dropdown: primeiro os oficiais ao vivo com pontos (os que contam para o bônus do jogo),
        // depois os ao vivo ainda sem pontos, depois os favoritos.
        void FillFavs()
        {
            chanBox.Items.Clear();
            string plat = platBox.SelectedIndex == 1 ? "kick" : "twitch";
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offs = owner.OfficialsFor(Acc, plat);
            foreach (bool withPoints in new[] { true, false })
                foreach (var o in offs)
                {
                    if (!o.Live || o.Points != withPoints || !seen.Add(o.Channel)) continue;
                    chanBox.Items.Add(new ChanItem
                    {
                        Channel = o.Channel,
                        Display = (withPoints ? "● " : "○ ") + o.Name + " · " + o.Viewers.ToString("N0") + (withPoints ? " · pontos" : " · ao vivo, sem pontos")
                    });
                }
            string p = plat + ":";
            foreach (var f in owner.Cfg.LiveFavs)
                if (f.StartsWith(p) && seen.Add(f.Substring(p.Length)))
                    chanBox.Items.Add(new ChanItem { Channel = f.Substring(p.Length), Display = "★ " + f.Substring(p.Length) });
            if (chanBox.Items.Count == 0)
                chanBox.Items.Add(new ChanItem { Channel = chanBox.Text, Display = offs.Count == 0 ? "(abra a conta no jogo para ver os oficiais)" : "(nenhum oficial ao vivo agora)" });
        }

        // depois que o canal foi trocado por fora (ex.: link clicado no jogo)
        public void SyncFromConfig()
        {
            var src = LiveSources.Parse(Saved, "twitch");
            platBox.SelectedIndex = src != null && src.P == "kick" ? 1 : 0;
            chanBox.Text = src != null ? src.C : "";
            UpdateButtons();
        }

        public void UpdateButtons()
        {
            string ch = Saved;
            bool fav = ch.Length > 0 && owner.Cfg.LiveFavs.Contains(ch);
            favBtn.Text = fav ? "★" : "☆";
            favBtn.ForeColor = fav ? Color.Gold : Fg;
            bool audio = owner.Cfg.LiveAudio == Key;
            audioBtn.Text = audio ? "🔊" : "🔇";
            audioBtn.BackColor = audio ? Color.FromArgb(40, 90, 60) : Color.FromArgb(45, 47, 55);
        }

        void ToggleFav()
        {
            string ch = Saved;
            if (ch.Length == 0) return;
            if (owner.Cfg.LiveFavs.Contains(ch)) owner.Cfg.LiveFavs.Remove(ch); else owner.Cfg.LiveFavs.Add(ch);
            owner.SaveSoon();
            UpdateButtons();
        }

        void Open()
        {
            string text = chanBox.Text.Trim();
            var sel = chanBox.SelectedItem as ChanItem; // escolhido pelo teclado: a caixa mostra o texto do item
            if (sel != null && text == sel.Display.Trim()) text = sel.Channel;
            if (text.Length == 0)
            {
                owner.Cfg.LiveCh[Acc][Slot] = "";
                owner.SaveSoon(); UpdateButtons(); owner.UpdateLivesActive();
                return;
            }
            var src = LiveSources.Parse(text, platBox.SelectedIndex == 1 ? "kick" : "twitch");
            if (src == null)
            {
                MessageBox.Show(owner, "Não reconheci \"" + text + "\".\nDigite só o nome do canal ou cole o link da Twitch/Kick.", "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            // até 3 lives da mesma plataforma por conta
            int same = 0;
            for (int s = 0; s < owner.Cfg.LiveSlots[Acc]; s++)
            {
                if (s == Slot) continue;
                var o = LiveSources.Parse(owner.Cfg.LiveCh[Acc][s], "twitch");
                if (o != null && o.P == src.P) same++;
            }
            if (same >= Config.MaxPerPlatform)
            {
                MessageBox.Show(owner, owner.Cfg.Names[Acc] + " já tem " + Config.MaxPerPlatform + " lives na " + LiveSources.Name(src.P) +
                    ".\nO máximo por conta é " + Config.MaxPerPlatform + " numa plataforma e o resto na outra.", "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            platBox.SelectedIndex = src.P == "kick" ? 1 : 0;
            chanBox.Text = src.C;
            owner.Cfg.LiveCh[Acc][Slot] = src.P + ":" + src.C;
            owner.SaveSoon();
            UpdateButtons();
            if (!owner.Cfg.LiveOn[Acc] && owner.LiveBlockReason(Acc, src.P) == null) owner.SetLivesOn(Acc, true);
            else owner.UpdateLivesActive();
        }

        public void ApplyAudio()
        {
            UpdateButtons();
            if (web != null && web.CoreWebView2 != null) web.CoreWebView2.IsMuted = owner.Cfg.LiveAudio != Key;
        }

        // Fecha o navegador desta live (libera RAM/CPU/rede).
        public void Unload()
        {
            loadedKey = null;
            if (web != null)
            {
                var w = web;
                web = null;
                view.Controls.Remove(w);
                try { w.Dispose(); } catch { }
            }
            ShowIdle();
        }

        public async Task LoadAsync()
        {
            var src = LiveSources.Parse(Saved, "twitch");
            if (src == null) { Unload(); return; }
            string key = Saved;
            if (loading || (web != null && loadedKey == key)) return;
            loading = true;
            try
            {
                // trocou de plataforma: o perfil (login) muda, então recria o navegador
                if (web != null && loadedKey != null && !loadedKey.StartsWith(src.P + ":")) Unload();
                infoLbl.Text = src.Label;
                if (web == null)
                {
                    var w = new WebHost(1) { Dock = DockStyle.Fill, AlwaysVisible = true };
                    view.Controls.Add(w);
                    var env = await owner.GetEnvAsync();
                    var opts = env.CreateCoreWebView2ControllerOptions();
                    opts.ProfileName = LiveSources.Profile(src.P, Acc); // login da Twitch/Kick desta conta
                    await w.EnsureCoreWebView2Async(env, opts);
                    var core = w.CoreWebView2;
                    core.Settings.IsStatusBarEnabled = false;
                    core.Settings.IsGeneralAutofillEnabled = false;
                    core.Settings.IsPasswordAutosaveEnabled = false;
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(LiveSources.PageJs);
                    // links para outros canais/sites abrem no navegador padrão
                    core.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
                    {
                        e.Handled = true;
                        if (e.Uri.StartsWith("https://") || e.Uri.StartsWith("http://"))
                            try { System.Diagnostics.Process.Start(e.Uri); } catch { }
                    };
                    core.ProcessFailed += delegate(object o, CoreWebView2ProcessFailedEventArgs e)
                    {
                        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                            BeginInvoke((Action)delegate { try { core.Reload(); } catch { } });
                    };
                    w.ZoomFactorChanged += delegate { ApplyZoom(); }; // o site/Ctrl+roda não mudam o zoom
                    core.NavigationCompleted += delegate { ApplyZoom(); };
                    web = w;
                    ApplyZoom();
                }
                web.CoreWebView2.IsMuted = owner.Cfg.LiveAudio != Key;
                web.CoreWebView2.Navigate(LiveSources.Url(src));
                loadedKey = key;
                msgLbl.Visible = false;
                web.BringToFront();
                owner.RefreshLiveStatus();
                Log("abrindo " + LiveSources.Url(src) + " no perfil " + LiveSources.Profile(src.P, Acc));
            }
            catch (Exception ex)
            {
                Log("erro ao abrir live: " + ex.Message);
                Unload();
                ShowMsg("Não foi possível abrir a live:\n" + ex.Message);
            }
            finally { loading = false; }
        }

        void Log(string msg)
        {
            string f = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
            if (string.IsNullOrEmpty(f)) return;
            try { File.AppendAllText(f, DateTime.Now.ToString("HH:mm:ss") + " conta" + (Acc + 1) + " live" + (Slot + 1) + ": " + msg + Environment.NewLine); } catch { }
        }
    }

    class MainForm : Form
    {
        public readonly Config Cfg = Config.Load();
        public readonly ToolTip Tips = new ToolTip();
        readonly Pane[] panes = new Pane[4];
        readonly LivePane[] lives = new LivePane[4 * Config.MaxLives];
        readonly Panel stage, liveStage, liveGrid;
        readonly Button[] liveAccBtns = new Button[4];
        Button twBtn, twOutBtn, kkBtn, kkOutBtn, liveOnBtn;
        Label twLbl, kkLbl, liveWarnLbl;
        Button liveAutoBtn;
        readonly StreamInfo[] streamInfo = new StreamInfo[4];
        readonly System.Windows.Forms.Timer streamTimer = new System.Windows.Forms.Timer { Interval = 30000 };

        public class Official { public string Channel, Name; public bool Live, Points; public int Viewers; }
        public class StreamInfo
        {
            public string TwLogin = "", KkLogin = "";
            public System.Collections.Generic.List<Official> Tw = new System.Collections.Generic.List<Official>(), Kk = new System.Collections.Generic.List<Official>();
            public DateTime At;
        }
        ComboBox liveSlotsBox;
        readonly Button tabAccounts, tabLives, reloadAllBtn, allViewBtn;
        readonly ContextMenuStrip settingsMenu;
        readonly Button gridBtn, updateBtn;
        readonly Label statusLbl;
        readonly System.Windows.Forms.Timer saveTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly System.Windows.Forms.Timer scrollTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer memTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Windows.Forms.Timer fpsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        CoreWebView2Environment env;
        bool envDead;
        Task<CoreWebView2Environment> envTask;
        DateTime lastTrim = DateTime.Now; // nada de limpeza enquanto as páginas ainda carregam
        bool trimNow;
        readonly Icon appIcon;
        bool exiting, inTray, startInTray, wasMaximized;
        Rectangle normalBounds;
        Native.ITaskbarList taskbar;

        public MainForm(bool startInTray)
        {
            this.startInTray = startInTray;
            Text = "PokeIdle Multi";
            Size = new Size(1280, 720);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(20, 21, 25);
            appIcon = MakePokeballIcon();
            Icon = appIcon;
            RestoreWindowBounds();

            // Barra de cima compacta: só as ações do dia a dia; o resto fica em ⚙ Configurações.
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(28, 30, 36), WrapContents = true, Padding = new Padding(4, 4, 4, 4) };
            tabAccounts = TopBtn("🎮 Contas", delegate { ShowTab(0); });
            tabLives = TopBtn("📺 Lives", delegate { ShowTab(1); });
            Tips.SetToolTip(tabAccounts, "Suas contas do jogo (Ctrl+Tab alterna)");
            Tips.SetToolTip(tabLives, "Lives da Twitch e da Kick de cada conta (Ctrl+Tab alterna)");
            top.Controls.Add(tabAccounts);
            top.Controls.Add(tabLives);
            top.Controls.Add(new Label { Width = 1, Height = 22, BackColor = Color.FromArgb(70, 72, 80), Margin = new Padding(6, 1, 2, 0) });
            var settingsBtn = TopBtn("⚙ Configurações", null);
            settingsMenu = new ContextMenuStrip();
            settingsMenu.Opening += delegate { BuildSettingsMenu(settingsMenu.Items, false); };
            settingsBtn.Click += delegate { settingsMenu.Show(settingsBtn, new Point(0, settingsBtn.Height)); };
            top.Controls.Add(settingsBtn);
            reloadAllBtn = TopBtn("⟳ Recarregar todas", delegate { ReloadAll(); });
            top.Controls.Add(reloadAllBtn);
            muteAllBtn = TopBtn("Mutar todas", delegate { ToggleMuteAll(); });
            top.Controls.Add(muteAllBtn);
            gridBtn = TopBtn("▦ Grade", delegate { if (Cfg.Tab == 1) SetLiveFocus(-1); else SetFocus(-1); });
            Tips.SetToolTip(gridBtn, "Volta para a grade (Ctrl+0). Ctrl+1..4 foca uma conta, Ctrl+1..5 uma live.");
            top.Controls.Add(gridBtn);
            allViewBtn = TopBtn("👁 Todas", delegate
            {
                bool anyOn = false;
                for (int k = 0; k < Cfg.Count; k++) if (!Cfg.ViewOff[k]) anyOn = true;
                foreach (var p in Active) p.SetViewOff(anyOn);
            });
            Tips.SetToolTip(allViewBtn, "Liga/desliga a visualização de todas as contas (elas continuam rodando).");
            top.Controls.Add(allViewBtn);
            top.Controls.Add(TopBtn("⤓ Bandeja", delegate { HideToTray(); }));
            updateBtn = TopBtn("", delegate { var ig = InstallUpdateAsync(); });
            updateBtn.BackColor = Color.FromArgb(40, 110, 60);
            updateBtn.Visible = false;
            top.Controls.Add(updateBtn);
            statusLbl = new Label { AutoSize = true, ForeColor = Color.FromArgb(150, 150, 160), Margin = new Padding(12, 5, 0, 0) };
            top.Controls.Add(statusLbl);
            UpdateStatusText();

            stage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(50, 52, 60) };
            for (int i = 0; i < 4; i++)
            {
                panes[i] = new Pane(this, i);
                stage.Controls.Add(panes[i]);
            }
            stage.Resize += delegate { LayoutPanes(); };
            Controls.Add(stage);
            liveStage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(50, 52, 60), Visible = false };
            liveGrid = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(50, 52, 60) };
            for (int a = 0; a < 4; a++)
                for (int sl = 0; sl < Config.MaxLives; sl++)
                {
                    var lp = new LivePane(this, a, sl);
                    lives[lp.Key] = lp;
                    liveGrid.Controls.Add(lp);
                }
            liveGrid.Resize += delegate { LayoutLives(); };
            liveStage.Controls.Add(liveGrid);
            liveStage.Controls.Add(BuildLiveBar());
            Controls.Add(liveStage);
            Controls.Add(top);

            // Bandeja do sistema: o mesmo menu de configurações, montado na hora de abrir
            var menu = new ContextMenuStrip();
            menu.Opening += delegate { BuildSettingsMenu(menu.Items, true); };
            menu.Items.Add("-"); // precisa de algum item para o menu abrir
            tray = new NotifyIcon { Icon = appIcon, Text = TrayText(), Visible = true, ContextMenuStrip = menu };
            tray.BalloonTipClicked += delegate
            {
                if (balloonIsUpdate) { var ig = InstallUpdateAsync(); }
                else ShowFromTray();
            };
            tray.MouseClick += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleTray(); };

            saveTimer.Tick += delegate { saveTimer.Stop(); Cfg.Save(); };
            memTimer.Tick += delegate { MaybeTrimMemory(); };
            memTimer.Start();
            // contador de FPS: só com a janela aberta (na bandeja não lê nada, para não acordar as contas)
            fpsTimer.Tick += delegate
            {
                if (inTray || WindowState == FormWindowState.Minimized) return;
                foreach (var p in Active) if (p != null) p.PollFps();
            };
            fpsTimer.Start();
            scrollTimer.Tick += async delegate
            {
                foreach (var p in Active)
                {
                    if (p.IsShown) { await p.CaptureScrollAsync(); await p.CheckLoginAsync(); }
                    else await p.UpdateFreezeAsync(); // ex.: conta deslogou enquanto oculta
                }
            };
            FormClosing += OnClosing;
            Move += delegate { TrackBounds(); };
            Resize += delegate { TrackBounds(); };
            Shown += async delegate
            {
                if (this.startInTray) HideToTray();
                DumpMenuForTest();
                await InitWebViews();
            };
            ApplyTabUi();
            LayoutPanes();
        }

        static Icon MakePokeballIcon()
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var r = new Rectangle(1, 1, 29, 29);
                g.FillPie(new SolidBrush(Color.FromArgb(230, 50, 50)), r, 180, 180);
                g.FillPie(Brushes.White, r, 0, 180);
                g.FillRectangle(new SolidBrush(Color.FromArgb(30, 30, 30)), 1, 14, 30, 4);
                g.DrawEllipse(new Pen(Color.FromArgb(30, 30, 30), 2), r);
                g.FillEllipse(new SolidBrush(Color.FromArgb(30, 30, 30)), 10, 10, 12, 12);
                g.FillEllipse(Brushes.White, 13, 13, 6, 6);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        Button TopBtn(string text, EventHandler click)
        {
            var b = new Button { Text = text, AutoSize = true, Height = 24, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(55, 58, 68), Margin = new Padding(4, 0, 0, 0) };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            return b;
        }

        CoreWebView2EnvironmentOptions EnvOptions()
        {
            var envOpts = new CoreWebView2EnvironmentOptions();
            // Contas ocultas: timers limitados a 1x/s (como aba de fundo do Chrome), mas sem o
            // "intensive throttling" de 1x/min. Com "Pausar desenho das ocultas" desmarcado,
            // nada é limitado. Também desliga extras do Edge que só gastam RAM/CPU.
            envOpts.AdditionalBrowserArguments =
                (Cfg.PauseHidden ? "" : "--disable-background-timer-throttling ") +
                "--disable-backgrounding-occluded-windows " +
                "--autoplay-policy=no-user-gesture-required " + // lives começam a tocar sozinhas
                // NÃO desligar o isolamento por site (--disable-site-isolation-trials / site-per-process):
                // com o captcha da Cloudflare no mesmo processo da página, a verificação falha.
                // caches/texturas menores e V8 priorizando memória (testado: -14% RAM, mesma CPU)
                "--enable-low-end-device-mode --js-flags=--optimize-for-size " +
                "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,msSmartScreenProtection,msWebOOUI,msPdfOOUI,Translate,AutofillServerCommunication " +
                // cache do site no SSD (até 1 GB): imagens/scripts vêm do disco em vez de ficar na RAM
                "--disk-cache-size=1073741824 " +
                "--no-first-run --disable-sync --disable-component-update " +
                (Environment.GetEnvironmentVariable("POKEIDLEMULTI_EXTRA_ARGS") ?? "");
            string argsOverride = Environment.GetEnvironmentVariable("POKEIDLEMULTI_ARGS_OVERRIDE"); // só para testes
            if (argsOverride != null) envOpts.AdditionalBrowserArguments = argsOverride;
            envOpts.AreBrowserExtensionsEnabled = true;
            return envOpts;
        }

        // Um único ambiente = um único browser process para todas as contas. Se ele fechar
        // (todas as contas descarregadas) ou cair, o próximo pedido cria outro.
        public Task<CoreWebView2Environment> GetEnvAsync()
        {
            if (env != null && !envDead) return Task.FromResult(env);
            if (envTask == null) envTask = CreateEnvAsync();
            return envTask;
        }

        async Task<CoreWebView2Environment> CreateEnvAsync()
        {
            try
            {
                var e = await CoreWebView2Environment.CreateAsync(null, Config.DataDir, EnvOptions());
                e.BrowserProcessExited += delegate(object o, CoreWebView2BrowserProcessExitedEventArgs a)
                {
                    if (o != env) return;
                    envDead = true;
                    if (a.BrowserProcessExitKind == CoreWebView2BrowserProcessExitKind.Failed && !exiting)
                        BeginInvoke((Action)delegate { var ig = RecoverBrowserAsync(); });
                };
                env = e;
                envDead = false;
                return e;
            }
            finally { envTask = null; }
        }

        readonly System.Collections.Generic.List<DateTime> browserCrashes = new System.Collections.Generic.List<DateTime>();

        async Task RecoverBrowserAsync()
        {
            browserCrashes.RemoveAll(delegate(DateTime t) { return (DateTime.Now - t).TotalMinutes > 10; });
            if (browserCrashes.Count >= 3)
            {
                Notify("O navegador caiu de novo", "Ele já foi reaberto 3 vezes em 10 minutos. Use \"Recarregar todas\" ou reabra o app.", ToolTipIcon.Error);
                return;
            }
            browserCrashes.Add(DateTime.Now);
            Notify("O navegador interno caiu", "As contas estão sendo reabertas automaticamente.", ToolTipIcon.Warning);
            foreach (var p in Active) await p.RecoverBrowserAsync();
            LayoutPanes();
        }

        async Task InitWebViews()
        {
            try
            {
                HuntUpdater.Cleanup();
                await GetEnvAsync();
                foreach (var p in Active) await p.InitAsync();
                LayoutPanes();
                LayoutLives();
                UpdateLivesActive();
                if (Environment.GetEnvironmentVariable("POKEIDLEMULTI_NO_PROBE") == null) // só para testes
                    for (int a = 0; a < Cfg.Count; a++) await RefreshLinksAsync(a, null);
                streamTimer.Tick += async delegate { await RefreshStreamInfoAsync(); };
                streamTimer.Start();
                var ig0 = Task.Delay(8000).ContinueWith(delegate { BeginInvoke((Action)delegate { var ig1 = RefreshStreamInfoAsync(); }); });
                scrollTimer.Start();
                lastTrim = DateTime.Now.AddSeconds(-90); // 1ª limpeza ~30 s depois de carregar as contas
                // atualizações: extensão /hunt a cada 6 h e o app a cada 12 h (a 1ª ~20 s depois de abrir)
                huntUpdateTimer.Tick += async delegate { await CheckHuntUpdateAsync(false); };
                huntUpdateTimer.Start();
                appUpdateTimer.Tick += async delegate { await CheckAppUpdateAsync(false); };
                appUpdateTimer.Start();
                await Task.Delay(20000);
                await CheckHuntUpdateAsync(false);
                await CheckAppUpdateAsync(false);
            }
            catch (WebView2RuntimeNotFoundException)
            {
                MessageBox.Show(this, "O WebView2 Runtime não está instalado.\nBaixe em: https://go.microsoft.com/fwlink/p/?LinkId=2124703", "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                ExitApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Erro ao iniciar o WebView2:\n" + ex.Message, "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ---------- avisos ----------
        bool balloonIsUpdate;
        DateTime lastBalloon = DateTime.MinValue;

        public void Notify(string title, string text, ToolTipIcon icon)
        {
            balloonIsUpdate = false;
            lastBalloon = DateTime.Now;
            string log = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG"); // só para testes
            if (!string.IsNullOrEmpty(log)) try { File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss") + " AVISO: " + title + " | " + text + Environment.NewLine); } catch { }
            tray.ShowBalloonTip(6000, title, text, icon);
        }

        // Várias contas deslogando juntas viram um aviso só (a bandeja mostra um balão por vez).
        readonly System.Collections.Generic.List<string> loggedOut = new System.Collections.Generic.List<string>();
        System.Windows.Forms.Timer logoutTimer;

        public void NotifyLoggedOut(string name)
        {
            if (!loggedOut.Contains(name)) loggedOut.Add(name);
            if (logoutTimer == null)
            {
                logoutTimer = new System.Windows.Forms.Timer { Interval = 3000 };
                logoutTimer.Tick += delegate
                {
                    logoutTimer.Stop();
                    if (loggedOut.Count == 1)
                        Notify(loggedOut[0] + " saiu da conta", "Ela voltou para a tela de login. Abra o app para entrar de novo.", ToolTipIcon.Warning);
                    else if (loggedOut.Count > 1)
                        Notify(loggedOut.Count + " contas saíram", string.Join(", ", loggedOut.ToArray()) + " voltaram para a tela de login. Abra o app para entrar de novo.", ToolTipIcon.Warning);
                    loggedOut.Clear();
                };
            }
            logoutTimer.Stop();
            logoutTimer.Start();
        }

        // ---------- menu Configurações (botão ⚙ e bandeja) ----------
        // Montado a cada abertura, assim os dois menus sempre mostram o estado atual.
        void BuildSettingsMenu(ToolStripItemCollection items, bool forTray)
        {
            items.Clear();
            if (forTray)
            {
                var show = new ToolStripMenuItem(inTray ? "Mostrar janela" : "Ir para a bandeja", null, delegate { ToggleTray(); });
                show.Font = new Font(show.Font, FontStyle.Bold);
                items.Add(show);
                bool allMuted = true;
                for (int k = 0; k < Cfg.Count; k++) if (!Cfg.Muted[k]) allMuted = false;
                items.Add(allMuted ? "Desmutar todas" : "Mutar todas", null, delegate { ToggleMuteAll(); });
                items.Add("Recarregar todas", null, delegate { ReloadAll(); });
                items.Add(new ToolStripSeparator());
            }

            var count = new ToolStripMenuItem("Contas abertas");
            for (int n = 1; n <= 4; n++)
            {
                int v = n;
                count.DropDownItems.Add(new ToolStripMenuItem(n.ToString(), null, async delegate { await SetCountAsync(v); }) { Checked = Cfg.Count == n });
            }
            count.ToolTipText = "Quantas contas abrir (máximo 4 por usuário). As desativadas fecham, mas o login delas fica salvo.";
            items.Add(count);

            var fps = new ToolStripMenuItem("Limite de FPS");
            foreach (var f in new[] { 10, 15, 20, 30, 60, 240 })
            {
                int v = f;
                fps.DropDownItems.Add(new ToolStripMenuItem(f == 240 ? "Sem limite" : f + " fps", null, delegate { SetFps(v); }) { Checked = Cfg.Fps == f });
            }
            fps.ToolTipText = "Menos FPS = menos CPU/GPU. Não altera a velocidade do jogo.";
            items.Add(fps);

            var res = new ToolStripMenuItem("Resolução interna");
            foreach (var r in new[] { 100, 75, 50, 35 })
            {
                int v = r;
                res.DropDownItems.Add(new ToolStripMenuItem(r + "%" + (r == 100 ? " (nítida)" : ""), null, async delegate { await SetRenderScaleAsync(v); }) { Checked = Cfg.RenderScale == r });
            }
            res.ToolTipText = "Abaixo de 100% a página é desenhada em menos pixels e ampliada: menos GPU, imagem mais borrada. Recarrega as contas.";
            items.Add(res);
            items.Add(new ToolStripSeparator());

            AddCheck(items, "Pausar desenho das contas ocultas", Cfg.PauseHidden,
                "Na bandeja e atrás do modo foco as contas param de desenhar: quase zero GPU/CPU. O jogo continua rodando.",
                delegate(bool on) { Cfg.PauseHidden = on; LayoutPanes(); SaveSoon(); });
            AddCheck(items, "Menos animações", Cfg.ReduceMotion,
                "Liga o \"reduzir movimento\" do próprio site: corta partículas e brilhos decorativos.",
                delegate(bool on) { Cfg.ReduceMotion = on; foreach (var p in Active) p.ApplyMotion(); SaveSoon(); });
            AddCheck(items, "Congelar contas na bandeja (CPU ~0)", Cfg.FreezeInTray,
                "Na bandeja as páginas ficam totalmente pausadas. Use só se o jogo calcula o progresso no servidor.",
                delegate(bool on) { Cfg.FreezeInTray = on; SaveSoon(); foreach (var p in Active) { var ig = p.UpdateFreezeAsync(); } });
            AddCheck(items, "Iniciar com o Windows (na bandeja)", Autostart.IsEnabled(), null,
                delegate(bool on) { Autostart.Set(on); });
            items.Add(new ToolStripSeparator());

            items.Add("Página inicial: " + Cfg.Url + "...", null, delegate { EditHomeUrl(); });
            items.Add("Abrir a página inicial em todas", null, delegate { foreach (var p in Active) p.Navigate(Cfg.Url); });
            items.Add(new ToolStripSeparator());
            items.Add(pendingUpdate != null ? "Atualizar o app para " + pendingUpdate.Tag : "Verificar atualização do app", null,
                async delegate { if (pendingUpdate != null) await InstallUpdateAsync(); else await CheckAppUpdateAsync(true); });
            items.Add("Verificar atualização da extensão /hunt", null, async delegate { await CheckHuntUpdateAsync(true); });
            items.Add(new ToolStripMenuItem("PokeIdle Multi v" + Program.Version) { Enabled = false });
            if (forTray)
            {
                items.Add(new ToolStripSeparator());
                items.Add("Sair (fecha todas as contas)", null, delegate { ExitApp(); });
            }
        }

        // só para testes: grava no log o conteúdo dos dois menus (confere que montam sem erro)
        void DumpMenuForTest()
        {
            string log = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
            if (string.IsNullOrEmpty(log)) return;
            var sb = new StringBuilder();
            foreach (bool t in new[] { false, true })
            {
                var m = new ContextMenuStrip();
                BuildSettingsMenu(m.Items, t);
                sb.AppendLine(t ? "MENU BANDEJA:" : "MENU CONFIGURAÇÕES:");
                foreach (ToolStripItem it in m.Items)
                {
                    var mi = it as ToolStripMenuItem;
                    if (mi == null) { sb.AppendLine("  ----"); continue; }
                    sb.Append("  " + (mi.Checked ? "[x] " : "") + mi.Text);
                    if (mi.DropDownItems.Count > 0)
                    {
                        sb.Append(" >");
                        foreach (ToolStripItem sub in mi.DropDownItems) sb.Append(" " + (((ToolStripMenuItem)sub).Checked ? "*" : "") + sub.Text);
                    }
                    sb.AppendLine();
                }
                m.Dispose();
            }
            try { File.AppendAllText(log, sb.ToString()); } catch { }
        }

        static void AddCheck(ToolStripItemCollection items, string text, bool value, string tip, Action<bool> changed)
        {
            var it = new ToolStripMenuItem(text) { Checked = value, CheckOnClick = true, ToolTipText = tip };
            it.CheckedChanged += delegate { changed(it.Checked); };
            items.Add(it);
        }

        void SetFps(int v)
        {
            Cfg.Fps = v;
            foreach (var p in Active) p.ApplyFps();
            SaveSoon();
            UpdateStatusText();
        }

        bool scaleBusy;
        async Task SetRenderScaleAsync(int v)
        {
            if (v == Cfg.RenderScale || scaleBusy) return;
            Cfg.RenderScale = v;
            SaveSoon();
            UpdateStatusText();
            scaleBusy = true;
            try { foreach (var p in Active) await p.RecreateAsync(); }
            finally { scaleBusy = false; }
        }

        void UpdateStatusText()
        {
            if (statusLbl == null) return;
            if (Cfg.Tab == 1)
            {
                int open = 0;
                foreach (var l in lives) if (l != null && l.Loaded) open++;
                statusLbl.Text = open + (open == 1 ? " live aberta" : " lives abertas") + " · som: " +
                    (Cfg.LiveAudio >= 0 ? Cfg.Names[Cfg.LiveAudio / Config.MaxLives] + ", live " + (Cfg.LiveAudio % Config.MaxLives + 1) : "nenhuma");
                return;
            }
            statusLbl.Text = Cfg.Count + (Cfg.Count == 1 ? " conta" : " contas") + " · " +
                (Cfg.Fps >= 240 ? "FPS sem limite" : Cfg.Fps + " fps") + " · resolução " + Cfg.RenderScale + "%";
        }

        void EditHomeUrl()
        {
            using (var f = new Form { Text = "Página inicial", FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(420, 90), ShowInTaskbar = false })
            {
                var box = new TextBox { Text = Cfg.Url, Location = new Point(10, 14), Width = 400 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(250, 52), Width = 75 };
                var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, Location = new Point(335, 52), Width = 75 };
                f.Controls.AddRange(new Control[] { box, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string u = box.Text.Trim();
                if (u.Length == 0) u = Program.DefaultUrl;
                if (!u.Contains("://")) u = "https://" + u;
                Cfg.Url = u;
                Cfg.Save();
                if (MessageBox.Show(this, "Abrir " + u + " em todas as contas agora?", "Página inicial", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    foreach (var p in Active) p.Navigate(u);
            }
        }

        // ---------- atualização do app ----------
        readonly System.Windows.Forms.Timer appUpdateTimer = new System.Windows.Forms.Timer { Interval = 12 * 60 * 60 * 1000 };
        AppUpdater.Release pendingUpdate;
        bool appChecking, installing;

        async Task CheckAppUpdateAsync(bool manual)
        {
            if (appChecking || installing) return;
            appChecking = true;
            try
            {
                var r = await AppUpdater.CheckAsync();
                if (r != null)
                {
                    bool isNew = pendingUpdate == null || pendingUpdate.Tag != r.Tag;
                    pendingUpdate = r;
                    updateBtn.Text = "⬆ Atualizar para " + r.Tag;
                    Tips.SetToolTip(updateBtn, "Baixa a versão nova do GitHub e reinicia o app. As contas e os logins são mantidos.");
                    updateBtn.Visible = true;
                    if (isNew || manual)
                    {
                        Notify("Nova versão: " + r.Tag, "Clique aqui ou no botão \"Atualizar\" para instalar. O app reinicia e as contas são mantidas.", ToolTipIcon.Info);
                        balloonIsUpdate = true;
                    }
                }
                else if (manual)
                    Notify("PokeIdle Multi", "Você já está na versão mais recente (v" + Program.Version + ").", ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                if (manual) Notify("PokeIdle Multi", "Não foi possível verificar atualizações: " + ex.Message, ToolTipIcon.Warning);
            }
            finally { appChecking = false; }
        }

        async Task InstallUpdateAsync()
        {
            var r = pendingUpdate;
            if (r == null || installing) return;
            if (inTray) ShowFromTray();
            if (MessageBox.Show(this, "Instalar o PokeIdle Multi " + r.Tag + " agora?\n\nO app vai fechar e abrir de novo sozinho. As contas, os logins e as configurações são mantidos.",
                "Atualizar o app", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            installing = true;
            updateBtn.Enabled = false;
            updateBtn.Text = "Baixando " + r.Tag + "...";
            try
            {
                await AppUpdater.InstallAsync(r);
                foreach (var p in Active) await p.CaptureScrollAsync();
                Cfg.Save();
                AppUpdater.Restart();
                ExitApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Não foi possível atualizar:\n" + ex.Message + "\n\nNada foi alterado. Você pode baixar a versão nova em github.com/" + AppUpdater.Repo + "/releases.",
                    "Atualizar o app", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                updateBtn.Text = "⬆ Atualizar para " + r.Tag;
                updateBtn.Enabled = true;
            }
            finally { installing = false; }
        }

        public void GoHome(Pane p) { p.Navigate(Cfg.Url); }

        // contas ativas (as primeiras Cfg.Count)
        System.Collections.Generic.List<Pane> Active
        {
            get
            {
                var l = new System.Collections.Generic.List<Pane>();
                for (int i = 0; i < Cfg.Count; i++) l.Add(panes[i]);
                return l;
            }
        }

        string TrayText() { return "PokeIdle Multi - " + Cfg.Count + (Cfg.Count == 1 ? " conta rodando" : " contas rodando"); }

        async Task SetCountAsync(int n)
        {
            n = Math.Max(1, Math.Min(4, n));
            int old = Cfg.Count;
            if (n == old) return;
            if (n < old)
                for (int i = n; i < old; i++) await panes[i].CaptureScrollAsync();
            Cfg.Count = n;
            if (Cfg.Focus >= n) Cfg.Focus = -1;
            Cfg.Save();
            for (int i = n; i < old; i++) panes[i].CloseAccount();
            LayoutPanes();
            if (env != null)
                for (int i = old; i < n; i++) await panes[i].ReopenAsync();
            LayoutPanes();
            UpdateMuteAllBtn();
            tray.Text = TrayText();
            UpdateStatusText();
            trimNow = true;
        }

        // Recarrega todas; antes reinstala a extensão, para uma versão nova baixada entrar em vigor.
        async void ReloadAll()
        {
            foreach (var p in Active)
            {
                if (p.Web.CoreWebView2 == null) continue;
                p.ExtensionsChecked = false;
                await EnsureExtensionsAsync(p, p.Web.CoreWebView2.Profile);
                p.Web.CoreWebView2.Reload();
            }
        }

        void ToggleMuteAll()
        {
            bool any = false;
            for (int k = 0; k < Cfg.Count; k++) if (!Cfg.Muted[k]) any = true;
            foreach (var p in Active) p.SetMute(any);
            UpdateMuteAllBtn();
        }

        Button muteAllBtn;

        // "Desmutar todas" quando todas estão mudas; senão "Mutar todas"
        public void UpdateMuteAllBtn()
        {
            bool all = true;
            for (int k = 0; k < Cfg.Count; k++) if (!Cfg.Muted[k]) all = false;
            string t = all ? "Desmutar todas" : "Mutar todas";
            if (muteAllBtn != null) muteAllBtn.Text = t;
        }

        public void ToggleFocus(int i) { SetFocus(Cfg.Focus == i ? -1 : i); }

        void SetFocus(int i)
        {
            Cfg.Focus = i;
            LayoutPanes();
            SaveSoon();
        }

        // Grade (colunas x linhas escolhidas para as contas ficarem o maior possível em 16:9),
        // ou modo foco: a conta escolhida cobre a área toda e as outras ficam por baixo
        // (com "Pausar desenho das ocultas" elas param de desenhar, mas o jogo segue aberto).
        // Coloca n painéis na área W x H: colunas/linhas escolhidas para o 16:9 ficar o maior possível,
        // última linha incompleta centralizada. focus >= 0: esse ocupa tudo e fica por cima.
        static void Grid(Control[] items, int n, int W, int H, int focus)
        {
            int cols = 1; double best = -1;
            for (int c = 1; c <= n; c++)
            {
                int r = (n + c - 1) / c;
                double sc = Math.Min(W / (double)c / 16.0, (H / (double)r - 28) / 9.0); // 28 = cabeçalho
                if (sc > best + 0.01) { best = sc; cols = c; }
            }
            int rows = (n + cols - 1) / cols;
            for (int k = 0; k < items.Length; k++)
            {
                if (k >= n) { items[k].Visible = false; continue; }
                int c = k % cols, r = k / cols;
                int inRow = Math.Min(cols, n - r * cols);
                double cw = W / (double)cols, ch = H / (double)rows;
                double x0 = (cols - inRow) * cw / 2;
                int x = (int)Math.Round(x0 + c * cw), y = (int)Math.Round(r * ch);
                int x2 = (int)Math.Round(x0 + (c + 1) * cw), y2 = (int)Math.Round((r + 1) * ch);
                items[k].Bounds = new Rectangle(x, y, x2 - x, y2 - y);
                if (!items[k].Visible) items[k].Visible = true;
            }
            if (focus >= 0 && focus < n)
            {
                items[focus].Bounds = new Rectangle(0, 0, W, H);
                items[focus].BringToFront();
            }
        }

        void LayoutPanes()
        {
            int W = stage.ClientSize.Width, H = stage.ClientSize.Height;
            if (W > 0 && H > 0) Grid(panes, Cfg.Count, W, H, Cfg.Focus);
            UpdateHidden();
        }

        void LayoutLives()
        {
            if (liveGrid == null || lives[lives.Length - 1] == null) return;
            if (Cfg.LiveAcc >= Cfg.Count) Cfg.LiveAcc = 0;
            int a = Cfg.LiveAcc, n = Cfg.LiveSlots[a];
            for (int k = 0; k < lives.Length; k++) if (k / Config.MaxLives != a && lives[k].Visible) lives[k].Visible = false;
            var mine = new Control[Config.MaxLives];
            for (int s = 0; s < Config.MaxLives; s++) mine[s] = lives[a * Config.MaxLives + s];
            int W = liveGrid.ClientSize.Width, H = liveGrid.ClientSize.Height;
            if (W > 0 && H > 0) Grid(mine, n, W, H, Cfg.LiveFocus < n ? Cfg.LiveFocus : -1);
            UpdateLiveBar();
        }

        // ---------- abas ----------
        void ShowTab(int t)
        {
            if (Cfg.Tab == t) return;
            Cfg.Tab = t;
            SaveSoon();
            ApplyTabUi();
            LayoutPanes();
            LayoutLives();
        }

        void ApplyTabUi()
        {
            bool lv = Cfg.Tab == 1;
            stage.Visible = !lv;
            liveStage.Visible = lv;
            tabAccounts.BackColor = lv ? Color.FromArgb(55, 58, 68) : Color.FromArgb(70, 100, 170);
            tabLives.BackColor = lv ? Color.FromArgb(70, 100, 170) : Color.FromArgb(55, 58, 68);
            reloadAllBtn.Visible = muteAllBtn.Visible = allViewBtn.Visible = !lv;
            UpdateStatusText();
        }

        // ---------- lives por conta ----------
        // Barra da aba Lives: escolhe a conta, mostra a Twitch/Kick vinculada a ela e liga/desliga as lives.
        Control BuildLiveBar()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(36, 38, 46), WrapContents = true, Padding = new Padding(4, 4, 4, 4) };
            for (int a = 0; a < 4; a++)
            {
                int v = a;
                liveAccBtns[a] = TopBtn("", delegate { SelectLiveAcc(v); });
                Tips.SetToolTip(liveAccBtns[a], "Ver as lives desta conta (● = lives ligadas)");
                bar.Controls.Add(liveAccBtns[a]);
            }
            bar.Controls.Add(new Label { Width = 1, Height = 22, BackColor = Color.FromArgb(70, 72, 80), Margin = new Padding(8, 1, 4, 0) });
            twLbl = new Label { AutoSize = true, Margin = new Padding(4, 5, 0, 0) };
            bar.Controls.Add(twLbl);
            twBtn = TopBtn("", delegate { var ig = OpenLinkAsync(Cfg.LiveAcc, "twitch"); });
            bar.Controls.Add(twBtn);
            twOutBtn = TopBtn("Sair", delegate { var ig = SignOutAsync(Cfg.LiveAcc, "twitch"); });
            bar.Controls.Add(twOutBtn);
            kkLbl = new Label { AutoSize = true, Margin = new Padding(14, 5, 0, 0) };
            bar.Controls.Add(kkLbl);
            kkBtn = TopBtn("", delegate { var ig = OpenLinkAsync(Cfg.LiveAcc, "kick"); });
            bar.Controls.Add(kkBtn);
            kkOutBtn = TopBtn("Sair", delegate { var ig = SignOutAsync(Cfg.LiveAcc, "kick"); });
            bar.Controls.Add(kkOutBtn);
            bar.Controls.Add(new Label { Width = 1, Height = 22, BackColor = Color.FromArgb(70, 72, 80), Margin = new Padding(10, 1, 4, 0) });
            bar.Controls.Add(new Label { Text = "Lives:", AutoSize = true, ForeColor = Color.FromArgb(200, 200, 205), Margin = new Padding(4, 5, 0, 0) });
            liveSlotsBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 42, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 58, 68), ForeColor = Color.White, Margin = new Padding(2, 1, 0, 0) };
            for (int n = 0; n <= Config.MaxLives; n++) liveSlotsBox.Items.Add(n.ToString());
            liveSlotsBox.SelectionChangeCommitted += delegate { SetLiveSlots(Cfg.LiveAcc, liveSlotsBox.SelectedIndex); };
            Tips.SetToolTip(liveSlotsBox, "Quantas lives esta conta assiste (até " + Config.MaxLives + ", no máximo " + Config.MaxPerPlatform + " na mesma plataforma).");
            bar.Controls.Add(liveSlotsBox);
            liveOnBtn = TopBtn("", delegate { SetLivesOn(Cfg.LiveAcc, !Cfg.LiveOn[Cfg.LiveAcc]); });
            Tips.SetToolTip(liveOnBtn, "Ligadas, as lives desta conta continuam rodando em qualquer aba e na bandeja.");
            bar.Controls.Add(liveOnBtn);
            liveAutoBtn = TopBtn("", delegate { SetLiveAuto(Cfg.LiveAcc, !Cfg.LiveAuto[Cfg.LiveAcc]); });
            Tips.SetToolTip(liveAutoBtn, "Auto: o app mantém as lives desta conta nos streamers oficiais que estão ao vivo\ne com pontos ativos (a lista vem do próprio jogo). Quando uma live acaba, troca por outra.");
            bar.Controls.Add(liveAutoBtn);
            liveWarnLbl = new Label { AutoSize = true, Margin = new Padding(12, 5, 0, 0) };
            bar.Controls.Add(liveWarnLbl);
            return bar;
        }

        void UpdateLiveBar()
        {
            if (liveOnBtn == null) return;
            int a = Cfg.LiveAcc;
            for (int b = 0; b < 4; b++)
            {
                liveAccBtns[b].Visible = b < Cfg.Count;
                liveAccBtns[b].Text = Cfg.Names[b] + (Cfg.LiveOn[b] ? "  ●" : "");
                liveAccBtns[b].BackColor = b == a ? Color.FromArgb(70, 100, 170) : Color.FromArgb(55, 58, 68);
            }
            LinkUi(a, "twitch", twLbl, twBtn, twOutBtn);
            LinkUi(a, "kick", kkLbl, kkBtn, kkOutBtn);
            if (liveSlotsBox.SelectedIndex != Cfg.LiveSlots[a]) liveSlotsBox.SelectedIndex = Cfg.LiveSlots[a];
            bool on = Cfg.LiveOn[a];
            liveOnBtn.Text = on ? "■ Desligar lives" : "▶ Ligar lives";
            liveOnBtn.BackColor = on ? Color.FromArgb(40, 110, 60) : Color.FromArgb(55, 58, 68);
            liveAutoBtn.Text = Cfg.LiveAuto[a] ? "⚡ Auto ligado" : "⚡ Auto";
            liveAutoBtn.BackColor = Cfg.LiveAuto[a] ? Color.FromArgb(120, 90, 20) : Color.FromArgb(55, 58, 68);
            string warn = GameLinkWarning(a);
            foreach (var p in new[] { "twitch", "kick" })
            {
                string r = LiveBlockReason(a, p);
                if (r != null && (p == "twitch" ? Cfg.TwitchUser[a] : Cfg.KickUser[a]).Length > 0) warn = r.Replace("\n", " ");
            }
            liveWarnLbl.ForeColor = warn != null ? Color.FromArgb(255, 120, 110) : Color.FromArgb(140, 140, 150);
            liveWarnLbl.Text = warn ?? (Cfg.LiveSlots[a] == 0 ? "Esta conta está sem lives: escolha quantas em \"Lives\"." : OfficialSummary(a));
        }

        void LinkUi(int a, string p, Label lbl, Button btn, Button outBtn)
        {
            string u = p == "kick" ? Cfg.KickUser[a] : Cfg.TwitchUser[a];
            string n = LiveSources.Name(p);
            bool dup = u.Length > 0 && LiveBlockReason(a, p) != null;
            lbl.Text = n + ": " + (u.Length == 0 ? "não vinculada" : u == "?" ? "conectada" : "@" + u) + (dup ? "  ⚠" : u.Length > 0 ? "  ✓" : "");
            lbl.ForeColor = u.Length == 0 ? Color.FromArgb(150, 150, 160) : dup ? Color.FromArgb(255, 120, 110) : Color.FromArgb(120, 210, 140);
            btn.Text = u.Length == 0 ? "Entrar na " + n : "Trocar";
            outBtn.Visible = u.Length > 0;
            Tips.SetToolTip(btn, "Entrar na " + n + " que será usada só pela " + Cfg.Names[a] + ".");
        }

        // ---------- streamers oficiais (lista que o jogo mostra na janela de bônus Twitch/Kick) ----------
        public System.Collections.Generic.List<Official> OfficialsFor(int acc, string p)
        {
            var si = streamInfo[acc];
            var l = si == null ? new System.Collections.Generic.List<Official>() : new System.Collections.Generic.List<Official>(p == "kick" ? si.Kk : si.Tw);
            l.Sort(delegate(Official x, Official y) { return y.Viewers.CompareTo(x.Viewers); });
            return l;
        }

        string OfficialSummary(int a)
        {
            var si = streamInfo[a];
            if (si == null) return "Oficiais ao vivo: abra/logue esta conta no jogo para o app ver a lista.";
            int tw = 0, kk = 0;
            foreach (var o in si.Tw) if (o.Live && o.Points) tw++;
            foreach (var o in si.Kk) if (o.Live && o.Points) kk++;
            return "Oficiais ao vivo com pontos: Twitch " + tw + " · Kick " + kk + " (veja no ▾ de cada live)";
        }

        // A Twitch/Kick logada aqui tem que ser a mesma vinculada a esta conta dentro do jogo.
        string GameLinkWarning(int a)
        {
            var si = streamInfo[a];
            if (si == null) return null;
            foreach (var p in new[] { "twitch", "kick" })
            {
                string game = p == "kick" ? si.KkLogin : si.TwLogin, here = p == "kick" ? Cfg.KickUser[a] : Cfg.TwitchUser[a];
                if (game.Length > 0 && here.Length > 0 && here != "?" && !string.Equals(game, here, StringComparison.OrdinalIgnoreCase))
                    return "No jogo a " + Cfg.Names[a] + " está vinculada à " + LiveSources.Name(p) + " @" + game + ", mas aqui está logada a @" + here + ": as lives não contam. Use \"Trocar\".";
            }
            return null;
        }

        async Task RefreshStreamInfoAsync()
        {
            var js = new System.Web.Script.Serialization.JavaScriptSerializer();
            foreach (var p in Active)
            {
                string raw = await p.ReadStreamInfoAsync();
                if (raw == null) continue;
                try
                {
                    string json = js.Deserialize<string>(raw);
                    if (string.IsNullOrEmpty(json) || json == "null") continue;
                    var d = js.Deserialize<System.Collections.Generic.Dictionary<string, object>>(json);
                    var si = streamInfo[p.Index] ?? new StreamInfo();
                    ReadSide(d, "tw", ref si.TwLogin, si.Tw);
                    ReadSide(d, "kk", ref si.KkLogin, si.Kk);
                    si.At = DateTime.Now;
                    streamInfo[p.Index] = si;
                }
                catch { }
            }
            for (int a = 0; a < Cfg.Count; a++) RunAuto(a);
            UpdateLiveBar();
        }

        static void ReadSide(System.Collections.Generic.Dictionary<string, object> d, string key, ref string login, System.Collections.Generic.List<Official> list)
        {
            object o;
            if (!d.TryGetValue(key, out o)) return;
            var side = o as System.Collections.Generic.Dictionary<string, object>;
            list.Clear();
            login = "";
            if (side == null) return;
            object v;
            if (side.TryGetValue("login", out v) && v != null) login = v.ToString().ToLowerInvariant();
            if (!side.TryGetValue("of", out v)) return;
            var arr = v as System.Collections.ArrayList;
            if (arr == null) return;
            foreach (var it in arr)
            {
                var c = it as System.Collections.Generic.Dictionary<string, object>;
                if (c == null) continue;
                string ch = Convert.ToString(c["c"]).Trim().ToLowerInvariant();
                if (ch.Length == 0) continue;
                list.Add(new Official
                {
                    Channel = ch, Name = Convert.ToString(c["n"]).Length > 0 ? Convert.ToString(c["n"]) : ch,
                    Live = Convert.ToBoolean(c["v"]), Points = Convert.ToBoolean(c["a"]), Viewers = Convert.ToInt32(c["e"])
                });
            }
        }

        void SetLiveAuto(int a, bool on)
        {
            Cfg.LiveAuto[a] = on;
            SaveSoon();
            if (on)
            {
                if (streamInfo[a] == null)
                    MessageBox.Show(this, "O Auto usa a lista de streamers oficiais que o jogo mostra para a " + Cfg.Names[a] +
                        ".\nAssim que a conta estiver logada no jogo, as lives são preenchidas sozinhas (em até 30 s).", "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!Cfg.LiveOn[a] && (LiveBlockReason(a, "twitch") == null || LiveBlockReason(a, "kick") == null)) Cfg.LiveOn[a] = true;
                RunAuto(a);
            }
            UpdateLivesActive();
        }

        // Auto: mantém as lives da conta nos oficiais ao vivo com pontos. Lives que continuam valendo
        // ficam onde estão; as vazias ou que pararam de valer recebem o próximo canal com mais espectadores,
        // sem passar de 3 por plataforma e só nas plataformas vinculadas.
        void RunAuto(int a)
        {
            var si = streamInfo[a];
            if (!Cfg.LiveAuto[a] || si == null || (DateTime.Now - si.At).TotalMinutes > 5 || a >= Cfg.Count) return;
            int n = Cfg.LiveSlots[a];
            var ch = Cfg.LiveCh[a];
            var cands = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>();
            var good = new System.Collections.Generic.HashSet<string>();
            foreach (var p in new[] { "twitch", "kick" })
            {
                var l = new System.Collections.Generic.List<string>();
                if (LiveBlockReason(a, p) == null)
                    foreach (var o in OfficialsFor(a, p)) if (o.Live && o.Points) { l.Add(p + ":" + o.Channel); good.Add(p + ":" + o.Channel); }
                cands[p] = l;
            }
            var used = new System.Collections.Generic.HashSet<string>();
            int tw = 0, kk = 0;
            var free = new System.Collections.Generic.List<int>();
            for (int s = 0; s < n; s++)
            {
                var src = LiveSources.Parse(ch[s], "twitch");
                if (src != null && good.Contains(ch[s]) && used.Add(ch[s]))
                {
                    if (src.P == "kick") kk++; else tw++;
                }
                else free.Add(s);
            }
            bool changed = false;
            foreach (int s in free)
            {
                // a plataforma com menos lives primeiro (equilibra 3+2), respeitando o máximo de 3
                string pick = null;
                var order = tw <= kk ? new[] { "twitch", "kick" } : new[] { "kick", "twitch" };
                foreach (var p in order)
                {
                    if ((p == "kick" ? kk : tw) >= Config.MaxPerPlatform) continue;
                    foreach (var c in cands[p]) if (!used.Contains(c)) { pick = c; break; }
                    if (pick != null) break;
                }
                if (pick == null) continue; // ninguém disponível: deixa como está
                used.Add(pick);
                if (pick.StartsWith("kick:")) kk++; else tw++;
                if (ch[s] != pick) { ch[s] = pick; changed = true; lives[a * Config.MaxLives + s].SyncFromConfig(); }
            }
            if (changed)
            {
                SaveSoon();
                UpdateLivesActive();
                LogLine("auto conta" + (a + 1) + ": " + string.Join(", ", ch, 0, n));
            }
        }

        static void LogLine(string msg)
        {
            string f = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
            if (!string.IsNullOrEmpty(f)) try { File.AppendAllText(f, DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine); } catch { }
        }

        // Por que as lives de uma plataforma não podem abrir nesta conta (null = podem).
        public string LiveBlockReason(int acc, string p)
        {
            if (acc >= Cfg.Count) return "Esta conta está desativada (⚙ Configurações → Contas abertas).";
            if (p == null) return null;
            string u = p == "kick" ? Cfg.KickUser[acc] : Cfg.TwitchUser[acc];
            string n = LiveSources.Name(p);
            if (u.Length == 0) return "A " + n + " desta conta não está vinculada.\nClique em \"Entrar na " + n + "\" acima.";
            if (u != "?")
                for (int b = 0; b < Cfg.Count; b++)
                {
                    if (b == acc) continue;
                    string o = p == "kick" ? Cfg.KickUser[b] : Cfg.TwitchUser[b];
                    if (string.Equals(o, u, StringComparison.OrdinalIgnoreCase))
                        return "A " + n + " @" + u + " também está vinculada à " + Cfg.Names[b] + ".\nCada conta do jogo precisa de uma " + n + " própria.";
                }
            return null;
        }

        // Abre/fecha as lives: rodam enquanto a conta estiver com as lives ligadas, em qualquer aba
        // e na bandeja (só a conta escolhida na aba Lives aparece; as outras rodam escondidas).
        public void UpdateLivesActive()
        {
            if (lives[lives.Length - 1] == null) return;
            for (int a = 0; a < 4; a++)
            {
                int tw = 0, kk = 0;
                for (int s = 0; s < Config.MaxLives; s++)
                {
                    var lp = lives[a * Config.MaxLives + s];
                    var src = LiveSources.Parse(Cfg.LiveCh[a][s], "twitch");
                    bool want = env != null && a < Cfg.Count && Cfg.LiveOn[a] && s < Cfg.LiveSlots[a] && src != null && LiveBlockReason(a, src.P) == null;
                    if (want && (src.P == "kick" ? ++kk : ++tw) > Config.MaxPerPlatform) want = false;
                    if (want) { var ig = lp.LoadAsync(); }
                    else if (lp.Loaded) lp.Unload();
                    else lp.ShowIdle();
                }
            }
            UpdateStatusText();
            UpdateLiveBar();
        }

        void SelectLiveAcc(int a)
        {
            if (a >= Cfg.Count) return;
            Cfg.LiveAcc = a;
            Cfg.LiveFocus = -1;
            SaveSoon();
            LayoutLives();
        }

        void SetLiveSlots(int a, int n)
        {
            Cfg.LiveSlots[a] = Math.Max(0, Math.Min(Config.MaxLives, n));
            if (Cfg.LiveFocus >= Cfg.LiveSlots[a]) Cfg.LiveFocus = -1;
            SaveSoon();
            LayoutLives();
            UpdateLivesActive();
        }

        public void SetLivesOn(int a, bool on)
        {
            if (on && LiveBlockReason(a, "twitch") != null && LiveBlockReason(a, "kick") != null)
            {
                string r = LiveBlockReason(a, "twitch");
                if (Cfg.TwitchUser[a].Length == 0 && Cfg.KickUser[a].Length == 0)
                    r = "Vincule a Twitch e/ou a Kick da " + Cfg.Names[a] + " primeiro (botões \"Entrar na ...\" acima).\nCada conta do jogo usa as suas próprias contas da Twitch e da Kick.";
                MessageBox.Show(this, r, "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Cfg.LiveOn[a] = on;
            SaveSoon();
            UpdateLivesActive();
        }

        async Task OpenLinkAsync(int a, string p)
        {
            using (var f = new LinkForm(this, a, p)) f.ShowDialog(this);
            await RefreshLinksAsync(a, p);
            // as lives abertas desta plataforma recarregam com o login novo
            for (int s = 0; s < Config.MaxLives; s++)
            {
                var lp = lives[a * Config.MaxLives + s];
                if (lp.Loaded && lp.Platform == p) lp.Unload();
            }
            UpdateLivesActive();
            string r = LiveBlockReason(a, p);
            if (r != null && (p == "kick" ? Cfg.KickUser[a] : Cfg.TwitchUser[a]).Length > 0)
                MessageBox.Show(this, r, "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        async Task SignOutAsync(int a, string p)
        {
            string n = LiveSources.Name(p);
            if (MessageBox.Show(this, "Sair da " + n + " na " + Cfg.Names[a] + "?\nAs lives da " + n + " desta conta param até você entrar de novo.",
                "PokeIdle Multi", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            for (int s = 0; s < Config.MaxLives; s++)
            {
                var lp = lives[a * Config.MaxLives + s];
                if (lp.Loaded && lp.Platform == p) lp.Unload();
            }
            CoreWebView2Controller c = null;
            try
            {
                c = await NewProbeAsync(a, p);
                await c.CoreWebView2.Profile.ClearBrowsingDataAsync(); // o perfil é só desta conta + plataforma
            }
            catch (Exception ex) { Notify("Não foi possível sair da " + n, ex.Message, ToolTipIcon.Error); }
            finally { if (c != null) c.Close(); }
            if (p == "kick") Cfg.KickUser[a] = ""; else Cfg.TwitchUser[a] = "";
            SaveSoon();
            UpdateLivesActive();
        }

        async Task<CoreWebView2Controller> NewProbeAsync(int a, string p)
        {
            var e = await GetEnvAsync();
            var opts = e.CreateCoreWebView2ControllerOptions();
            opts.ProfileName = LiveSources.Profile(p, a);
            var c = await e.CreateCoreWebView2ControllerAsync(Handle, opts);
            c.IsVisible = false;
            return c;
        }

        // Lê qual conta da Twitch/Kick está logada no perfil desta conta do jogo (sem abrir janela).
        public async Task RefreshLinksAsync(int a, string only)
        {
            foreach (var p in new[] { "twitch", "kick" })
            {
                if (only != null && only != p) continue;
                string u = await ProbeUserAsync(a, p);
                if (u == null) continue; // erro: mantém o que estava
                if (p == "kick") Cfg.KickUser[a] = u; else Cfg.TwitchUser[a] = u;
            }
            SaveSoon();
            UpdateLivesActive();
        }

        async Task<string> ProbeUserAsync(int a, string p)
        {
            CoreWebView2Controller c = null;
            try
            {
                c = await NewProbeAsync(a, p);
                var cm = c.CoreWebView2.CookieManager;
                if (p == "twitch")
                {
                    string login = "", auth = "";
                    foreach (var k in await cm.GetCookiesAsync("https://www.twitch.tv"))
                    {
                        if (k.Name == "login") login = Uri.UnescapeDataString(k.Value);
                        else if (k.Name == "auth-token") auth = k.Value;
                    }
                    return auth.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(login, "^[A-Za-z0-9_]{1,40}$") ? login.ToLowerInvariant() : (auth.Length > 0 ? "?" : "");
                }
                string token = "";
                foreach (var k in await cm.GetCookiesAsync("https://kick.com"))
                    if (k.Name == "session_token") token = k.Value;
                if (token.Length == 0) return "";
                // nome do usuário: pergunta à própria Kick, de dentro do site, com o login deste perfil
                var done = new TaskCompletionSource<bool>();
                c.CoreWebView2.NavigationCompleted += delegate { done.TrySetResult(true); };
                c.CoreWebView2.Navigate("https://kick.com/robots.txt");
                await Task.WhenAny(done.Task, Task.Delay(15000));
                var js = new System.Web.Script.Serialization.JavaScriptSerializer();
                string expr = "(async()=>{try{var r=await fetch('/api/v1/user',{headers:{Accept:'application/json',Authorization:'Bearer '+decodeURIComponent(" +
                    js.Serialize(token) + ")},credentials:'include'});if(!r.ok)return '';var j=await r.json();return (j&&(j.username||(j.user&&j.user.username)))||'';}catch(e){return '';}})()";
                string res = await c.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                    js.Serialize(new System.Collections.Generic.Dictionary<string, object> { { "expression", expr }, { "awaitPromise", true }, { "returnByValue", true } }));
                var m = System.Text.RegularExpressions.Regex.Match(res ?? "", "\"value\":\"([A-Za-z0-9_.-]{1,40})\"");
                return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "?";
            }
            catch (Exception ex)
            {
                string f = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
                if (!string.IsNullOrEmpty(f)) try { File.AppendAllText(f, "probe " + p + (a + 1) + ": " + ex.Message + Environment.NewLine); } catch { }
                return null;
            }
            finally { if (c != null) c.Close(); }
        }

        public void RefreshLiveStatus() { UpdateStatusText(); }

        // Link da Twitch/Kick clicado na página de uma conta: coloca o canal numa live dessa conta
        // e mostra a aba Lives dela. Links que não são de canal (clipes, categorias...) vão para o navegador.
        public void OpenLiveFromGame(int acc, string url)
        {
            var src = LiveSources.ParseChannelLink(url);
            if (src == null)
            {
                try { System.Diagnostics.Process.Start(url); } catch { }
                return;
            }
            string key = src.P + ":" + src.C;
            var ch = Cfg.LiveCh[acc];
            int slot = Array.IndexOf(ch, key);
            if (slot < 0)
            {
                int n = Cfg.LiveSlots[acc], same = 0, lastSame = -1, free = -1;
                for (int s = 0; s < n; s++)
                {
                    var o = LiveSources.Parse(ch[s], "twitch");
                    if (o == null) { if (free < 0) free = s; continue; }
                    if (o.P == src.P) { same++; lastSame = s; }
                }
                if (same >= Config.MaxPerPlatform) slot = lastSame;        // já tem 3 desta plataforma: troca a última
                else if (free >= 0) slot = free;                            // live vazia
                else if (n < Config.MaxLives) slot = n;                     // abre mais uma
                else slot = lastSame >= 0 ? lastSame : Config.MaxLives - 1; // cheio: troca uma
                ch[slot] = key;
            }
            if (slot >= Cfg.LiveSlots[acc]) Cfg.LiveSlots[acc] = slot + 1;
            lives[acc * Config.MaxLives + slot].SyncFromConfig();
            Cfg.LiveAcc = acc;
            Cfg.LiveFocus = -1;
            SaveSoon();
            if (inTray) ShowFromTray();
            if (Cfg.Tab != 1) ShowTab(1); else LayoutLives();
            if (!Cfg.LiveOn[acc] && LiveBlockReason(acc, src.P) == null) SetLivesOn(acc, true);
            else UpdateLivesActive();
            LayoutLives();
            string f = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG");
            if (!string.IsNullOrEmpty(f)) try { File.AppendAllText(f, "link do jogo (conta" + (acc + 1) + "): " + url + " -> live" + (slot + 1) + " " + key + Environment.NewLine); } catch { }
        }

        public void SetLiveAudio(int i)
        {
            Cfg.LiveAudio = i;
            SaveSoon();
            foreach (var l in lives) l.ApplyAudio();
            UpdateStatusText();
        }

        public void ToggleLiveFocus(int i) { SetLiveFocus(Cfg.LiveFocus == i ? -1 : i); }

        void SetLiveFocus(int i)
        {
            Cfg.LiveFocus = i;
            SaveSoon();
            LayoutLives();
        }

        void UpdateHidden()
        {
            int f = Cfg.Focus;
            for (int k = 0; k < Cfg.Count; k++) panes[k].SetHiddenState(inTray || Cfg.Tab == 1 || (f >= 0 && f != k));
            UpdateLivesActive();
        }

        public bool HandleHotkey(Keys keyData)
        {
            if (keyData >= (Keys.Control | Keys.D1) && keyData <= (Keys.Control | Keys.D5))
            {
                int i = (int)(keyData & Keys.KeyCode) - (int)Keys.D1;
                if (Cfg.Tab == 1) { if (i < Cfg.LiveSlots[Cfg.LiveAcc]) ToggleLiveFocus(i); }
                else if (i < Cfg.Count) ToggleFocus(i);
                return true;
            }
            if (keyData == (Keys.Control | Keys.D0)) { if (Cfg.Tab == 1) SetLiveFocus(-1); else SetFocus(-1); return true; }
            if (keyData == (Keys.Control | Keys.Tab)) { ShowTab(Cfg.Tab == 1 ? 0 : 1); return true; }
            if (keyData == (Keys.Control | Keys.M)) { ToggleMuteAll(); return true; }
            return false;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (HandleHotkey(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        public void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }

        public bool TrayFreezeActive { get { return inTray && Cfg.FreezeInTray; } }

        // ---------- extensão /hunt ----------
        public const string HuntName = HuntUpdater.ExtName;
        static string HuntDir { get { return HuntUpdater.CurrentDir() ?? ""; } }

        readonly System.Windows.Forms.Timer huntUpdateTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
        bool huntChecking;

        // manual = clicado no menu: avisa também quando não há novidade
        async Task CheckHuntUpdateAsync(bool manual)
        {
            if (huntChecking || !Cfg.HuntExt) return;
            huntChecking = true;
            try
            {
                string v = await HuntUpdater.CheckAndInstallAsync();
                if (v != null)
                    Notify("Extensão /hunt atualizada", "Versão " + v + " instalada. Ela passa a valer quando as contas recarregarem (\"Recarregar todas\" ou ao reabrir o app).", ToolTipIcon.Info);
                else if (manual)
                    Notify("Extensão /hunt", "Você já está na versão mais recente (" + HuntUpdater.ReadVersion(HuntDir) + ").", ToolTipIcon.Info);
            }
            catch (InvalidOperationException ex)
            {
                Notify("Extensão /hunt: atualização não instalada", ex.Message + ".\nAtualize manualmente se confiar na nova versão.", ToolTipIcon.Warning);
            }
            catch (Exception ex)
            {
                if (manual) Notify("Extensão /hunt", "Não foi possível verificar atualizações: " + ex.Message, ToolTipIcon.Warning);
            }
            finally { huntChecking = false; }
        }

        // Reinstala a extensão da pasta do app no perfil da conta (1x por sessão, assim uma versão nova
        // copiada para a pasta entra sozinha), ou a remove se a opção estiver desligada.
        public async Task EnsureExtensionsAsync(Pane p, CoreWebView2Profile profile)
        {
            if (p.ExtensionsChecked) return;
            p.ExtensionsChecked = true;
            try
            {
                var list = await profile.GetBrowserExtensionsAsync();
                foreach (var ext in list)
                    if (ext.Name == HuntName) await ext.RemoveAsync();
                if (Cfg.HuntExt && HuntDir.Length > 0 && File.Exists(Path.Combine(HuntDir, "manifest.json")))
                    await profile.AddBrowserExtensionAsync(HuntDir);
            }
            catch (Exception ex)
            {
                if (!huntErrorShown)
                {
                    huntErrorShown = true;
                    MessageBox.Show(this, "Não foi possível carregar a extensão /hunt:\n" + ex.Message, "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }
        bool huntErrorShown;


        // "RAM mínima": empurra para o pagefile (SSD) a memória ociosa de todos os processos do app.
        void MaybeTrimMemory()
        {
            if (!Cfg.MinimalRam) return;
            double every = inTray ? 60 : 120;
            if (!trimNow && (DateTime.Now - lastTrim).TotalSeconds < every) return;
            trimNow = false;
            lastTrim = DateTime.Now;
            var ids = new System.Collections.Generic.List<int>();
            try
            {
                if (env != null)
                    foreach (var pi in env.GetProcessInfos()) ids.Add(pi.ProcessId);
            }
            catch { }
            GC.Collect();
            ids.Add(System.Diagnostics.Process.GetCurrentProcess().Id);
            Task.Run(delegate { foreach (int id in ids) { try { Native.TrimWorkingSet(id); } catch { } } });
        }

        // ---------- janela / bandeja ----------

        void RestoreWindowBounds()
        {
            var p = Cfg.Window.Split(',');
            int x, y, w, h;
            if (p.Length < 4 || !int.TryParse(p[0], out x) || !int.TryParse(p[1], out y) || !int.TryParse(p[2], out w) || !int.TryParse(p[3], out h)) return;
            var rect = new Rectangle(x, y, Math.Max(400, w), Math.Max(300, h));
            foreach (var s in Screen.AllScreens)
            {
                if (s.WorkingArea.IntersectsWith(rect))
                {
                    StartPosition = FormStartPosition.Manual;
                    Bounds = rect;
                    normalBounds = rect;
                    if (p.Length > 4 && p[4] == "1") WindowState = FormWindowState.Maximized;
                    return;
                }
            }
        }

        void TrackBounds()
        {
            if (inTray || !IsHandleCreated || WindowState == FormWindowState.Minimized) return;
            if (WindowState == FormWindowState.Normal) normalBounds = Bounds;
            var b = normalBounds.IsEmpty ? Bounds : normalBounds;
            Cfg.Window = b.X + "," + b.Y + "," + b.Width + "," + b.Height + "," + (WindowState == FormWindowState.Maximized ? "1" : "0");
            SaveSoon();
        }

        Native.ITaskbarList Taskbar
        {
            get
            {
                if (taskbar == null)
                {
                    try { taskbar = (Native.ITaskbarList)new Native.TaskbarList(); taskbar.HrInit(); } catch { taskbar = null; }
                }
                return taskbar;
            }
        }

        // A janela é movida para fora da tela e tirada da barra de tarefas e do Alt+Tab.
        // Com "Pausar desenho das ocultas" as contas param de desenhar (economia de CPU/GPU);
        // sem ela, continuam desenhando como se estivessem na tela.
        void HideToTray()
        {
            if (inTray) return;
            wasMaximized = WindowState == FormWindowState.Maximized;
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            if (!wasMaximized) normalBounds = Bounds;
            inTray = true;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);
            if (Taskbar != null) try { Taskbar.DeleteTab(Handle); } catch { }
            Location = new Point(-32000, -32000);
            UpdateHidden();
            lastTrim = DateTime.Now.AddSeconds(-50); // primeira limpeza ~10 s depois de ir para a bandeja
            if (!Cfg.TrayTipShown)
            {
                Cfg.TrayTipShown = true;
                SaveSoon();
                tray.ShowBalloonTip(4000, "PokeIdle Multi", "As contas continuam rodando aqui na bandeja. Clique no ícone para abrir; botão direito > Sair para fechar.", ToolTipIcon.Info);
            }
        }

        void ShowFromTray()
        {
            if (inTray)
            {
                inTray = false;
                int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
                Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, (ex & ~Native.WS_EX_TOOLWINDOW) | Native.WS_EX_APPWINDOW);
                if (!normalBounds.IsEmpty) Bounds = normalBounds;
                else CenterToScreen();
                if (Taskbar != null) try { Taskbar.AddTab(Handle); } catch { }
                if (wasMaximized) WindowState = FormWindowState.Maximized;
                UpdateHidden();
            }
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Native.SetForegroundWindow(Handle);
        }

        void ToggleTray()
        {
            if (inTray) ShowFromTray(); else HideToTray();
        }

        void ExitApp()
        {
            exiting = true;
            Close();
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            // Fechar no X manda para a bandeja; só "Sair" (ou desligar o Windows) fecha de verdade.
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            scrollTimer.Stop();
            Cfg.Save();
            tray.Visible = false;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Program.ShowMsg) { ShowFromTray(); return; }
            // Minimizar também vai para a bandeja (minimizado o Chromium pode parar de desenhar).
            if (m.Msg == 0x0112 && ((int)m.WParam & 0xFFF0) == 0xF020) { HideToTray(); return; }
            base.WndProc(ref m);
        }
    }
}
