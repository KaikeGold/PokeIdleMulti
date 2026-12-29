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
        public const string Version = "1.5.1";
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

        [StructLayout(LayoutKind.Sequential)]
        struct MemCounters // PROCESS_MEMORY_COUNTERS_EX2
        {
            public uint cb, PageFaultCount;
            public UIntPtr PeakWorkingSet, WorkingSet, QuotaPeakPaged, QuotaPaged, QuotaPeakNonPaged, QuotaNonPaged,
                Pagefile, PeakPagefile, PrivateUsage, PrivateWorkingSet;
            public ulong SharedCommit;
        }
        [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr h, ref MemCounters c, uint cb);

        // RAM privada em uso (a do Gerenciador de Tarefas), em bytes. Em Windows antigo, sem esse dado, usa a RAM
        // total do processo, que conta também a parte compartilhada.
        public static long PrivateRam(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                var c = new MemCounters();
                uint full = (uint)Marshal.SizeOf(typeof(MemCounters)), old = (uint)Marshal.OffsetOf(typeof(MemCounters), "PrivateWorkingSet");
                c.cb = full;
                if (GetProcessMemoryInfo(h, ref c, full)) return (long)c.PrivateWorkingSet.ToUInt64();
                c.cb = old;
                return GetProcessMemoryInfo(h, ref c, old) ? (long)c.WorkingSet.ToUInt64() : 0;
            }
            finally { CloseHandle(h); }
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
        public bool Muted = true; // som de todas as contas; não é salvo: o app sempre abre mudo
        public bool[] ViewOff = { false, false, false, false }; // visualização desligada (página segue rodando)
        public int[] Zoom = { 100, 100, 100, 100 }; // zoom de cada conta em % (Ctrl+scroll)
        public const string DefaultOffText = "Breno Silva"; // texto da imagem que vem com o app
        public bool OffImage = true; // imagem de fundo nas contas com a visualização desligada
        public string OffText = ""; // texto sob a imagem de fundo das contas desligadas (fundo.jpg na pasta de dados)
        public string Pricer = ""; // posição do pop-up do precificador: x,y,largura,altura
        public int RenderScale = 100; // resolução interna das contas, em % (100, 75, 50)
        public bool Adaptive = true;  // a página ocupa o painel todo (ultrawide); desligado = 16:9 com barras pretas
        public int Focus = -1; // conta maximizada; -1 = nenhuma
        public int View = 0;   // modo de visualização: índice em ViewNames
        public int Main = 0;   // conta da aba aberta (Abas) ou a grande (Destaque)
        public const int Grade = 0, Abas = 1, Destaque = 2, Colunas = 3, Linhas = 4;
        public static readonly string[] ViewNames = { "Grade", "Abas", "Destaque", "Colunas", "Linhas" };
        public int Count = 4;  // quantas contas abrir (1-4; o jogo permite até 4 por usuário)
        public bool FreezeInTray = false; // congela todas as contas enquanto o app está na bandeja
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
                    else if (k == "view") int.TryParse(v, out c.View);
                    else if (k == "main") int.TryParse(v, out c.Main);
                    else if (k == "count") { int n; if (int.TryParse(v, out n)) c.Count = Math.Max(1, Math.Min(4, n)); }
                    else if (k == "reducemotion") c.ReduceMotion = v != "0";
                    else if (k == "freezetray") c.FreezeInTray = v == "1";
                    else if (k == "renderscale") { int rs; if (int.TryParse(v, out rs)) c.RenderScale = Math.Max(25, Math.Min(100, rs)); }
                    else if (k == "adaptive") c.Adaptive = v != "0";
                    else if (k == "fps") { int.TryParse(v, out c.Fps); if (c.Fps < 5 || c.Fps > 240) c.Fps = 30; }
                    else if (k == "traytip") c.TrayTipShown = v == "1";
                    else if (k == "window") c.Window = v;
                    else if (k == "pricer") c.Pricer = v;
                    else if (k == "offtext") c.OffText = v;
                    else if (k == "offimage") c.OffImage = v != "0";
                    else if (k.Length >= 5 && "0123".IndexOf(k[k.Length - 1]) >= 0)
                    {
                        int i = k[k.Length - 1] - '0';
                        string kind = k.Substring(0, k.Length - 1);
                        if (kind == "name") c.Names[i] = v;
                        else if (kind == "viewoff") c.ViewOff[i] = v == "1";
                        else if (kind == "page") c.Pages[i] = v;
                        else if (kind == "zoom") { int zp; if (int.TryParse(v, out zp)) c.Zoom[i] = Math.Max(Pane.ZoomMin, Math.Min(Pane.ZoomMax, zp)); }
                        else if (kind == "scroll") c.Scrolls[i] = v;
                    }
                }
                if (c.Focus < -1 || c.Focus >= c.Count) c.Focus = -1;
                if (c.View < 0 || c.View >= ViewNames.Length) c.View = Grade;
                if (c.Main < 0 || c.Main >= c.Count) c.Main = 0;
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
                sb.AppendLine("view=" + View);
                sb.AppendLine("main=" + Main);
                sb.AppendLine("count=" + Count);
                sb.AppendLine("fps=" + Fps);
                sb.AppendLine("reducemotion=" + (ReduceMotion ? "1" : "0"));
                sb.AppendLine("freezetray=" + (FreezeInTray ? "1" : "0"));
                sb.AppendLine("renderscale=" + RenderScale);
                sb.AppendLine("adaptive=" + (Adaptive ? "1" : "0"));
                sb.AppendLine("traytip=" + (TrayTipShown ? "1" : "0"));
                sb.AppendLine("window=" + Window);
                sb.AppendLine("pricer=" + Pricer);
                sb.AppendLine("offtext=" + OffText);
                sb.AppendLine("offimage=" + (OffImage ? "1" : "0"));
                for (int i = 0; i < 4; i++)
                {
                    sb.AppendLine("name" + i + "=" + Names[i]);
                    sb.AppendLine("viewoff" + i + "=" + (ViewOff[i] ? "1" : "0"));
                    sb.AppendLine("page" + i + "=" + Pages[i]);
                    sb.AppendLine("zoom" + i + "=" + Zoom[i]);
                    sb.AppendLine("scroll" + i + "=" + Scrolls[i]);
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

        readonly bool compose;

        // O WebView2 recusa (0x8007139F) uma página em janela própria enquanto as contas usam DirectComposition;
        // "compose" força a composição mesmo em escala 1, para o pop-up seguir o modo das contas.
        public WebHost(double scale, bool compose = false)
        {
            this.compose = compose || scale < 0.99;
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
        // mesma proporção da largura, para o layout não mudar
        public int RenderHeight { get { return RenderScale >= 1 || Width < 1 ? Height : Math.Max(1, (int)Math.Round(Height * (double)RenderWidth / Width)); } }

        public async Task EnsureCoreWebView2Async(CoreWebView2Environment env, CoreWebView2ControllerOptions opts)
        {
            if (ctl != null) return;
            if (!compose)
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
            ctl.IsVisible = Visible;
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
            var form = FindForm();
            var f = form as MainForm;
            // no pop-up só o INSERT é do app; o resto é da página
            if (f == null && form is ToolPopup && e.VirtualKey == (uint)Keys.Insert && ModifierKeys == Keys.None) f = form.Owner as MainForm;
            if (f != null && f.HandleHotkey((Keys)e.VirtualKey | ModifierKeys)) e.Handled = true;
        }

        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); SyncBounds(); }
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (ctl != null) try { ctl.IsVisible = Visible; } catch { }
        }
        public void SetPageVisible(bool on) { if (ctl != null) try { ctl.IsVisible = on; } catch { } }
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

    // Botão baixo (18 px): o Button normal reserva margem interna e corta o ícone nessa altura.
    // Este usa a área toda para o texto.
    class SlimButton : Button
    {
        const TextFormatFlags Fmt = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        bool hot;
        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
        public override Size GetPreferredSize(Size proposed)
        {
            return new Size(Math.Max(28, TextRenderer.MeasureText(Text, Font, Size.Empty, Fmt).Width + 12), 18);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(hot && Enabled ? ControlPaint.Light(BackColor, 0.3f) : BackColor);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Enabled ? ForeColor : Color.FromArgb(95, 97, 105), Fmt);
        }
    }

    // Tela de uma conta com a visualização desligada. Com a imagem de fundo, cada conta mostra o seu pedaço de
    // uma única figura centralizada na janela: na grade, as contas formam um mosaico.
    class OffLabel : Label
    {
        readonly MainForm main;
        public OffLabel(MainForm main) { this.main = main; ResizeRedraw = true; DoubleBuffered = true; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var stage = main.Stage;
            var img = main.OffImage(stage.ClientSize);
            if (img == null) { base.OnPaint(e); return; }
            var g = e.Graphics;
            var o = stage.PointToClient(PointToScreen(Point.Empty)); // onde este pedaço fica na janela
            int W = stage.ClientSize.Width, H = stage.ClientSize.Height;
            string text = main.OffCaption;
            float px = Math.Max(12f, img.Height * 0.09f);
            int th = text.Length > 0 ? (int)(px * 1.5f) : 0, y = (H - img.Height - th) / 2 - o.Y;
            g.DrawImage(img, new Rectangle((W - img.Width) / 2 - o.X, y, img.Width, img.Height));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            using (var f = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                if (th > 0)
                    using (var font = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var b = new SolidBrush(Color.FromArgb(100, 255, 255, 255)))
                        g.DrawString(text, font, b, new RectangleF(-o.X, y + img.Height, W, th), f);
                // o aviso vai para a borda de fora, longe da figura
                bool low = o.Y + Height / 2 > H / 2 + 20;
                using (var b = new SolidBrush(ForeColor))
                    g.DrawString(Text.Split('\n')[0].Trim() + " · clique para ligar", Font, b, new RectangleF(0, low ? Height - 30 : 6, Width, 24), f);
            }
        }
    }

    // Janela pop-up com um site de apoio (o precificador). Fica sempre por cima do app, some junto com ele na
    // bandeja e, ao ser fechada, encerra a página. Usa um perfil próprio, separado das contas.
    class ToolPopup : Form
    {
        readonly MainForm main;
        readonly string url;
        readonly WebHost web;

        public ToolPopup(MainForm main, string title, string url)
        {
            this.main = main;
            this.url = url;
            web = new WebHost(1, main.Cfg.RenderScale < 99);
            Text = title;
            Icon = main.Icon;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MinimumSize = new Size(360, 300);
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            Bounds = StartBounds();
            web.Dock = DockStyle.Fill;
            Controls.Add(web);
            Move += delegate { Track(); };
            Resize += delegate { Track(); };
            // esconder a janela não avisa os controles de dentro: sem isto a página seguiria desenhando na bandeja
            VisibleChanged += delegate { web.SetPageVisible(Visible); };
            Shown += async delegate { await InitAsync(); };
        }

        Rectangle StartBounds()
        {
            var p = main.Cfg.Pricer.Split(',');
            int x, y, w, h;
            if (p.Length == 4 && int.TryParse(p[0], out x) && int.TryParse(p[1], out y) && int.TryParse(p[2], out w) && int.TryParse(p[3], out h))
            {
                var r = new Rectangle(x, y, w, h);
                foreach (var s in Screen.AllScreens)
                    if (s.WorkingArea.IntersectsWith(new Rectangle(x + 40, y, Math.Max(1, w - 80), 30))) return r; // a barra de título está ao alcance
            }
            var a = Screen.FromControl(main).WorkingArea;
            int W = Math.Min(1100, a.Width - 40), H = Math.Min(800, a.Height - 40);
            return new Rectangle(a.X + (a.Width - W) / 2, a.Y + (a.Height - H) / 2, W, H);
        }

        void Track()
        {
            if (!Visible || WindowState != FormWindowState.Normal) return;
            main.Cfg.Pricer = Left + "," + Top + "," + Width + "," + Height;
            main.SaveSoon();
        }

        async Task InitAsync()
        {
            try
            {
                var env = await main.GetEnvAsync();
                if (IsDisposed) return;
                var opts = env.CreateCoreWebView2ControllerOptions();
                opts.ProfileName = "precificador";
                await web.EnsureCoreWebView2Async(env, opts);
                var core = web.CoreWebView2;
                if (core == null) return; // fechada enquanto abria
                core.Settings.IsStatusBarEnabled = false;
                core.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
                {
                    // links que abririam outra janela vão para o navegador padrão
                    e.Handled = true;
                    if (e.IsUserInitiated && (e.Uri.StartsWith("https://") || e.Uri.StartsWith("http://")))
                        try { System.Diagnostics.Process.Start(e.Uri); } catch { }
                };
                core.ProcessFailed += delegate(object o, CoreWebView2ProcessFailedEventArgs e)
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                        main.BeginInvoke((Action)Close);
                };
                core.Navigate(url);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                MessageBox.Show(this, "Não foi possível abrir a página:\n" + ex.Message, "PokeIdle Multi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
            }
        }
    }

    class Pane : Panel
    {
        // Resolução virtual que cada conta "enxerga", independente do tamanho do painel.
        // Na tela adaptativa é o mínimo: o lado que sobra no painel cresce além disso.
        public const int VirtualW = 1920, VirtualH = 1080;
        public const int HeaderH = 20;      // cabeçalho fino: cada pixel aqui sai da altura do jogo
        public const int HeaderNeedW = 350; // largura que os controles do cabeçalho ocupam

        public readonly int Index;
        public WebHost Web; // recriado quando a conta é descarregada (fecha o processo e libera a RAM)
        public bool ExtensionsChecked; // instalação da extensão já conferida nesta sessão
        CoreWebView2Environment env;
        readonly Panel view;
        readonly TextBox nameBox;
        readonly Button backBtn, fwdBtn, viewBtn;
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

        DateTime zoomTextUntil = DateTime.MinValue; // logo após o Ctrl+scroll o contador mostra o zoom
        public void SetFpsText(string t)
        {
            if (DateTime.Now < zoomTextUntil) return;
            if (fpsLabel.Text != t) fpsLabel.Text = t;
        }
        readonly OffLabel offLabel;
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
                Dock = DockStyle.Top, Height = HeaderH, BackColor = HeaderBg,
                WrapContents = false, Padding = new Padding(2, 0, 2, 0)
            };
            nameBox = new TextBox
            {
                Width = 100, Text = owner.Cfg.Names[index], BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(45, 47, 55), ForeColor = Fg, Margin = new Padding(2, 2, 6, 0)
            };
            nameBox.TextChanged += delegate { owner.Cfg.Names[Index] = nameBox.Text; owner.UpdateTabs(); owner.SaveSoon(); };
            header.Controls.Add(nameBox);

            backBtn = Btn("◀", "Voltar (Alt+←)", delegate { if (Web.CoreWebView2 != null && Web.CoreWebView2.CanGoBack) Web.CoreWebView2.GoBack(); });
            fwdBtn = Btn("▶", "Avançar (Alt+→)", delegate { if (Web.CoreWebView2 != null && Web.CoreWebView2.CanGoForward) Web.CoreWebView2.GoForward(); });
            header.Controls.Add(backBtn);
            header.Controls.Add(fwdBtn);
            header.Controls.Add(Btn("⟳", "Recarregar (F5)", delegate { if (Web.CoreWebView2 != null) Web.CoreWebView2.Reload(); }));
            header.Controls.Add(Btn("⌂", "Ir para a página inicial do jogo", delegate { owner.GoHome(this); }));
            viewBtn = Btn("", "Ligar / desligar a visualização desta conta.\nDesligada, ela não é desenhada (economiza CPU/GPU), mas o jogo continua aberto e rodando.", delegate { ToggleView(); });
            header.Controls.Add(viewBtn);
            header.Controls.Add(Btn("⛶", "Maximizar esta conta / voltar (Ctrl+" + (index + 1) + ").\nMaximizada, as outras param de ser desenhadas, mas o jogo delas continua.", delegate { owner.ToggleFocus(Index); }));
            fpsLabel = new Label
            {
                AutoSize = false, Width = 58, Height = 18, TextAlign = ContentAlignment.MiddleLeft, Text = "",
                ForeColor = Color.FromArgb(140, 200, 140), Font = new Font("Consolas", 9f), Margin = new Padding(6, 1, 0, 0)
            };
            owner.Tips.SetToolTip(fpsLabel, "Quadros por segundo que o jogo está desenhando nesta conta.\nCtrl+scroll sobre o jogo muda o zoom da conta.");
            header.Controls.Add(fpsLabel);
            header.MouseUp += PickOnShift;
            fpsLabel.MouseUp += PickOnShift;
            backBtn.Enabled = fwdBtn.Enabled = false;

            view = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
            Web = NewHost();
            view.Controls.Add(Web);
            offLabel = new OffLabel(owner)
            {
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Visible = false,
                ForeColor = Color.FromArgb(150, 150, 160), BackColor = Color.FromArgb(18, 19, 23),
                Font = new Font("Segoe UI", 10f), Cursor = Cursors.Hand,
                Text = "Visualização desligada\nO jogo continua rodando em segundo plano.\n\nClique para ligar"
            };
            offLabel.Click += delegate { if (ModifierKeys == Keys.Shift && TryPick()) return; ToggleView(); };
            view.Controls.Add(offLabel);
            view.Resize += delegate { FitView(); };
            Controls.Add(view);
            Controls.Add(header);
            UpdateViewBtn();
        }

        Button Btn(string text, string tip, EventHandler click)
        {
            var b = new SlimButton
            {
                Text = text, Width = 26, Height = 18, FlatStyle = FlatStyle.Flat,
                ForeColor = Fg, BackColor = Color.FromArgb(45, 47, 55), Margin = new Padding(1, 1, 1, 0),
                Font = new Font("Segoe UI Symbol", 8.5f), TabStop = false
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            owner.Tips.SetToolTip(b, tip);
            return b;
        }

        // Tela adaptativa: o WebView ocupa o painel todo e a página tem pelo menos 1920x1080 CSS px,
        // com o lado que sobra maior (num 21:9, ~2560x1080). Desligada: 16:9 fixo, 1920x1080 exatos,
        // centralizado com barras pretas.
        public void FitView()
        {
            int W = view.ClientSize.Width, H = view.ClientSize.Height;
            if (W < 16 || H < 9) return;
            double s = Math.Min((double)W / VirtualW, (double)H / VirtualH);
            int w = Math.Max(1, (int)Math.Round(VirtualW * s)), h = Math.Max(1, (int)Math.Round(VirtualH * s));
            Web.Bounds = owner.Cfg.Adaptive ? new Rectangle(0, 0, W, H) : new Rectangle((W - w) / 2, (H - h) / 2, w, h);
            ApplyScale();
        }

        // Zoom que faz a página caber (100%), antes do zoom escolhido com Ctrl+scroll.
        double BaseZoom()
        {
            return Math.Min((double)Web.Width / VirtualW, (double)Web.Height / VirtualH) / (DeviceDpi / 96.0);
        }

        public const int ZoomMin = 50, ZoomMax = 300;
        const double MinFactor = 0.25; // o WebView2 não aceita menos que isso

        // Ctrl+scroll: 10% por passo, guardado por conta.
        void StepZoom(int dir)
        {
            if (Web.CoreWebView2 == null || Web.Width < 16 || Web.Height < 9) return;
            int cur = owner.Cfg.Zoom[Index];
            // numa conta muito pequena o mínimo do WebView2 chega antes: parte do que está de fato na tela
            int floor = Math.Max(ZoomMin, (int)Math.Ceiling(100 * MinFactor / BaseZoom()));
            if (dir < 0 && cur <= floor) { ShowZoom(cur); return; }
            SetZoom(Math.Max(floor, Math.Min(ZoomMax, (dir > 0 ? Math.Max(cur, floor) / 10 : (cur + 9) / 10) * 10 + dir * 10)));
        }

        public void SetZoom(int pct)
        {
            owner.Cfg.Zoom[Index] = Math.Max(ZoomMin, Math.Min(ZoomMax, pct));
            ApplyScale();
            ShowZoom(owner.Cfg.Zoom[Index]);
            owner.SaveSoon();
        }

        void ShowZoom(int pct)
        {
            fpsLabel.Text = "🔍" + pct + "%";
            zoomTextUntil = DateTime.Now.AddSeconds(1.5);
        }

        // Ctrl+scroll chega à página, que é outro processo: o script avisa o app e o jogo não recebe o evento.
        const string ZoomJs =
            "(function(){if(window!==window.top)return;var last=0;" +
            "window.addEventListener('wheel',function(e){if(!e.ctrlKey)return;e.preventDefault();e.stopImmediatePropagation();" +
            "var n=performance.now();if(!e.deltaY||n-last<40)return;last=n;" +
            "window.chrome.webview.postMessage(e.deltaY<0?'pim-zoom+':'pim-zoom-');},{capture:true,passive:false});})();";

        void ApplyScale()
        {
            if (Web.CoreWebView2 == null || Web.Width < 16 || Web.Height < 9) return;
            double z = Math.Max(MinFactor, BaseZoom() * owner.Cfg.Zoom[Index] / 100.0); // a redução da resolução é feita pela RasterizationScale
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
            s.IsZoomControlEnabled = false;      // o Ctrl+scroll é tratado pelo app (ZoomJs), por cima da escala que faz a página caber
            s.IsPinchZoomEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = true;
            s.IsGeneralAutofillEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            ApplyMute();
            await core.AddScriptToExecuteOnDocumentCreatedAsync(FpsLimiterJs);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PickJs);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(ZoomJs);
            core.WebMessageReceived += delegate(object o, CoreWebView2WebMessageReceivedEventArgs e)
            {
                string m; try { m = e.TryGetWebMessageAsString(); } catch { return; }
                if (m == "pim-pick") BeginInvoke((Action)delegate { TryPick(); }); // fora do evento: o layout muda
                else if (m == "pim-zoom+") StepZoom(1);
                else if (m == "pim-zoom-") StepZoom(-1);
            };
            core.DOMContentLoaded += delegate { ApplyFps(); ApplyPick(); };
            ApplyMotion();
            core.NavigationStarting += delegate { ApplyMotion(); notLoginSince = DateTime.MaxValue; };

            // Popups (ex.: login) abrem dentro do mesmo painel em vez de criar outra janela.
            core.NewWindowRequested += delegate(object o, CoreWebView2NewWindowRequestedEventArgs e)
            {
                e.Handled = true;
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

        // Modo Destaque: Shift+clique em qualquer ponto de uma conta pequena a torna a grande.
        // O navegador é outro processo e o app não vê os cliques, então um script na página avisa.
        // Esse clique não chega ao jogo; nas outras situações o Shift+clique é do jogo, sem mudança.
        const string PickJs =
            "(function(){if(window!==window.top)return;var eat=false;" +
            "function h(e){var t=e.type;if(t=='pointerdown')eat=!!window.__pimPick&&e.shiftKey&&e.button===0;" +
            "if(!eat)return;e.preventDefault();e.stopImmediatePropagation();" +
            "if(t=='pointerup')window.chrome.webview.postMessage('pim-pick');if(t=='click')eat=false;}" +
            "['pointerdown','mousedown','pointerup','mouseup','click'].forEach(function(n){window.addEventListener(n,h,true);});})();";
        bool pick;

        public void SetPick(bool on) { if (pick == on) return; pick = on; ApplyPick(); }

        void ApplyPick()
        {
            if (Web.CoreWebView2 == null) return;
            try { var ignored = Web.CoreWebView2.ExecuteScriptAsync("window.__pimPick=" + (pick ? "true" : "false")); } catch { }
        }

        bool TryPick()
        {
            if (!pick) return false;
            owner.ToggleFocus(Index);
            return true;
        }

        void PickOnShift(object s, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && ModifierKeys == Keys.Shift) TryPick();
        }

        public void ApplyMute()
        {
            if (Web.CoreWebView2 == null) return;
            Web.CoreWebView2.IsMuted = owner.Cfg.Muted;
            Log("mudo = " + Web.CoreWebView2.IsMuted);
        }

        public void RefreshOff() { if (offLabel.Visible) offLabel.Invalidate(); }

        public void ToggleView() { SetViewOff(!owner.Cfg.ViewOff[Index]); }

        public void SetViewOff(bool off)
        {
            owner.Cfg.ViewOff[Index] = off;
            UpdateViewBtn();
            SetHiddenState(lastHidden);
            owner.ReleaseOffImage();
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
            bool pause = off || hidden;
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
            Web.Visible = !lastHidden;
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

    class MainForm : Form
    {
        public readonly Config Cfg = Config.Load();
        public readonly ToolTip Tips = new ToolTip();
        readonly Pane[] panes = new Pane[4];
        readonly Panel stage;
        public Control Stage { get { return stage; } }

        // Imagem do usuário (fundo.jpg/png na pasta de dados) ou, sem ela, a que vem com o app; já no tamanho e na opacidade de uso.
        // Fica na memória só enquanto alguma conta está com a visualização desligada.
        const float OffOpacity = 0.22f;
        Bitmap offImage;
        public string OffCaption = "";
        Size offFor;

        public Bitmap OffImage(Size area)
        {
            if (!Cfg.OffImage) return null;
            if (offFor == area) return offImage;
            offFor = area;
            if (offImage != null) { offImage.Dispose(); offImage = null; }
            try
            {
                string f = Path.Combine(Config.AppDir, "fundo.jpg");
                if (!File.Exists(f)) f = Path.Combine(Config.AppDir, "fundo.png");
                bool own = File.Exists(f);
                if (!own) f = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "fundo.jpg");
                OffCaption = Cfg.OffText.Length > 0 || own ? Cfg.OffText : Config.DefaultOffText;
                if (!File.Exists(f) || area.Width < 50 || area.Height < 50) return null;
                using (var src = Image.FromFile(f))
                {
                    double s = Math.Min(area.Height * 0.62 / src.Height, area.Width * 0.8 / src.Width);
                    int w = Math.Max(1, (int)(src.Width * s)), h = Math.Max(1, (int)(src.Height * s));
                    var b = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(b))
                    using (var at = new System.Drawing.Imaging.ImageAttributes())
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        at.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = OffOpacity });
                        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, at);
                    }
                    offImage = b;
                }
            }
            catch { }
            return offImage;
        }

        public void ReleaseOffImage()
        {
            for (int k = 0; k < Cfg.Count; k++) if (Cfg.ViewOff[k]) return;
            if (offImage != null) offImage.Dispose();
            offImage = null;
            offFor = Size.Empty;
        }
        readonly ContextMenuStrip settingsMenu;
        readonly Button viewModeBtn, updateBtn;
        readonly Button[] tabBtns = new Button[4];
        readonly ContextMenuStrip viewMenu = new ContextMenuStrip();
        static readonly string[] ViewTips = {
            "Todas as contas do mesmo tamanho",
            "Uma conta por vez, com abas para trocar. As outras não são desenhadas",
            "Uma conta grande e as outras pequenas ao lado. Shift+clique numa pequena a torna a grande",
            "Contas lado a lado, na altura toda da janela",
            "Contas uma embaixo da outra, na largura toda" };
        readonly Button settingsBtn;
        readonly FlowLayoutPanel top;
        readonly System.Windows.Forms.Timer saveTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly System.Windows.Forms.Timer scrollTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer memTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Windows.Forms.Timer fpsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        CoreWebView2Environment env;
        bool envDead;
        Task<CoreWebView2Environment> envTask;
        DateTime trimAt = DateTime.MaxValue; // hora da limpeza de memória marcada (MaxValue = nenhuma)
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

            // Ações gerais, só com ícones: ficam no canto direito do cabeçalho das contas, sem gastar altura
            // (ver LayoutNow). O resto fica em ⚙ Configurações.
            top = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(28, 30, 36), WrapContents = false, Padding = new Padding(2, 1, 2, 1) };
            settingsBtn = TopBtn("⚙", null);
            settingsMenu = new ContextMenuStrip();
            settingsMenu.Opening += delegate { BuildSettingsMenu(settingsMenu.Items, false); };
            settingsBtn.Click += delegate { settingsMenu.Show(settingsBtn, new Point(0, settingsBtn.Height)); };
            for (int i = 0; i < 4; i++)
            {
                int v = i;
                tabBtns[i] = TopBtn("", delegate { ShowAccount(v); });
                tabBtns[i].Visible = false;
                Tips.SetToolTip(tabBtns[i], "Abrir esta conta (Ctrl+" + (i + 1) + "; Ctrl+Tab passa para a próxima)");
                top.Controls.Add(tabBtns[i]);
            }
            var pricerBtn = TopBtn("$", delegate { TogglePricer(); });
            Tips.SetToolTip(pricerBtn, "Abrir / fechar o precificador de Pokémon numa janela por cima do app.");
            top.Controls.Add(pricerBtn);
            var allViewBtn = TopBtn("👁", delegate
            {
                bool anyOn = false;
                for (int k = 0; k < Cfg.Count; k++) if (!Cfg.ViewOff[k]) anyOn = true;
                foreach (var p in Active) p.SetViewOff(anyOn);
            });
            Tips.SetToolTip(allViewBtn, "Liga/desliga a visualização de todas as contas (elas continuam rodando).");
            top.Controls.Add(allViewBtn);
            viewModeBtn = TopBtn("▦", null);
            viewModeBtn.Click += delegate
            {
                viewMenu.Items.Clear();
                for (int i = 0; i < Config.ViewNames.Length; i++)
                {
                    int v = i;
                    viewMenu.Items.Add(new ToolStripMenuItem(Config.ViewNames[i], null, delegate { SetView(v); }) { Checked = Cfg.View == i, ToolTipText = ViewTips[i] });
                }
                viewMenu.Show(viewModeBtn, new Point(0, viewModeBtn.Height));
            };
            top.Controls.Add(viewModeBtn);
            muteAllBtn = TopBtn("🔇", delegate { ToggleMuteAll(); });
            top.Controls.Add(muteAllBtn);
            UpdateMuteAllBtn();
            updateBtn = TopBtn("", delegate { var ig = InstallUpdateAsync(); });
            updateBtn.BackColor = Color.FromArgb(40, 110, 60);
            updateBtn.Visible = false;
            top.Controls.Add(updateBtn);
            top.Controls.Add(settingsBtn); // sempre o último
            UpdateStatusText();

            stage = new Panel { BackColor = Color.FromArgb(50, 52, 60) };
            for (int i = 0; i < 4; i++)
            {
                panes[i] = new Pane(this, i);
                stage.Controls.Add(panes[i]);
            }
            ClientSizeChanged += delegate { LayoutPanes(); };
            top.SizeChanged += delegate { LayoutPanes(); }; // ex.: apareceu o botão de atualizar
            Controls.Add(stage);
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
            memTimer.Tick += delegate { MaybeTrimMemory(); MaybeTrimPricer(); };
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
            var b = new SlimButton { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(55, 58, 68), Margin = new Padding(1, 0, 1, 0), Font = new Font("Segoe UI Symbol", 8.5f), TabStop = false };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            return b;
        }

        CoreWebView2EnvironmentOptions EnvOptions()
        {
            var envOpts = new CoreWebView2EnvironmentOptions();
            // Contas ocultas: timers limitados a 1x/s (como aba de fundo do Chrome), mas sem o
            // "intensive throttling" de 1x/min.
            // Também desliga extras do Edge que só gastam RAM/CPU.
            envOpts.AdditionalBrowserArguments =
                "--disable-backgrounding-occluded-windows " +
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
                Notify("O navegador caiu de novo", "Ele já foi reaberto 3 vezes em 10 minutos. Use \"Recarregar todas\" no menu da bandeja ou reabra o app.", ToolTipIcon.Error);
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
                scrollTimer.Start();
                if (inTray) trimAt = DateTime.Now.AddSeconds(30); // abriu direto na bandeja: limpa depois de carregar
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

        // ---------- precificador ----------
        const string PricerUrl = "https://briaoale.github.io/tools/precificador-pokemon/";
        ToolPopup pricer;

        void TogglePricer()
        {
            if (pricer != null) { pricer.Close(); return; }
            pricer = new ToolPopup(this, "Precificador de Pokémon", PricerUrl);
            pricer.FormClosed += delegate { pricer = null; pricerTrimAt = DateTime.Now.AddSeconds(PricerTrimDelay); };
            pricerTrimAt = DateTime.MaxValue; // reaberto: cancela a limpeza marcada
            pricer.Show(this);
        }

        // Fechar o pop-up encerra a página dele, mas uns 55 MB ficam nos processos compartilhados (quase tudo no
        // gráfico). Encerrar esse processo derrubaria o desenho das contas; então, 10 min depois, só tira da RAM o
        // que está parado neles. As páginas das contas não são tocadas.
        DateTime pricerTrimAt = DateTime.MaxValue;
        static int PricerTrimDelay
        {
            get
            {
                int s;
                return int.TryParse(Environment.GetEnvironmentVariable("POKEIDLEMULTI_PRICER_TRIM"), out s) ? s : 600; // variável só para testes
            }
        }

        void MaybeTrimPricer()
        {
            if (DateTime.Now < pricerTrimAt) return;
            pricerTrimAt = DateTime.MaxValue;
            var ids = new System.Collections.Generic.List<int>();
            try
            {
                if (env != null && !envDead)
                    foreach (var pi in env.GetProcessInfos())
                        if (pi.Kind == CoreWebView2ProcessKind.Gpu || pi.Kind == CoreWebView2ProcessKind.Browser) ids.Add(pi.ProcessId);
            }
            catch { }
            GC.Collect();
            ids.Add(System.Diagnostics.Process.GetCurrentProcess().Id);
            LogTest("limpeza do precificador");
            Task.Run(delegate { foreach (int id in ids) { try { Native.TrimWorkingSet(id); } catch { } } });
        }

        static void LogTest(string text)
        {
            string log = Environment.GetEnvironmentVariable("POKEIDLEMULTI_LOG"); // só para testes
            if (!string.IsNullOrEmpty(log)) try { File.AppendAllText(log, DateTime.Now.ToString("HH:mm:ss") + " " + text + Environment.NewLine); } catch { }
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
                items.Add(Cfg.Muted ? "Desmutar todas" : "Mutar todas", null, delegate { ToggleMuteAll(); });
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

            AddCheck(items, "Tela adaptativa (preenche o ultrawide)", Cfg.Adaptive,
                "O jogo ocupa todo o espaço de cada conta, em qualquer proporção de tela. Desligada, fica em 16:9 com barras pretas.",
                delegate(bool on) { Cfg.Adaptive = on; foreach (var p in Active) p.FitView(); SaveSoon(); });
            bool zoomed = false;
            foreach (var p in Active) if (Cfg.Zoom[p.Index] != 100) zoomed = true;
            items.Add(new ToolStripMenuItem("Voltar o zoom de todas a 100%", null, delegate { foreach (var p in Active) p.SetZoom(100); })
                { Enabled = zoomed, ToolTipText = "Ctrl+scroll sobre uma conta muda o zoom dela." });
            AddCheck(items, "Imagem nas contas desligadas", Cfg.OffImage,
                "Mostra a imagem de fundo nas contas com a visualização desligada.\nPara usar outra, coloque um fundo.jpg em %LOCALAPPDATA%\\PokeIdleMulti.",
                delegate(bool on) { Cfg.OffImage = on; foreach (var p in Active) p.RefreshOff(); SaveSoon(); });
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
            if (pricer != null) pricer.Close(); // o modo de desenho pode mudar
            Cfg.RenderScale = v;
            SaveSoon();
            UpdateStatusText();
            scaleBusy = true;
            try { foreach (var p in Active) await p.RecreateAsync(); }
            finally { scaleBusy = false; }
        }

        void UpdateStatusText()
        {
            Tips.SetToolTip(settingsBtn, "Configurações\n" + Cfg.Count + (Cfg.Count == 1 ? " conta" : " contas") + " · " +
                (Cfg.Fps >= 240 ? "FPS sem limite" : Cfg.Fps + " fps") + " · resolução " + Cfg.RenderScale + "%");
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
            if (Cfg.Main >= n) Cfg.Main = 0;
            Cfg.Save();
            for (int i = n; i < old; i++) panes[i].CloseAccount();
            LayoutPanes();
            if (env != null)
                for (int i = old; i < n; i++) await panes[i].ReopenAsync();
            LayoutPanes();
            UpdateMuteAllBtn();
            tray.Text = TrayText();
            UpdateStatusText();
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
            Cfg.Muted = !Cfg.Muted;
            foreach (var p in Active) p.ApplyMute();
            UpdateMuteAllBtn();
        }

        Button muteAllBtn;

        public void UpdateMuteAllBtn()
        {
            if (muteAllBtn == null) return;
            muteAllBtn.Text = Cfg.Muted ? "🔇" : "🔊";
            muteAllBtn.BackColor = Cfg.Muted ? Color.FromArgb(95, 45, 45) : Color.FromArgb(55, 58, 68);
            Tips.SetToolTip(muteAllBtn, (Cfg.Muted ? "Desmutar" : "Mutar") + " todas as contas (Ctrl+M)");
        }

        // Botão ⛶ e Ctrl+1..4. Abas: abre a conta. Destaque: a pequena vira a grande; a grande maximiza.
        public void ToggleFocus(int i)
        {
            if (Cfg.View == Config.Abas) { if (Cfg.Main == i) SetView(Config.Grade); else ShowAccount(i); }
            else if (Cfg.View == Config.Destaque && Cfg.Focus < 0 && Cfg.Main != i) ShowAccount(i);
            else SetFocus(Cfg.Focus == i ? -1 : i);
        }

        void SetFocus(int i)
        {
            Cfg.Focus = i;
            LayoutPanes();
            SaveSoon();
        }

        void ShowAccount(int i)
        {
            Cfg.Main = i;
            Cfg.Focus = -1;
            LayoutPanes();
            SaveSoon();
        }

        void SetView(int v)
        {
            if (Cfg.Focus >= 0) Cfg.Main = Cfg.Focus; // a maximizada vira a aba/destaque
            Cfg.View = v;
            Cfg.Focus = -1;
            LayoutPanes();
            SaveSoon();
        }

        // Conta que cobre a janela toda (maximizada ou aba aberta), ou -1. As outras não são desenhadas.
        int FullPane { get { return Cfg.View == Config.Abas ? Cfg.Main : Cfg.Focus; } }

        public void UpdateTabs()
        {
            if (tabBtns[3] == null) return;
            top.SuspendLayout();
            for (int i = 0; i < 4; i++)
            {
                string n = (Cfg.Names[i] ?? "").Trim();
                if (n.Length == 0) n = "Conta " + (i + 1);
                tabBtns[i].Text = n.Length > 14 ? n.Substring(0, 13) + "…" : n;
                tabBtns[i].BackColor = i == Cfg.Main ? Color.FromArgb(70, 100, 170) : Color.FromArgb(55, 58, 68);
                tabBtns[i].Visible = Cfg.View == Config.Abas && i < Cfg.Count;
            }
            top.ResumeLayout(true);
            Tips.SetToolTip(viewModeBtn, "Modo de visualização: " + Config.ViewNames[Cfg.View] + "\nCtrl+1..4 maximiza uma conta, Ctrl+0 volta à grade");
        }

        static int GridCols(int n, int W, int H)
        {
            int cols = 1; double best = -1;
            for (int c = 1; c <= n; c++)
            {
                int r = (n + c - 1) / c;
                double s = Math.Min(W / (double)c / 16.0, (H / (double)r - Pane.HeaderH) / 9.0);
                if (s > best + 0.01) { best = s; cols = c; }
            }
            return cols;
        }

        // Posição de cada conta no modo de visualização atual (sem contar a maximizada, que cobre tudo).
        Rectangle[] ViewRects(int W, int H)
        {
            int n = Cfg.Count;
            var res = new Rectangle[n];
            if (Cfg.View == Config.Destaque && n > 1)
            {
                bool wide = W >= H; // janela em pé: as pequenas vão para baixo
                int side = (wide ? W : H) / 4, len = wide ? H : W, m = n - 1, s = 0;
                for (int k = 0; k < n; k++)
                {
                    if (k == Cfg.Main) { res[k] = wide ? new Rectangle(0, 0, W - side, H) : new Rectangle(0, 0, W, H - side); continue; }
                    int a = len * s / m, b = len * (s + 1) / m;
                    res[k] = wide ? new Rectangle(W - side, a, side, b - a) : new Rectangle(a, H - side, b - a, side);
                    s++;
                }
                return res;
            }
            int cols = Cfg.View == Config.Colunas ? n : Cfg.View == Config.Linhas ? 1 : GridCols(n, W, H);
            int rows = (n + cols - 1) / cols;
            for (int k = 0; k < n; k++)
            {
                int c = k % cols, r = k / cols;
                int inRow = Math.Min(cols, n - r * cols);
                // última linha incompleta fica centralizada
                double cw = W / (double)cols, ch = H / (double)rows;
                double x0 = (cols - inRow) * cw / 2;
                int x = (int)Math.Round(x0 + c * cw), y = (int)Math.Round(r * ch);
                int x2 = (int)Math.Round(x0 + (c + 1) * cw), y2 = (int)Math.Round((r + 1) * ch);
                res[k] = new Rectangle(x, y, x2 - x, y2 - y);
            }
            return res;
        }

        // Grade (colunas x linhas escolhidas para as contas ficarem o maior possível em 16:9),
        // ou modo foco: a conta escolhida cobre a área toda e as outras ficam por baixo
        // (elas param de desenhar, mas o jogo segue aberto).
        bool inLayout;

        // Posiciona tudo a partir do tamanho da janela, num passo só (sem Dock: trocar o Dock no meio de um
        // redimensionamento é ignorado pelo Windows Forms, e a barra sumia ao desmaximizar).
        void LayoutPanes()
        {
            if (inLayout) return;
            // Na bandeja a janela é só movida para fora da tela: nada muda de tamanho, para as páginas não
            // passarem por medidas intermediárias. ShowFromTray refaz o layout.
            if (inTray) { UpdateHidden(); return; }
            inLayout = true;
            try { LayoutNow(); }
            finally { inLayout = false; }
        }

        void LayoutNow()
        {
            int W = ClientSize.Width, H = ClientSize.Height;
            if (W <= 0 || H <= 0) return;
            UpdateTabs();
            // Os botões gerais ficam por cima do canto direito do cabeçalho da conta que está ali. Se a conta
            // for estreita e não couberem, viram uma linha própria em cima.
            int paneW = W;
            if (FullPane < 0) foreach (var q in ViewRects(W, H)) if (q.Contains(W - 1, 0)) paneW = q.Width;
            var bar = top.GetPreferredSize(Size.Empty);
            bool over = paneW >= Pane.HeaderNeedW + bar.Width + 4;
            top.Location = over ? new Point(W - bar.Width - 1, 1) : Point.Empty;
            top.BringToFront();
            int y0 = over ? 0 : bar.Height;
            H -= y0;
            if (H <= 0) return;
            stage.Bounds = new Rectangle(0, y0, W, H);
            var rects = ViewRects(W, H);
            for (int k = 0; k < 4; k++)
            {
                if (k >= rects.Length) { panes[k].Visible = false; continue; }
                panes[k].Bounds = rects[k];
                if (!panes[k].Visible) panes[k].Visible = true;
                panes[k].SetPick(Cfg.View == Config.Destaque && Cfg.Focus < 0 && k != Cfg.Main);
            }
            int f = FullPane;
            if (f >= 0 && f < rects.Length)
            {
                panes[f].Bounds = new Rectangle(0, 0, W, H);
                panes[f].BringToFront();
            }
            UpdateHidden();
            ReleaseOffImage();
            foreach (var p in Active) p.RefreshOff(); // o pedaço da imagem depende da posição da conta
        }

        void UpdateHidden()
        {
            int f = FullPane;
            for (int k = 0; k < Cfg.Count; k++) panes[k].SetHiddenState(inTray || (f >= 0 && f != k));
        }

        public bool HandleHotkey(Keys keyData)
        {
            if (keyData >= (Keys.Control | Keys.D1) && keyData <= (Keys.Control | Keys.D4))
            {
                int i = (int)(keyData & Keys.KeyCode) - (int)Keys.D1;
                if (i < Cfg.Count) ToggleFocus(i);
                return true;
            }
            if (keyData == (Keys.Control | Keys.D0)) { SetView(Config.Grade); return true; }
            if (keyData == (Keys.Control | Keys.Tab) || keyData == (Keys.Control | Keys.Shift | Keys.Tab))
            {
                if (FullPane < 0) return false;
                int d = (keyData & Keys.Shift) != 0 ? Cfg.Count - 1 : 1, next = (FullPane + d) % Cfg.Count;
                if (Cfg.View == Config.Abas) ShowAccount(next); else SetFocus(next);
                return true;
            }
            if (keyData == Keys.Insert) { BeginInvoke((Action)HideToTray); return true; }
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
                    Notify("Extensão /hunt atualizada", "Versão " + v + " instalada. Ela passa a valer quando as contas recarregarem (\"Recarregar todas\" no menu da bandeja ou ao reabrir o app).", ToolTipIcon.Info);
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


        // Na bandeja, tira da RAM o que os processos do app não estão usando: uma vez ~10 s depois de ir para lá e,
        // depois, só se o total chegar a 600 MB. O jogo segue rodando e o Windows traz de volta o que ele usa, então
        // há um intervalo mínimo entre as limpezas por limite, para não ficar repetindo à toa.
        const int RamCheckSeconds = 30;
        DateTime ramCheckAt = DateTime.MinValue, ramTrimAfter = DateTime.MinValue;

        static int TestInt(string name, int normal)
        {
            int v;
            return int.TryParse(Environment.GetEnvironmentVariable(name), out v) ? v : normal; // variáveis só para testes
        }
        static readonly int RamLimitMB = TestInt("POKEIDLEMULTI_RAM_LIMIT", 600);
        static readonly int RamCooldown = TestInt("POKEIDLEMULTI_RAM_COOLDOWN", 600); // segundos

        System.Collections.Generic.List<int> AppProcessIds()
        {
            var ids = new System.Collections.Generic.List<int>();
            try
            {
                if (env != null && !envDead)
                    foreach (var pi in env.GetProcessInfos()) ids.Add(pi.ProcessId);
            }
            catch { }
            ids.Add(System.Diagnostics.Process.GetCurrentProcess().Id);
            return ids;
        }

        void MaybeTrimMemory()
        {
            if (!inTray) return;
            var now = DateTime.Now;
            if (trimAt != DateTime.MaxValue)
            {
                if (now < trimAt) return;
                trimAt = DateTime.MaxValue;
                ramCheckAt = now.AddSeconds(RamCheckSeconds);
                TrimAll("limpeza de memoria");
                return;
            }
            if (now < ramCheckAt || now < ramTrimAfter) return;
            ramCheckAt = now.AddSeconds(RamCheckSeconds);
            long total = 0;
            foreach (int id in AppProcessIds()) total += Native.PrivateRam(id);
            if (total < RamLimitMB * 1048576L) return;
            ramTrimAfter = now.AddSeconds(RamCooldown);
            TrimAll("limpeza por limite: " + total / 1048576 + " MB");
        }

        void TrimAll(string why)
        {
            LogTest(why);
            GC.Collect();
            var ids = AppProcessIds();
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
        // As contas param de desenhar (economia de CPU/GPU);
        // sem ela, continuam desenhando como se estivessem na tela.
        void HideToTray()
        {
            if (inTray) return;
            wasMaximized = WindowState == FormWindowState.Maximized;
            normalBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            inTray = true; // antes de mexer na janela: congela o layout e a posição salva
            if (pricer != null) pricer.Hide();
            UpdateHidden();
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW) & ~Native.WS_EX_APPWINDOW);
            if (Taskbar != null) try { Taskbar.DeleteTab(Handle); } catch { }
            Location = new Point(-32000, -32000);
            trimAt = DateTime.Now.AddSeconds(10);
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
                int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
                Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, (ex & ~Native.WS_EX_TOOLWINDOW) | Native.WS_EX_APPWINDOW);
                if (!normalBounds.IsEmpty) Bounds = normalBounds;
                else CenterToScreen();
                if (Taskbar != null) try { Taskbar.AddTab(Handle); } catch { }
                if (wasMaximized) WindowState = FormWindowState.Maximized;
                trimAt = DateTime.MaxValue;
                inTray = false; // só agora, com o tamanho final, as contas são posicionadas e voltam a desenhar
                LayoutPanes();
                TrackBounds();
                if (pricer != null) pricer.Show();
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
