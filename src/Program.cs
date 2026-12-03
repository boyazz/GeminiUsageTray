using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

[assembly: AssemblyTitle("GeminiUsageTray")]
[assembly: AssemblyDescription("Windows 系统托盘 Gemini 使用余量监控工具")]
[assembly: AssemblyProduct("GeminiUsageTray")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]
[assembly: AssemblyInformationalVersion("1.1.0")]

namespace GeminiUsageTray
{
    static class Program
    {
        private static Mutex _mutex;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [STAThread]
        static void Main(string[] args)
        {
            try
            {
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            }
            catch { }

            bool createdNew = false;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                _mutex = new Mutex(true, "Local\\GeminiUsageTray_SingleInstance_Mutex", out createdNew);
                if (createdNew) break;
                _mutex.Dispose();
                _mutex = null;
                Thread.Sleep(200);
            }

            if (!createdNew)
            {
                MessageBox.Show("Gemini 使用余量监控已在运行，请查看任务栏右下角托盘图标。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
            EnsureNativeLoader();

            try
            {
                SetProcessDPIAware();
            }
            catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool startMinimized = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                        break;
                    }
                }
            }

            RunApp(startMinimized);
            ReleaseSingleInstanceMutex();
        }

        public static void ReleaseSingleInstanceMutex()
        {
            if (_mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                try { _mutex.Dispose(); } catch { }
                _mutex = null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunApp(bool startMinimized)
        {
            Application.Run(new MainForm(startMinimized));
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            string dllName = new AssemblyName(args.Name).Name + ".dll";
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(dllName))
            {
                if (stream == null) return null;
                byte[] data = new byte[stream.Length];
                stream.Read(data, 0, data.Length);
                return Assembly.Load(data);
            }
        }

        private static void EnsureNativeLoader()
        {
            try
            {
                const string resName = "WebView2Loader.dll";
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName))
                {
                    if (stream == null) return;
                    string runtimeDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GeminiUsageTray", "runtime");
                    Directory.CreateDirectory(runtimeDir);
                    string targetPath = Path.Combine(runtimeDir, resName);

                    bool needWrite = !File.Exists(targetPath) || new FileInfo(targetPath).Length != stream.Length;
                    if (needWrite)
                    {
                        try
                        {
                            using (FileStream fs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                            {
                                stream.CopyTo(fs);
                            }
                        }
                        catch (IOException)
                        {
                            // 若文件已被占用则直接使用现有文件
                        }
                    }

                    if (File.Exists(targetPath))
                    {
                        LoadLibrary(targetPath);
                    }
                }
            }
            catch { }
        }
    }

    public class MainForm : Form
    {
        private const string USAGE_HOST = "gemini.google.com";
        private const string USAGE_PATH = "/usage?hl=zh";
        private static readonly string USAGE_URL = "https://" + USAGE_HOST + USAGE_PATH;
        private const string RUN_REG_PATH = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string APP_NAME = "GeminiUsageTray";
        public const string APP_VERSION = "v1.1.0";

        private WebView2 _webView;
        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _trayMenu;
        private System.Windows.Forms.Timer _refreshTimer;
        private System.Windows.Forms.Timer _updateTimer;
        private Label _statusLabel;
        private ToolStripMenuItem _autoStartItem;
        private ToolStripMenuItem _intervalMenu;
        private ToolStripMenuItem _checkUpdateItem;

        private bool _isQuitting = false;
        private bool _isRefreshing = false;
        private bool _isCheckingUpdate = false;
        private bool _webViewReady = false;
        private bool _shownBalloonOnce = false;
        private bool _startMinimized = false;
        private int _refreshMinutes = 5;
        private ReleaseInfo _pendingRelease = null;
        private string _notifiedVersion = "";

        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        private const string EXTRACT_JS = @"
(function() {
    try {
        var url = window.location.href || '';
        if (url.indexOf('accounts.google.com') !== -1) {
            return JSON.stringify({ status: 'login_required', url: url, percents: [] });
        }
        var text = (document.body && document.body.innerText) ? document.body.innerText : '';
        var rawLines = text.split(/\r?\n/);
        var lines = [];
        for (var i = 0; i < rawLines.length; i++) {
            var s = rawLines[i].trim();
            if (s.length > 0) lines.push(s);
        }
        var percents = [];
        for (var j = 0; j < lines.length; j++) {
            var m = lines[j].match(/(\d{1,3})\s*%/);
            if (m) {
                // 仅向上回溯最多 2 行作为标题上下文，避免跨卡片误匹配到下一张卡片的“每周限额”
                var ctxLines = [];
                for (var k = j - 1; k >= Math.max(0, j - 2); k--) {
                    if (/\d{1,3}\s*%/.test(lines[k])) break;
                    ctxLines.unshift(lines[k]);
                }
                ctxLines.push(lines[j]);

                // 重置时间只检查紧邻的上一行或下一行
                var resetText = '';
                var checkIdx = [j - 1, j + 1];
                for (var r = 0; r < checkIdx.length; r++) {
                    var idx = checkIdx[r];
                    if (idx >= 0 && idx < lines.length) {
                        var rm = lines[idx].match(/(?:重置时间|重置時間|resets?)[:：\s]*(.+)/i);
                        if (rm) {
                            resetText = rm[1].trim();
                            break;
                        }
                    }
                }
                percents.push({
                    value: parseInt(m[1], 10),
                    line: lines[j],
                    ctx: ctxLines.join(' '),
                    reset: resetText
                });
            }
        }
        return JSON.stringify({
            status: percents.length > 0 ? 'ok' : 'empty',
            url: url,
            percents: percents
        });
    } catch (e) {
        return JSON.stringify({ status: 'error', error: String(e), percents: [] });
    }
})();
";

        public MainForm(bool startMinimized)
        {
            _startMinimized = startMinimized;
            InitializeComponent();
            InitializeTray();
            this.Load += MainForm_Load;
            this.FormClosing += MainForm_FormClosing;
        }

        private void InitializeComponent()
        {
            this.Text = string.Format("Gemini 使用余量监控 {0}（关闭窗口将最小化到托盘）", APP_VERSION);
            this.Size = new Size(560, 740);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Icon = CreateBadgeIcon("G", Color.FromArgb(26, 115, 232));

            Panel topBar = new Panel();
            topBar.Dock = DockStyle.Top;
            topBar.Height = 40;
            topBar.BackColor = Color.FromArgb(245, 246, 248);
            topBar.Padding = new Padding(10, 6, 10, 6);

            _statusLabel = new Label();
            _statusLabel.Dock = DockStyle.Fill;
            _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            _statusLabel.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);
            _statusLabel.ForeColor = Color.FromArgb(60, 64, 67);
            _statusLabel.Text = "正在初始化...";

            Button btnHide = new Button();
            btnHide.Text = "最小化到托盘";
            btnHide.Dock = DockStyle.Right;
            btnHide.Width = 100;
            btnHide.FlatStyle = FlatStyle.System;
            btnHide.Click += delegate { this.Hide(); };

            Button btnRefresh = new Button();
            btnRefresh.Text = "立即刷新";
            btnRefresh.Dock = DockStyle.Right;
            btnRefresh.Width = 80;
            btnRefresh.FlatStyle = FlatStyle.System;
            btnRefresh.Click += delegate { TriggerRefresh(true); };

            topBar.Controls.Add(_statusLabel);
            topBar.Controls.Add(btnRefresh);
            topBar.Controls.Add(btnHide);

            _webView = new WebView2();
            _webView.Dock = DockStyle.Fill;

            this.Controls.Add(_webView);
            this.Controls.Add(topBar);

            _refreshTimer = new System.Windows.Forms.Timer();
            _refreshTimer.Interval = _refreshMinutes * 60 * 1000;
            _refreshTimer.Tick += delegate { TriggerRefresh(true); };

            _updateTimer = new System.Windows.Forms.Timer();
            _updateTimer.Interval = 6 * 60 * 60 * 1000; // 每 6 小时自动检查一次更新
            _updateTimer.Tick += delegate { CheckForUpdatesAsync(false); };
        }

        private void InitializeTray()
        {
            _trayMenu = new ContextMenuStrip();

            ToolStripMenuItem openItem = new ToolStripMenuItem("打开监控窗口 / 登录");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { ShowMainWindow(); };

            ToolStripMenuItem refreshItem = new ToolStripMenuItem("立即刷新余量");
            refreshItem.Click += delegate { TriggerRefresh(true); };

            _intervalMenu = new ToolStripMenuItem("自动刷新间隔");
            int[] intervals = new int[] { 1, 3, 5, 10, 30 };
            for (int i = 0; i < intervals.Length; i++)
            {
                int mins = intervals[i];
                ToolStripMenuItem item = new ToolStripMenuItem(string.Format("{0} 分钟", mins));
                item.Tag = mins;
                item.Checked = (mins == _refreshMinutes);
                item.Click += delegate(object sender, EventArgs e)
                {
                    SetRefreshInterval(mins);
                };
                _intervalMenu.DropDownItems.Add(item);
            }

            _autoStartItem = new ToolStripMenuItem("开机自动启动");
            _autoStartItem.CheckOnClick = true;
            _autoStartItem.Checked = IsAutoStartEnabled();
            _autoStartItem.Click += delegate { SetAutoStart(_autoStartItem.Checked); };

            _checkUpdateItem = new ToolStripMenuItem("检查更新");
            _checkUpdateItem.Click += delegate { CheckForUpdatesAsync(true); };

            ToolStripMenuItem aboutItem = new ToolStripMenuItem(string.Format("关于 ({0})", APP_VERSION));
            aboutItem.Click += delegate
            {
                MessageBox.Show(
                    string.Format("Gemini 使用余量监控 (GeminiUsageTray)\n版本：{0}\n\n常驻 Windows 系统托盘，定时监控 Gemini 当前窗口与每周剩余额度及重置时间。\n支持多平台测速 OTA 在线升级。", APP_VERSION),
                    "关于 GeminiUsageTray",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            };

            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate { QuitApp(); };

            _trayMenu.Items.Add(openItem);
            _trayMenu.Items.Add(refreshItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_intervalMenu);
            _trayMenu.Items.Add(_autoStartItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_checkUpdateItem);
            _trayMenu.Items.Add(aboutItem);
            _trayMenu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon();
            _notifyIcon.ContextMenuStrip = _trayMenu;
            _notifyIcon.Icon = CreateBadgeIcon("..", Color.FromArgb(95, 99, 104));
            _notifyIcon.Text = "Gemini 余量: 初始化中...";
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { ShowMainWindow(); };
            _notifyIcon.BalloonTipClicked += delegate
            {
                if (_pendingRelease != null)
                {
                    OpenUpdateDialog(_pendingRelease);
                }
            };
        }

        private async void MainForm_Load(object sender, EventArgs e)
        {
            try
            {
                if (_startMinimized)
                {
                    this.WindowState = FormWindowState.Minimized;
                    this.ShowInTaskbar = false;
                }

                string userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GeminiUsageTray", "UserData");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await _webView.EnsureCoreWebView2Async(env);

                _webViewReady = true;
                _webView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
                _webView.Source = new Uri(USAGE_URL);

                _refreshTimer.Start();
                _updateTimer.Start();

                // 启动 10 秒后自动静默检查一次更新
                var _ = Task.Run(async () =>
                {
                    await Task.Delay(10000);
                    if (!_isQuitting && !this.IsDisposed)
                    {
                        try
                        {
                            this.BeginInvoke(new Action(() => CheckForUpdatesAsync(false)));
                        }
                        catch { }
                    }
                });

                if (_startMinimized)
                {
                    this.Hide();
                    this.ShowInTaskbar = true;
                    this.WindowState = FormWindowState.Normal;
                }
            }
            catch (Exception ex)
            {
                UpdateTray("!", Color.FromArgb(217, 48, 37), "WebView2 初始化失败", "初始化失败: " + ex.Message);
                MessageBox.Show("Edge WebView2 初始化失败：\n" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CoreWebView2_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            TriggerRefresh(false);
        }

        private async void TriggerRefresh(bool reloadPage)
        {
            if (!_webViewReady || _isQuitting || _isRefreshing)
                return;

            _isRefreshing = true;
            try
            {
                if (reloadPage)
                {
                    _statusLabel.Text = "正在刷新页面...";
                    _webView.CoreWebView2.Navigate(USAGE_URL);
                }

                int[] waits = new int[] { 2500, 3000, 3500, 4000 };
                for (int i = 0; i < waits.Length; i++)
                {
                    if (_isQuitting) return;
                    await Task.Delay(waits[i]);
                    if (_isQuitting || _webView.CoreWebView2 == null) return;

                    string rawResult = await _webView.CoreWebView2.ExecuteScriptAsync(EXTRACT_JS);
                    if (string.IsNullOrEmpty(rawResult) || rawResult == "null")
                        continue;

                    string innerJson = _json.Deserialize<string>(rawResult);
                    if (string.IsNullOrEmpty(innerJson))
                        continue;

                    Dictionary<string, object> data = _json.Deserialize<Dictionary<string, object>>(innerJson);
                    if (data == null || !data.ContainsKey("status"))
                        continue;

                    string status = Convert.ToString(data["status"]);
                    if (status == "ok" || status == "login_required")
                    {
                        ParseAndApply(data);
                        return;
                    }
                }

                string now = DateTime.Now.ToString("HH:mm");
                UpdateTray("--", Color.FromArgb(95, 99, 104),
                    string.Format("Gemini ({0}) 暂无数据", now),
                    string.Format("上次检查 {0}：未检测到用量数字（可能需要登录）", now));
            }
            catch (Exception ex)
            {
                string now = DateTime.Now.ToString("HH:mm");
                UpdateTray("?", Color.FromArgb(95, 99, 104),
                    string.Format("Gemini ({0}) 读取异常", now),
                    string.Format("读取异常 ({0}): {1}", now, ex.Message));
            }
            finally
            {
                _isRefreshing = false;
            }
        }

        private void ParseAndApply(Dictionary<string, object> data)
        {
            string now = DateTime.Now.ToString("HH:mm");
            string status = Convert.ToString(data["status"]);

            if (status == "login_required")
            {
                UpdateTray("登", Color.FromArgb(26, 115, 232),
                    "Gemini 余量: 请双击登录",
                    "请在此窗口登录 Google 账号，登录后将自动监控余量");
                return;
            }

            System.Collections.IList items = data.ContainsKey("percents") ? data["percents"] as System.Collections.IList : null;
            if (items == null || items.Count == 0)
            {
                UpdateTray("--", Color.FromArgb(95, 99, 104),
                    string.Format("Gemini ({0}) 未检测到数据", now),
                    string.Format("刷新于 {0}：页面未发现百分比数据", now));
                return;
            }

            int? fiveHrRem = null;
            int? weeklyRem = null;
            int? fiveHrUsed = null;
            int? weeklyUsed = null;
            string fiveHrReset = "";
            string weeklyReset = "";

            for (int i = 0; i < items.Count; i++)
            {
                Dictionary<string, object> item = items[i] as Dictionary<string, object>;
                if (item == null) continue;

                int val = Convert.ToInt32(item["value"]);
                string ctx = item.ContainsKey("ctx") ? Convert.ToString(item["ctx"]).ToLowerInvariant() : "";
                string reset = item.ContainsKey("reset") ? Convert.ToString(item["reset"]) : "";

                bool isRemainingText = ctx.Contains("剩余") || ctx.Contains("剩餘") ||
                                       ctx.Contains("remaining") || ctx.Contains("left");
                int rem = isRemainingText ? ClampPercent(val) : ClampPercent(100 - val);
                int used = ClampPercent(100 - rem);

                bool isWeekly = ctx.Contains("周") || ctx.Contains("週") ||
                                ctx.Contains("week") || ctx.Contains("7天") || ctx.Contains("7 天");

                if (isWeekly)
                {
                    if (!weeklyRem.HasValue)
                    {
                        weeklyRem = rem;
                        weeklyUsed = used;
                        weeklyReset = reset;
                    }
                }
                else
                {
                    if (!fiveHrRem.HasValue)
                    {
                        fiveHrRem = rem;
                        fiveHrUsed = used;
                        fiveHrReset = reset;
                    }
                }
            }

            if (!fiveHrRem.HasValue && items.Count >= 1)
            {
                Dictionary<string, object> first = items[0] as Dictionary<string, object>;
                if (first != null)
                {
                    int v = ClampPercent(Convert.ToInt32(first["value"]));
                    fiveHrUsed = v;
                    fiveHrRem = 100 - v;
                }
            }
            if (!weeklyRem.HasValue && items.Count >= 2)
            {
                Dictionary<string, object> second = items[1] as Dictionary<string, object>;
                if (second != null)
                {
                    int v = ClampPercent(Convert.ToInt32(second["value"]));
                    weeklyUsed = v;
                    weeklyRem = 100 - v;
                }
            }

            int displayRem;
            string tooltip;
            string statusBarText;

            if (fiveHrRem.HasValue && weeklyRem.HasValue)
            {
                displayRem = fiveHrRem.Value;
                string fiveResetTip = string.IsNullOrEmpty(fiveHrReset) ? "" : (" 重置" + fiveHrReset);
                string weekResetTip = string.IsNullOrEmpty(weeklyReset) ? "" : (" 重置" + weeklyReset);
                tooltip = string.Format("Gemini ({0})\n当前:{1}%{3}\n每周:{2}%{4}",
                    now, fiveHrRem.Value, weeklyRem.Value, fiveResetTip, weekResetTip);

                string fiveStatusReset = string.IsNullOrEmpty(fiveHrReset) ? "" : ("(" + fiveHrReset + ")");
                string weekStatusReset = string.IsNullOrEmpty(weeklyReset) ? "" : ("(" + weeklyReset + ")");
                statusBarText = string.Format("{0} | 当前 {1}%{3} | 每周 {2}%{4}",
                    now, fiveHrRem.Value, weeklyRem.Value, fiveStatusReset, weekStatusReset);
            }
            else
            {
                int remVal = fiveHrRem.HasValue ? fiveHrRem.Value : (weeklyRem.HasValue ? weeklyRem.Value : 0);
                int usedVal = 100 - remVal;
                string singleReset = !string.IsNullOrEmpty(fiveHrReset) ? fiveHrReset : weeklyReset;
                string resetTip = string.IsNullOrEmpty(singleReset) ? "" : (" 重置" + singleReset);
                displayRem = remVal;
                tooltip = string.Format("Gemini 余量 ({0})\n当前:{1}%{3} (已用{2}%)",
                    now, remVal, usedVal, resetTip);
                statusBarText = string.Format("刷新于 {0} | 当前余量 {1}%{2}",
                    now, remVal, resetTip);
            }

            Color badgeColor = GetColorByRemaining(displayRem);
            UpdateTray(displayRem.ToString(), badgeColor, tooltip, statusBarText);
        }

        private static int ClampPercent(int v)
        {
            if (v < 0) return 0;
            if (v > 100) return 100;
            return v;
        }

        private static Color GetColorByRemaining(int rem)
        {
            if (rem >= 50) return Color.FromArgb(24, 128, 56);
            if (rem >= 20) return Color.FromArgb(227, 116, 0);
            return Color.FromArgb(217, 48, 37);
        }

        private void UpdateTray(string badgeText, Color bgColor, string tooltip, string statusText)
        {
            if (_notifyIcon != null)
            {
                Icon newIcon = CreateBadgeIcon(badgeText, bgColor);
                Icon oldIcon = _notifyIcon.Icon;
                _notifyIcon.Icon = newIcon;
                if (oldIcon != null)
                {
                    oldIcon.Dispose();
                }

                if (tooltip != null && tooltip.Length > 63)
                {
                    tooltip = tooltip.Substring(0, 63);
                }
                _notifyIcon.Text = tooltip ?? "Gemini 余量";
            }

            if (_statusLabel != null)
            {
                _statusLabel.Text = statusText;
            }
        }

        private Icon CreateBadgeIcon(string text, Color bgColor)
        {
            int size = 64;
            using (Bitmap bmp = new Bitmap(size, size))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // 铺满整个托盘图标画布并使用更紧凑的圆角，让图标在任务栏中视觉面积最大化
                using (GraphicsPath bgPath = CreateRoundedRectPath(new Rectangle(0, 0, size, size), 8))
                using (SolidBrush bgBrush = new SolidBrush(bgColor))
                {
                    g.FillPath(bgBrush, bgPath);
                }

                if (!string.IsNullOrEmpty(text))
                {
                    bool hasNonAscii = false;
                    for (int i = 0; i < text.Length; i++)
                    {
                        if (text[i] > 127)
                        {
                            hasNonAscii = true;
                            break;
                        }
                    }

                    using (GraphicsPath textPath = new GraphicsPath())
                    using (FontFamily family = new FontFamily(hasNonAscii ? "Microsoft YaHei UI" : "Segoe UI"))
                    using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                    {
                        sf.FormatFlags |= StringFormatFlags.NoWrap;
                        textPath.AddString(text, family, (int)FontStyle.Bold, 58F, PointF.Empty, sf);

                        RectangleF bounds = textPath.GetBounds();
                        if (bounds.Width > 0 && bounds.Height > 0)
                        {
                            float maxW = text.Length >= 3 ? (size - 4F) : (size - 6F);
                            float maxH = size - 10F;

                            float scaleX = Math.Min(1.0F, maxW / bounds.Width);
                            float scaleY = Math.Min(1.0F, maxH / bounds.Height);

                            if (text.Length >= 3)
                            {
                                // 3位数字（如 100）允许适度纵向拉伸，保持数字饱满清晰
                                scaleY = Math.Min(scaleY, scaleX * 1.28F);
                            }
                            else
                            {
                                float uniform = Math.Min(scaleX, scaleY);
                                scaleX = uniform;
                                scaleY = uniform;
                            }

                            using (Matrix m = new Matrix())
                            {
                                m.Translate(-bounds.Left - bounds.Width / 2F, -bounds.Top - bounds.Height / 2F);
                                m.Scale(scaleX, scaleY, MatrixOrder.Append);
                                m.Translate(size / 2F, size / 2F, MatrixOrder.Append);
                                textPath.Transform(m);
                            }

                            using (SolidBrush textBrush = new SolidBrush(Color.White))
                            {
                                g.FillPath(textBrush, textPath);
                            }
                        }
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
        }

        private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
        {
            int d = radius * 2;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void SetRefreshInterval(int minutes)
        {
            _refreshMinutes = minutes;
            _refreshTimer.Interval = _refreshMinutes * 60 * 1000;
            for (int i = 0; i < _intervalMenu.DropDownItems.Count; i++)
            {
                ToolStripMenuItem item = _intervalMenu.DropDownItems[i] as ToolStripMenuItem;
                if (item != null && item.Tag is int)
                {
                    item.Checked = ((int)item.Tag == minutes);
                }
            }
        }

        private bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(APP_NAME);
                    return val != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private void SetAutoStart(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        string exePath = Application.ExecutablePath;
                        key.SetValue(APP_NAME, string.Format("\"{0}\" --minimized", exePath));
                    }
                    else
                    {
                        key.DeleteValue(APP_NAME, false);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("设置开机自启失败：" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ShowMainWindow()
        {
            this.Show();
            if (this.WindowState == FormWindowState.Minimized)
            {
                this.WindowState = FormWindowState.Normal;
            }
            this.Activate();
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_isQuitting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                if (!_shownBalloonOnce && _notifyIcon != null)
                {
                    _shownBalloonOnce = true;
                    _notifyIcon.ShowBalloonTip(2500, "Gemini 使用余量监控",
                        "程序已隐藏到任务栏托盘并在后台定时刷新，双击图标可重新打开。", ToolTipIcon.Info);
                }
            }
        }

        private void QuitApp()
        {
            _isQuitting = true;
            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
                _refreshTimer.Dispose();
            }
            if (_updateTimer != null)
            {
                _updateTimer.Stop();
                _updateTimer.Dispose();
            }
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            Application.Exit();
        }

        private async void CheckForUpdatesAsync(bool manual)
        {
            if (_isCheckingUpdate || _isQuitting)
            {
                if (manual)
                {
                    MessageBox.Show("正在检查更新，请稍候...", "检查更新",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            _isCheckingUpdate = true;
            try
            {
                ReleaseInfo latest = await OtaUpdater.CheckLatestReleaseAsync(APP_VERSION);
                if (_isQuitting) return;

                if (latest == null)
                {
                    if (manual)
                    {
                        MessageBox.Show("检查更新失败：无法连接到 GitHub / GitCode / Gitee，请检查网络后重试。",
                            "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }

                if (OtaUpdater.IsNewerVersion(latest.TagName, APP_VERSION))
                {
                    _pendingRelease = latest;
                    if (_checkUpdateItem != null)
                    {
                        _checkUpdateItem.Text = string.Format("发现新版本 {0}（点击升级）", latest.TagName);
                        _checkUpdateItem.Font = new Font(_checkUpdateItem.Font, FontStyle.Bold);
                    }

                    if (manual)
                    {
                        OpenUpdateDialog(latest);
                    }
                    else if (!string.Equals(_notifiedVersion, latest.TagName, StringComparison.OrdinalIgnoreCase))
                    {
                        _notifiedVersion = latest.TagName;
                        if (_notifyIcon != null)
                        {
                            _notifyIcon.ShowBalloonTip(
                                6000,
                                string.Format("发现新版本 {0}", latest.TagName),
                                "点击此提示或右键托盘菜单“检查更新”，自动多平台测速下载并升级。",
                                ToolTipIcon.Info);
                        }
                    }
                }
                else
                {
                    _pendingRelease = null;
                    if (_checkUpdateItem != null)
                    {
                        _checkUpdateItem.Text = "检查更新";
                        _checkUpdateItem.Font = new Font(_checkUpdateItem.Font, FontStyle.Regular);
                    }
                    if (manual)
                    {
                        MessageBox.Show(
                            string.Format("当前已是最新版本 ({0})。", APP_VERSION),
                            "检查更新",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                }
            }
            catch (Exception ex)
            {
                if (manual)
                {
                    MessageBox.Show("检查更新时发生异常：\n" + ex.Message, "检查更新",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _isCheckingUpdate = false;
            }
        }

        private void OpenUpdateDialog(ReleaseInfo release)
        {
            using (UpdateDialogForm dlg = new UpdateDialogForm(APP_VERSION, release))
            {
                if (dlg.ShowDialog(this.Visible ? this : null) == DialogResult.OK &&
                    !string.IsNullOrEmpty(dlg.DownloadedExePath) &&
                    File.Exists(dlg.DownloadedExePath))
                {
                    LaunchUpdatedExecutable(dlg.DownloadedExePath);
                }
            }
        }

        private void LaunchUpdatedExecutable(string newExePath)
        {
            try
            {
                // 若已开启开机自启，自动将注册表路径更新为新版 exe
                if (IsAutoStartEnabled())
                {
                    try
                    {
                        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RUN_REG_PATH, true))
                        {
                            if (key != null)
                            {
                                key.SetValue(APP_NAME, string.Format("\"{0}\" --minimized", newExePath));
                            }
                        }
                    }
                    catch { }
                }

                // 释放单实例锁后再启动新版本，避免弹窗提示“已在运行”
                Program.ReleaseSingleInstanceMutex();

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = newExePath;
                psi.WorkingDirectory = Path.GetDirectoryName(newExePath);
                if (!this.Visible)
                {
                    psi.Arguments = "--minimized";
                }
                psi.UseShellExecute = true;
                Process.Start(psi);

                QuitApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动新版本失败：\n" + ex.Message + "\n\n新版本已下载至：\n" + newExePath,
                    "升级失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    public class DownloadCandidate
    {
        public string Platform;
        public string Url;
        public bool Success;
        public double SpeedKBps;
        public long ElapsedMs;
        public string Error;
    }

    public class ReleaseInfo
    {
        public string TagName;
        public string Notes;
        public string AssetFileName;
        public List<DownloadCandidate> Candidates = new List<DownloadCandidate>();
    }

    public static class OtaUpdater
    {
        private const string OWNER = "boyazz";
        private const string REPO = "GeminiUsageTray";
        private const string UA = "GeminiUsageTray-OTA/1.1";

        private static readonly string GITHUB_API = "https://" + "api.github.com/repos/" + OWNER + "/" + REPO + "/releases/latest";
        private static readonly string GITCODE_API = "https://" + "api.gitcode.com/api/v5/repos/" + OWNER + "/" + REPO + "/releases/latest";
        private static readonly string GITEE_API = "https://" + "gitee.com/api/v5/repos/" + OWNER + "/" + REPO + "/releases/latest";

        public static Version ParseVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return new Version(0, 0, 0);
            string s = tag.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(1);
            }
            int dash = s.IndexOf('-');
            if (dash > 0) s = s.Substring(0, dash);
            Version v;
            if (Version.TryParse(s, out v)) return v;
            return new Version(0, 0, 0);
        }

        public static bool IsNewerVersion(string remoteTag, string currentTag)
        {
            return ParseVersion(remoteTag) > ParseVersion(currentTag);
        }

        public static async Task<ReleaseInfo> CheckLatestReleaseAsync(string currentVersion)
        {
            var t1 = FetchPlatformReleaseAsync("GitHub", GITHUB_API);
            var t2 = FetchPlatformReleaseAsync("GitCode", GITCODE_API);
            var t3 = FetchPlatformReleaseAsync("Gitee", GITEE_API);

            ReleaseInfo[] results = await Task.WhenAll(t1, t2, t3);

            ReleaseInfo best = null;
            Version bestVer = new Version(0, 0, 0);

            for (int i = 0; i < results.Length; i++)
            {
                ReleaseInfo info = results[i];
                if (info == null || string.IsNullOrEmpty(info.TagName)) continue;
                Version v = ParseVersion(info.TagName);
                if (best == null || v > bestVer)
                {
                    best = info;
                    bestVer = v;
                }
            }

            if (best == null) return null;

            string tag = best.TagName;
            string exeName = string.IsNullOrEmpty(best.AssetFileName)
                ? string.Format("GeminiUsageTray-{0}.exe", tag)
                : best.AssetFileName;

            var merged = new ReleaseInfo
            {
                TagName = tag,
                Notes = best.Notes,
                AssetFileName = exeName
            };

            var seenPlatforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 先收集各平台 API 返回的匹配版本直链
            for (int i = 0; i < results.Length; i++)
            {
                ReleaseInfo info = results[i];
                if (info == null || ParseVersion(info.TagName) != bestVer) continue;
                if (string.IsNullOrWhiteSpace(merged.Notes) && !string.IsNullOrWhiteSpace(info.Notes))
                {
                    merged.Notes = info.Notes;
                }
                for (int j = 0; j < info.Candidates.Count; j++)
                {
                    DownloadCandidate c = info.Candidates[j];
                    if (seenPlatforms.Add(c.Platform))
                    {
                        merged.Candidates.Add(c);
                    }
                }
            }

            // 补齐未在 API 返回中的平台标准直链，供测速环节统一探测
            AddFallbackCandidate(merged, seenPlatforms, "GitHub",
                "https://" + "github.com/" + OWNER + "/" + REPO + "/releases/download/" + tag + "/" + exeName);
            AddFallbackCandidate(merged, seenPlatforms, "GitCode",
                "https://" + "gitcode.com/" + OWNER + "/" + REPO + "/releases/download/" + tag + "/" + exeName);
            AddFallbackCandidate(merged, seenPlatforms, "Gitee",
                "https://" + "gitee.com/" + OWNER + "/" + REPO + "/releases/download/" + tag + "/" + exeName);

            return merged;
        }

        private static void AddFallbackCandidate(ReleaseInfo info, HashSet<string> seen, string platform, string url)
        {
            if (seen.Add(platform))
            {
                info.Candidates.Add(new DownloadCandidate
                {
                    Platform = platform,
                    Url = url
                });
            }
        }

        private static Task<ReleaseInfo> FetchPlatformReleaseAsync(string platform, string apiUrl)
        {
            return Task.Run(() =>
            {
                try
                {
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(apiUrl);
                    req.Method = "GET";
                    req.UserAgent = UA;
                    req.Accept = "application/json";
                    req.Timeout = 6000;
                    req.ReadWriteTimeout = 6000;

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream stream = resp.GetResponseStream())
                    using (StreamReader reader = new StreamReader(stream, System.Text.Encoding.UTF8))
                    {
                        string body = reader.ReadToEnd();
                        var serializer = new JavaScriptSerializer();
                        var obj = serializer.Deserialize<Dictionary<string, object>>(body);
                        if (obj == null || !obj.ContainsKey("tag_name")) return null;

                        string tag = Convert.ToString(obj["tag_name"]);
                        string notes = obj.ContainsKey("body") ? Convert.ToString(obj["body"]) : "";

                        var info = new ReleaseInfo
                        {
                            TagName = tag,
                            Notes = notes
                        };

                        if (obj.ContainsKey("assets"))
                        {
                            var assets = obj["assets"] as System.Collections.IList;
                            if (assets != null)
                            {
                                for (int i = 0; i < assets.Count; i++)
                                {
                                    var asset = assets[i] as Dictionary<string, object>;
                                    if (asset == null) continue;
                                    string name = asset.ContainsKey("name") ? Convert.ToString(asset["name"]) : "";
                                    string dlUrl = asset.ContainsKey("browser_download_url") ? Convert.ToString(asset["browser_download_url"]) : "";
                                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dlUrl))
                                    {
                                        info.AssetFileName = name;
                                        info.Candidates.Add(new DownloadCandidate
                                        {
                                            Platform = platform,
                                            Url = dlUrl
                                        });
                                        break;
                                    }
                                }
                            }
                        }

                        return info;
                    }
                }
                catch
                {
                    return null;
                }
            });
        }

        public static async Task<List<DownloadCandidate>> SpeedTestCandidatesAsync(List<DownloadCandidate> candidates)
        {
            var tasks = new List<Task<DownloadCandidate>>();
            for (int i = 0; i < candidates.Count; i++)
            {
                DownloadCandidate c = candidates[i];
                tasks.Add(ProbeCandidateAsync(c));
            }

            DownloadCandidate[] tested = await Task.WhenAll(tasks);
            var list = new List<DownloadCandidate>(tested);
            list.Sort((a, b) =>
            {
                if (a.Success && !b.Success) return -1;
                if (!a.Success && b.Success) return 1;
                if (!a.Success && !b.Success) return 0;
                // 吞吐速率高者优先，速率接近时耗时短者优先
                return b.SpeedKBps.CompareTo(a.SpeedKBps);
            });
            return list;
        }

        private static Task<DownloadCandidate> ProbeCandidateAsync(DownloadCandidate candidate)
        {
            return Task.Run(() =>
            {
                var result = new DownloadCandidate
                {
                    Platform = candidate.Platform,
                    Url = candidate.Url,
                    Success = false
                };

                const int probeBytes = 131072; // 128 KB 测速样本
                Stopwatch sw = Stopwatch.StartNew();
                HttpWebRequest req = null;
                try
                {
                    req = (HttpWebRequest)WebRequest.Create(candidate.Url);
                    req.Method = "GET";
                    req.UserAgent = UA;
                    req.AllowAutoRedirect = true;
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;
                    req.AddRange(0, probeBytes - 1);

                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream stream = resp.GetResponseStream())
                    {
                        byte[] buf = new byte[16384];
                        int totalRead = 0;
                        bool checkedHeader = false;
                        while (totalRead < probeBytes)
                        {
                            int toRead = Math.Min(buf.Length, probeBytes - totalRead);
                            int n = stream.Read(buf, 0, toRead);
                            if (n <= 0) break;

                            if (!checkedHeader)
                            {
                                checkedHeader = true;
                                // 校验 PE 可执行文件头 "MZ"，过滤掉网页报错或登录页
                                if (n < 2 || buf[0] != 0x4D || buf[1] != 0x5A)
                                {
                                    result.Error = "非有效安装包";
                                    return result;
                                }
                            }
                            totalRead += n;
                        }

                        sw.Stop();
                        if (totalRead < 1024)
                        {
                            result.Error = "响应数据过小";
                            return result;
                        }

                        double secs = Math.Max(0.05, sw.Elapsed.TotalSeconds);
                        result.Success = true;
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        result.SpeedKBps = (totalRead / 1024.0) / secs;
                    }
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                }
                finally
                {
                    if (req != null)
                    {
                        try { req.Abort(); } catch { }
                    }
                }

                return result;
            });
        }

        public static Task<string> DownloadFileAsync(string url, string targetFileName, Action<int, string> onProgress, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                string targetDir = Path.GetDirectoryName(Application.ExecutablePath);
                if (!IsDirectoryWritable(targetDir))
                {
                    targetDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GeminiUsageTray", "updates");
                    Directory.CreateDirectory(targetDir);
                }

                string finalPath = Path.Combine(targetDir, targetFileName);
                string tempPath = finalPath + ".downloading";

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = UA;
                req.AllowAutoRedirect = true;
                req.Timeout = 15000;
                req.ReadWriteTimeout = 20000;

                try
                {
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (Stream stream = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        long totalBytes = resp.ContentLength;
                        byte[] buf = new byte[32768];
                        long received = 0;
                        bool checkedHeader = false;
                        Stopwatch sw = Stopwatch.StartNew();

                        int n;
                        while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();

                            if (!checkedHeader)
                            {
                                checkedHeader = true;
                                if (n < 2 || buf[0] != 0x4D || buf[1] != 0x5A)
                                {
                                    throw new InvalidDataException("下载的文件不是有效的 Windows 可执行程序。");
                                }
                            }

                            fs.Write(buf, 0, n);
                            received += n;

                            if (onProgress != null)
                            {
                                int pct = totalBytes > 0 ? (int)Math.Min(100, (received * 100L) / totalBytes) : 50;
                                double kbPerSec = (received / 1024.0) / Math.Max(0.1, sw.Elapsed.TotalSeconds);
                                string msg = totalBytes > 0
                                    ? string.Format("正在下载：{0}% ({1:F0} / {2:F0} KB，{3:F0} KB/s)",
                                        pct, received / 1024.0, totalBytes / 1024.0, kbPerSec)
                                    : string.Format("正在下载：{0:F0} KB ({1:F0} KB/s)",
                                        received / 1024.0, kbPerSec);
                                onProgress(pct, msg);
                            }
                        }

                        if (received < 100 * 1024)
                        {
                            throw new InvalidDataException("下载文件不完整，请重试。");
                        }
                    }

                    if (File.Exists(finalPath))
                    {
                        try { File.Delete(finalPath); } catch { }
                    }
                    File.Move(tempPath, finalPath);
                    return finalPath;
                }
                catch
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                    throw;
                }
            }, ct);
        }

        private static bool IsDirectoryWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".write_test_" + Guid.NewGuid().ToString("N") + ".tmp");
                using (FileStream fs = File.Create(probe)) { }
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public class UpdateDialogForm : Form
    {
        private readonly string _currentVersion;
        private readonly ReleaseInfo _release;

        private Label _titleLabel;
        private TextBox _notesBox;
        private ListView _speedList;
        private ProgressBar _progressBar;
        private Label _statusLabel;
        private Button _btnUpgrade;
        private Button _btnRetest;
        private Button _btnCancel;

        private List<DownloadCandidate> _testedCandidates = new List<DownloadCandidate>();
        private DownloadCandidate _fastest = null;
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private bool _isDownloading = false;

        public string DownloadedExePath { get; private set; }

        public UpdateDialogForm(string currentVersion, ReleaseInfo release)
        {
            _currentVersion = currentVersion;
            _release = release;
            InitializeUI();
            this.Shown += delegate { RunSpeedTestAsync(); };
            this.FormClosing += delegate
            {
                try { _cts.Cancel(); } catch { }
            };
        }

        private void InitializeUI()
        {
            this.Text = "发现新版本 - OTA 在线升级";
            this.Size = new Size(500, 440);
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular);

            _titleLabel = new Label();
            _titleLabel.Text = string.Format("检测到新版本：{0}  →  {1}", _currentVersion, _release.TagName);
            _titleLabel.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
            _titleLabel.ForeColor = Color.FromArgb(24, 128, 56);
            _titleLabel.Location = new Point(16, 14);
            _titleLabel.Size = new Size(450, 24);

            Label lblNotes = new Label();
            lblNotes.Text = "更新说明：";
            lblNotes.Location = new Point(16, 44);
            lblNotes.Size = new Size(100, 20);

            _notesBox = new TextBox();
            _notesBox.Multiline = true;
            _notesBox.ReadOnly = true;
            _notesBox.ScrollBars = ScrollBars.Vertical;
            _notesBox.BackColor = Color.White;
            _notesBox.Location = new Point(16, 66);
            _notesBox.Size = new Size(452, 110);
            string normalizedNotes = (_release.Notes ?? "无更新说明").Replace("\r\n", "\n").Replace("\n", "\r\n");
            _notesBox.Text = normalizedNotes;

            Label lblSpeed = new Label();
            lblSpeed.Text = "各平台下载节点测速：";
            lblSpeed.Location = new Point(16, 184);
            lblSpeed.Size = new Size(200, 20);

            _speedList = new ListView();
            _speedList.View = View.Details;
            _speedList.FullRowSelect = true;
            _speedList.GridLines = true;
            _speedList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            _speedList.Location = new Point(16, 206);
            _speedList.Size = new Size(452, 92);
            _speedList.Columns.Add("平台", 90);
            _speedList.Columns.Add("下载速度", 110);
            _speedList.Columns.Add("延迟耗时", 90);
            _speedList.Columns.Add("状态", 150);

            _progressBar = new ProgressBar();
            _progressBar.Location = new Point(16, 308);
            _progressBar.Size = new Size(452, 18);
            _progressBar.Style = ProgressBarStyle.Marquee;

            _statusLabel = new Label();
            _statusLabel.Text = "正在并发测试 GitHub / GitCode / Gitee 下载速度...";
            _statusLabel.ForeColor = Color.FromArgb(60, 64, 67);
            _statusLabel.Location = new Point(16, 332);
            _statusLabel.Size = new Size(452, 20);

            _btnRetest = new Button();
            _btnRetest.Text = "重新测速";
            _btnRetest.Location = new Point(16, 360);
            _btnRetest.Size = new Size(88, 30);
            _btnRetest.Enabled = false;
            _btnRetest.Click += delegate { RunSpeedTestAsync(); };

            _btnUpgrade = new Button();
            _btnUpgrade.Text = "使用最快节点升级";
            _btnUpgrade.Location = new Point(220, 360);
            _btnUpgrade.Size = new Size(156, 30);
            _btnUpgrade.Enabled = false;
            _btnUpgrade.Click += delegate { StartDownloadAndUpgradeAsync(); };

            _btnCancel = new Button();
            _btnCancel.Text = "稍后再说";
            _btnCancel.Location = new Point(384, 360);
            _btnCancel.Size = new Size(84, 30);
            _btnCancel.Click += delegate
            {
                try { _cts.Cancel(); } catch { }
                this.DialogResult = DialogResult.Cancel;
                this.Close();
            };

            this.Controls.Add(_titleLabel);
            this.Controls.Add(lblNotes);
            this.Controls.Add(_notesBox);
            this.Controls.Add(lblSpeed);
            this.Controls.Add(_speedList);
            this.Controls.Add(_progressBar);
            this.Controls.Add(_statusLabel);
            this.Controls.Add(_btnRetest);
            this.Controls.Add(_btnUpgrade);
            this.Controls.Add(_btnCancel);
        }

        private async void RunSpeedTestAsync()
        {
            if (_isDownloading) return;

            _btnUpgrade.Enabled = false;
            _btnRetest.Enabled = false;
            _progressBar.Style = ProgressBarStyle.Marquee;
            _statusLabel.Text = "正在并发测试各平台节点下载速度...";

            _speedList.Items.Clear();
            for (int i = 0; i < _release.Candidates.Count; i++)
            {
                var item = new ListViewItem(_release.Candidates[i].Platform);
                item.SubItems.Add("测速中...");
                item.SubItems.Add("--");
                item.SubItems.Add("探测中");
                _speedList.Items.Add(item);
            }

            _testedCandidates = await OtaUpdater.SpeedTestCandidatesAsync(_release.Candidates);
            if (this.IsDisposed) return;

            _speedList.Items.Clear();
            _fastest = null;

            for (int i = 0; i < _testedCandidates.Count; i++)
            {
                DownloadCandidate c = _testedCandidates[i];
                var item = new ListViewItem(c.Platform);
                if (c.Success)
                {
                    bool isFirst = (_fastest == null);
                    if (isFirst) _fastest = c;
                    item.SubItems.Add(string.Format("{0:F0} KB/s", c.SpeedKBps));
                    item.SubItems.Add(string.Format("{0} ms", c.ElapsedMs));
                    item.SubItems.Add(isFirst ? "最快节点（推荐）" : "可用");
                    if (isFirst)
                    {
                        item.ForeColor = Color.FromArgb(24, 128, 56);
                        item.Font = new Font(_speedList.Font, FontStyle.Bold);
                    }
                }
                else
                {
                    item.SubItems.Add("--");
                    item.SubItems.Add("--");
                    item.SubItems.Add("不可用");
                    item.ForeColor = Color.Gray;
                }
                _speedList.Items.Add(item);
            }

            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;
            _btnRetest.Enabled = true;

            if (_fastest != null)
            {
                _statusLabel.Text = string.Format("测速完成：最快节点为 {0}（约 {1:F0} KB/s）", _fastest.Platform, _fastest.SpeedKBps);
                _btnUpgrade.Text = string.Format("从 {0} 下载并升级", _fastest.Platform);
                _btnUpgrade.Enabled = true;
            }
            else
            {
                _statusLabel.Text = "所有节点均测速失败，请检查网络后点击“重新测速”。";
                _btnUpgrade.Text = "暂无可用节点";
                _btnUpgrade.Enabled = false;
            }
        }

        private async void StartDownloadAndUpgradeAsync()
        {
            if (_isDownloading || _fastest == null) return;

            _isDownloading = true;
            _btnUpgrade.Enabled = false;
            _btnRetest.Enabled = false;
            _btnCancel.Text = "取消下载";
            _progressBar.Style = ProgressBarStyle.Continuous;
            _progressBar.Value = 0;
            _statusLabel.Text = string.Format("正在从 {0} 下载 {1}...", _fastest.Platform, _release.AssetFileName);

            try
            {
                string savedPath = await OtaUpdater.DownloadFileAsync(
                    _fastest.Url,
                    _release.AssetFileName,
                    (pct, msg) =>
                    {
                        if (!this.IsDisposed && this.IsHandleCreated)
                        {
                            try
                            {
                                this.BeginInvoke(new Action(() =>
                                {
                                    if (!this.IsDisposed)
                                    {
                                        _progressBar.Value = Math.Max(0, Math.Min(100, pct));
                                        _statusLabel.Text = msg;
                                    }
                                }));
                            }
                            catch { }
                        }
                    },
                    _cts.Token);

                DownloadedExePath = savedPath;
                _progressBar.Value = 100;
                _statusLabel.Text = "下载完成，正在启动新版本...";
                this.DialogResult = DialogResult.OK;
                this.Close();
            }
            catch (OperationCanceledException)
            {
                _isDownloading = false;
                _statusLabel.Text = "已取消下载。";
            }
            catch (Exception ex)
            {
                _isDownloading = false;
                _btnUpgrade.Enabled = true;
                _btnRetest.Enabled = true;
                _btnCancel.Text = "稍后再说";
                _statusLabel.Text = "下载失败：" + ex.Message;
                MessageBox.Show("下载新版本失败：\n" + ex.Message, "下载失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
