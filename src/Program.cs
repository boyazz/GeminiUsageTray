using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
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
[assembly: AssemblyVersion("1.0.1.0")]
[assembly: AssemblyFileVersion("1.0.1.0")]
[assembly: AssemblyInformationalVersion("1.0.1")]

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
            bool createdNew;
            _mutex = new Mutex(true, "Local\\GeminiUsageTray_SingleInstance_Mutex", out createdNew);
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
            GC.KeepAlive(_mutex);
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
        private const string APP_VERSION = "v1.0.1";

        private WebView2 _webView;
        private NotifyIcon _notifyIcon;
        private ContextMenuStrip _trayMenu;
        private System.Windows.Forms.Timer _refreshTimer;
        private Label _statusLabel;
        private ToolStripMenuItem _autoStartItem;
        private ToolStripMenuItem _intervalMenu;

        private bool _isQuitting = false;
        private bool _isRefreshing = false;
        private bool _webViewReady = false;
        private bool _shownBalloonOnce = false;
        private bool _startMinimized = false;
        private int _refreshMinutes = 5;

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

            ToolStripMenuItem aboutItem = new ToolStripMenuItem(string.Format("关于 ({0})", APP_VERSION));
            aboutItem.Click += delegate
            {
                MessageBox.Show(
                    string.Format("Gemini 使用余量监控 (GeminiUsageTray)\n版本：{0}\n\n常驻 Windows 系统托盘，定时监控 Gemini 当前窗口与每周剩余额度及重置时间。", APP_VERSION),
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
            _trayMenu.Items.Add(aboutItem);
            _trayMenu.Items.Add(exitItem);

            _notifyIcon = new NotifyIcon();
            _notifyIcon.ContextMenuStrip = _trayMenu;
            _notifyIcon.Icon = CreateBadgeIcon("..", Color.FromArgb(95, 99, 104));
            _notifyIcon.Text = "Gemini 余量: 初始化中...";
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { ShowMainWindow(); };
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
                displayRem = Math.Min(fiveHrRem.Value, weeklyRem.Value);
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
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
            }
            Application.Exit();
        }
    }
}
