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
        public static int ShowMsg;

        [STAThread]
        static void Main(string[] args)
        {
            ShowMsg = Native.RegisterWindowMessage("PokeIdleMulti_ShowWindow");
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
                    }
                }
                if (c.Focus < -1 || c.Focus >= c.Count) c.Focus = -1;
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
            var f = FindForm() as MainForm;
            if (f != null && f.HandleHotkey((Keys)e.VirtualKey | ModifierKeys)) e.Handled = true;
        }

        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); SyncBounds(); }
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (ctl != null) try { ctl.IsVisible = Visible; } catch { }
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

        public async Task InitAsync(CoreWebView2Environment env)
        {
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
            volScriptId = null;
            ApplyVolume(); // define window.__pimVol antes do script de volume
            await core.AddScriptToExecuteOnDocumentCreatedAsync(VolumeJs);
            core.DOMContentLoaded += delegate { ApplyFps(); };
            ApplyMotion();
            core.NavigationStarting += delegate { ApplyMotion(); };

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
            core.IsMutedChanged += delegate { UpdateMuteBtn(); };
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
                    await InitAsync(env);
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
                var check = core.ExecuteScriptAsync(
                    "[].some.call(document.querySelectorAll('input[type=password]'),function(i){" +
                    "var r=i.getBoundingClientRect(),s=getComputedStyle(i);" +
                    "return r.width>0&&r.height>0&&s.visibility!='hidden'&&s.display!='none'&&i.offsetParent!==null;})");
                if (await Task.WhenAny(check, Task.Delay(3000)) != check) { Log("check timeout"); return; } // tenta no próximo ciclo
                if (check.Result == "true" && !Web.Visible)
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

        public async Task ReopenAsync(CoreWebView2Environment env)
        {
            Web.Visible = true;
            frozenReason = null;
            try { await InitAsync(env); } catch (Exception ex) { Log("erro ao reabrir: " + ex.Message); }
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
            try { await InitAsync(env); } catch (Exception ex) { Log("erro ao recriar: " + ex.Message); }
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

    class MainForm : Form
    {
        public readonly Config Cfg = Config.Load();
        public readonly ToolTip Tips = new ToolTip();
        readonly Pane[] panes = new Pane[4];
        readonly Panel stage;
        readonly TextBox urlBox;
        readonly CheckBox pauseChk;
        readonly ComboBox fpsBox;
        readonly System.Windows.Forms.Timer saveTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        readonly System.Windows.Forms.Timer scrollTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly NotifyIcon tray;
        readonly System.Windows.Forms.Timer memTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly System.Windows.Forms.Timer fpsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        CoreWebView2Environment env;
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

            // quebra em mais linhas se a janela for estreita, em vez de esconder opções
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(28, 30, 36), WrapContents = true, Padding = new Padding(4, 4, 4, 4) };
            var lbl = new Label { Text = "Página inicial:", AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(2, 5, 4, 0) };
            urlBox = new TextBox { Width = 240, Text = Cfg.Url, BackColor = Color.FromArgb(45, 47, 55), ForeColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            urlBox.KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; ApplyUrl(); } };
            top.Controls.Add(lbl);
            top.Controls.Add(urlBox);
            top.Controls.Add(TopBtn("Abrir em todas", delegate { ApplyUrl(); }));
            top.Controls.Add(TopBtn("Recarregar todas", delegate { ReloadAll(); }));
            muteAllBtn = TopBtn("Mutar todas", delegate { ToggleMuteAll(); });
            top.Controls.Add(muteAllBtn);
            top.Controls.Add(TopBtn("Grade", delegate { SetFocus(-1); }));
            var allViewBtn = TopBtn("👁 Todas", delegate
            {
                bool anyOn = false;
                for (int k = 0; k < Cfg.Count; k++) if (!Cfg.ViewOff[k]) anyOn = true;
                foreach (var p in Active) p.SetViewOff(anyOn);
            });
            Tips.SetToolTip(allViewBtn, "Liga/desliga a visualização de todas as contas (elas continuam rodando).");
            top.Controls.Add(allViewBtn);
            top.Controls.Add(TopBtn("Ir p/ bandeja", delegate { HideToTray(); }));
            var countLbl = new Label { Text = "Contas:", AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(10, 5, 2, 0) };
            var countBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 40, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 47, 55), ForeColor = Color.White, Margin = new Padding(0, 1, 0, 0) };
            for (int n = 1; n <= 4; n++) countBox.Items.Add(n.ToString());
            countBox.SelectedItem = Cfg.Count.ToString();
            countBox.SelectedIndexChanged += async delegate
            {
                countBox.Enabled = false;
                try { await SetCountAsync(int.Parse((string)countBox.SelectedItem)); }
                finally { countBox.Enabled = true; }
            };
            Tips.SetToolTip(countBox, "Quantas contas abrir (máximo 4 por usuário).\nAs contas desativadas são fechadas, mas o login delas fica salvo.");
            top.Controls.Add(countLbl);
            top.Controls.Add(countBox);
            var fpsLbl = new Label { Text = "FPS:", AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(10, 5, 2, 0) };
            fpsBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 52, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 47, 55), ForeColor = Color.White, Margin = new Padding(0, 1, 0, 0) };
            foreach (var f in new[] { 10, 15, 20, 30, 60, 240 }) fpsBox.Items.Add(f == 240 ? "máx" : f.ToString());
            fpsBox.SelectedItem = Cfg.Fps >= 240 ? "máx" : Cfg.Fps.ToString();
            if (fpsBox.SelectedIndex < 0) fpsBox.SelectedItem = "30";
            fpsBox.SelectedIndexChanged += delegate
            {
                string v = (string)fpsBox.SelectedItem;
                Cfg.Fps = v == "máx" ? 240 : int.Parse(v);
                foreach (var p in Active) p.ApplyFps();
                SaveSoon();
            };
            Tips.SetToolTip(fpsBox, "Limite de quadros por segundo de cada conta. Menos FPS = menos CPU/GPU. Não altera a velocidade do jogo.");
            top.Controls.Add(fpsLbl);
            top.Controls.Add(fpsBox);
            var resLbl = new Label { Text = "Resolução:", AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(10, 5, 2, 0) };
            var resBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 58, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 47, 55), ForeColor = Color.White, Margin = new Padding(0, 1, 0, 0) };
            foreach (var r in new[] { 100, 75, 50, 35 }) resBox.Items.Add(r + "%");
            resBox.SelectedItem = Cfg.RenderScale + "%";
            if (resBox.SelectedIndex < 0) resBox.SelectedItem = "100%";
            resBox.SelectedIndexChanged += async delegate
            {
                int v = int.Parse(((string)resBox.SelectedItem).TrimEnd('%'));
                if (v == Cfg.RenderScale) return;
                Cfg.RenderScale = v;
                SaveSoon();
                resBox.Enabled = false;
                try { foreach (var p in Active) await p.RecreateAsync(); }
                finally { resBox.Enabled = true; }
            };
            Tips.SetToolTip(resBox, "Resolução interna das contas. Abaixo de 100% a página é desenhada em menos pixels e ampliada na tela:\nmenos GPU, imagem um pouco mais borrada. Mudar recarrega as contas.");
            top.Controls.Add(resLbl);
            top.Controls.Add(resBox);
            pauseChk = new CheckBox { Text = "Pausar desenho das ocultas", Checked = Cfg.PauseHidden, ForeColor = Color.Gainsboro, AutoSize = true, Margin = new Padding(10, 5, 0, 0) };
            pauseChk.CheckedChanged += delegate { Cfg.PauseHidden = pauseChk.Checked; LayoutPanes(); SaveSoon(); };
            Tips.SetToolTip(pauseChk, "Na bandeja (e nas contas cobertas pelo modo foco) a página para de ser desenhada: quase zero GPU/CPU.\nO jogo continua aberto e conectado, como uma aba em segundo plano do navegador.\nDesmarque só se alguma conta parar de progredir na bandeja.");
            top.Controls.Add(pauseChk);
            var motionChk = new CheckBox { Text = "Menos animações", Checked = Cfg.ReduceMotion, ForeColor = Color.Gainsboro, AutoSize = true, Margin = new Padding(10, 5, 0, 0) };
            motionChk.CheckedChanged += delegate { Cfg.ReduceMotion = motionChk.Checked; foreach (var p in Active) p.ApplyMotion(); SaveSoon(); };
            Tips.SetToolTip(motionChk, "Ativa o modo \"reduzir movimento\" que o próprio site suporta: desliga estrelas, partículas e brilhos decorativos.\nÉ o que mais reduz CPU/GPU com a janela aberta.");
            top.Controls.Add(motionChk);

            stage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(50, 52, 60) };
            for (int i = 0; i < 4; i++)
            {
                panes[i] = new Pane(this, i);
                stage.Controls.Add(panes[i]);
            }
            stage.Resize += delegate { LayoutPanes(); };
            Controls.Add(stage);
            Controls.Add(top);

            // Bandeja do sistema
            var menu = new ContextMenuStrip();
            menu.Items.Add("Mostrar janela", null, delegate { ShowFromTray(); });
            muteAllItem = (ToolStripMenuItem)menu.Items.Add("Mutar todas", null, delegate { ToggleMuteAll(); });
            UpdateMuteAllBtn();
            menu.Items.Add("Recarregar todas", null, delegate { ReloadAll(); });
            menu.Items.Add(new ToolStripSeparator());
            var freezeItem = new ToolStripMenuItem("Congelar contas na bandeja (CPU ~0)") { Checked = Cfg.FreezeInTray, CheckOnClick = true };
            freezeItem.ToolTipText = "Na bandeja, todas as páginas ficam totalmente pausadas (nenhum script roda).\nAo abrir a janela elas continuam de onde pararam.\nUse só se o jogo calcula o progresso no servidor/offline.";
            freezeItem.CheckedChanged += delegate { Cfg.FreezeInTray = freezeItem.Checked; SaveSoon(); foreach (var p in Active) { var ig = p.UpdateFreezeAsync(); } };
            menu.Items.Add(freezeItem);
            var autoItem = new ToolStripMenuItem("Iniciar com o Windows (na bandeja)") { Checked = Autostart.IsEnabled(), CheckOnClick = true };
            autoItem.CheckedChanged += delegate { Autostart.Set(autoItem.Checked); };
            menu.Items.Add(autoItem);
            menu.Items.Add("Verificar atualização da extensão /hunt", null, async delegate { await CheckHuntUpdateAsync(true); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair (fecha todas as contas)", null, delegate { ExitApp(); });
            ((ToolStripMenuItem)menu.Items[0]).Font = new Font(menu.Font, FontStyle.Bold);
            tray = new NotifyIcon { Icon = appIcon, Text = TrayText(), Visible = true, ContextMenuStrip = menu };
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
                    if (p.IsShown) await p.CaptureScrollAsync();
                    else await p.UpdateFreezeAsync(); // ex.: conta deslogou enquanto oculta
                }
            };
            FormClosing += OnClosing;
            Move += delegate { TrackBounds(); };
            Resize += delegate { TrackBounds(); };
            Shown += async delegate
            {
                if (this.startInTray) HideToTray();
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
            var b = new Button { Text = text, AutoSize = true, Height = 24, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(55, 58, 68), Margin = new Padding(4, 0, 0, 0) };
            b.FlatAppearance.BorderSize = 0;
            b.Click += click;
            return b;
        }

        async Task InitWebViews()
        {
            try
            {
                var envOpts = new CoreWebView2EnvironmentOptions();
                // Contas ocultas: timers limitados a 1x/s (como aba de fundo do Chrome), mas sem o
                // "intensive throttling" de 1x/min. Com "Pausar desenho das ocultas" desmarcado,
                // nada é limitado. Também desliga extras do Edge que só gastam RAM/CPU.
                envOpts.AdditionalBrowserArguments =
                    (Cfg.PauseHidden ? "" : "--disable-background-timer-throttling ") +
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
                // Um único ambiente = um único browser process para as 4 contas.
                envOpts.AreBrowserExtensionsEnabled = true;
                HuntUpdater.Cleanup();
                env = await CoreWebView2Environment.CreateAsync(null, Config.DataDir, envOpts);
                foreach (var p in Active) await p.InitAsync(env);
                LayoutPanes();
                scrollTimer.Start();
                lastTrim = DateTime.Now.AddSeconds(-90); // 1ª limpeza ~30 s depois de carregar as contas
                // atualização da extensão: 20 s depois de abrir e depois a cada 6 h
                huntUpdateTimer.Tick += async delegate { await CheckHuntUpdateAsync(false); };
                huntUpdateTimer.Start();
                await Task.Delay(20000);
                await CheckHuntUpdateAsync(false);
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

        void ApplyUrl()
        {
            string u = urlBox.Text.Trim();
            if (u.Length == 0) u = Program.DefaultUrl;
            if (!u.Contains("://")) u = "https://" + u;
            urlBox.Text = u;
            Cfg.Url = u;
            Cfg.Save();
            foreach (var p in Active) p.Navigate(u);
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
                for (int i = old; i < n; i++) await panes[i].ReopenAsync(env);
            LayoutPanes();
            UpdateMuteAllBtn();
            tray.Text = TrayText();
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
        ToolStripMenuItem muteAllItem;

        // "Desmutar todas" quando todas estão mudas; senão "Mutar todas"
        public void UpdateMuteAllBtn()
        {
            bool all = true;
            for (int k = 0; k < Cfg.Count; k++) if (!Cfg.Muted[k]) all = false;
            string t = all ? "Desmutar todas" : "Mutar todas";
            if (muteAllBtn != null) muteAllBtn.Text = t;
            if (muteAllItem != null) muteAllItem.Text = t;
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
        void LayoutPanes()
        {
            int W = stage.ClientSize.Width, H = stage.ClientSize.Height;
            if (W <= 0 || H <= 0) return;
            int n = Cfg.Count;
            int cols = 1; double best = -1;
            for (int c = 1; c <= n; c++)
            {
                int r = (n + c - 1) / c;
                double s = Math.Min(W / (double)c / 16.0, (H / (double)r - 28) / 9.0); // 28 = cabeçalho da conta
                if (s > best + 0.01) { best = s; cols = c; }
            }
            int rows = (n + cols - 1) / cols;
            for (int k = 0; k < 4; k++)
            {
                if (k >= n) { panes[k].Visible = false; continue; }
                int c = k % cols, r = k / cols;
                int inRow = Math.Min(cols, n - r * cols);
                // última linha incompleta fica centralizada
                double cw = W / (double)cols, ch = H / (double)rows;
                double x0 = (cols - inRow) * cw / 2;
                int x = (int)Math.Round(x0 + c * cw), y = (int)Math.Round(r * ch);
                int x2 = (int)Math.Round(x0 + (c + 1) * cw), y2 = (int)Math.Round((r + 1) * ch);
                panes[k].Bounds = new Rectangle(x, y, x2 - x, y2 - y);
                if (!panes[k].Visible) panes[k].Visible = true;
            }
            int f = Cfg.Focus;
            if (f >= 0 && f < n)
            {
                panes[f].Bounds = new Rectangle(0, 0, W, H);
                panes[f].BringToFront();
            }
            UpdateHidden();
        }

        void UpdateHidden()
        {
            int f = Cfg.Focus;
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
            if (keyData == (Keys.Control | Keys.D0)) { SetFocus(-1); return true; }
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
                    tray.ShowBalloonTip(6000, "Extensão /hunt atualizada", "Versão " + v + " instalada. Ela passa a valer quando as contas recarregarem (\"Recarregar todas\" ou ao reabrir o app).", ToolTipIcon.Info);
                else if (manual)
                    tray.ShowBalloonTip(4000, "Extensão /hunt", "Você já está na versão mais recente (" + HuntUpdater.ReadVersion(HuntDir) + ").", ToolTipIcon.Info);
            }
            catch (InvalidOperationException ex)
            {
                tray.ShowBalloonTip(8000, "Extensão /hunt: atualização não instalada", ex.Message + ".\nAtualize manualmente se confiar na nova versão.", ToolTipIcon.Warning);
            }
            catch (Exception ex)
            {
                if (manual) tray.ShowBalloonTip(5000, "Extensão /hunt", "Não foi possível verificar atualizações: " + ex.Message, ToolTipIcon.Warning);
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
