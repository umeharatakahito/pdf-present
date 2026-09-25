using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PdfPresenterHost;

/* 隣のモニタ（Zoom で共有する画面）の表示窓。2 枚重ね。
   下：MirrorForm … 黒い下地。ブラウザモード中は舞台の位置にブラウザ窓の DWM サムネイルを出す
   上：OverlayForm … 背景透明の WebView2 で display.html を開く。PDF・白板は今までどおりここが描き、
                     ブラウザモード中は注釈・ポインタ・タイマーだけを描いて下の複製を透かす
   DWM サムネイルは必ず窓の中身より手前に出るので、注釈を重ねるには別窓が要る。 */
sealed class DisplayHost
{
    readonly BrowserForm browser;
    readonly MirrorForm mirror;
    readonly OverlayForm overlay;

    public DisplayHost(BrowserForm browser)
    {
        this.browser = browser;
        var screen = HostEnv.Windowed ? null : Screen.AllScreens.FirstOrDefault(s => !s.Primary);
        mirror = new MirrorForm(screen);
        overlay = new OverlayForm();
        mirror.Move += (_, _) => FitOverlay();
        mirror.Resize += (_, _) => FitOverlay();
        browser.SizeChanged += (_, _) => { if (lastOn) OnSurface(lastOn, lastDest); };   // 写す範囲も追従させる
    }

    public async Task StartAsync(CoreWebView2Environment env)
    {
        mirror.Show();
        overlay.Show(mirror);
        FitOverlay();
        await overlay.StartAsync(env, OnSurface);
    }

    public void Close()
    {
        if (!mirror.IsDisposed) mirror.Close();
    }

    void FitOverlay()
    {
        if (mirror.IsDisposed || overlay.IsDisposed) return;
        overlay.Bounds = mirror.RectangleToScreen(mirror.ClientRectangle);
    }

    bool lastOn;
    Rectangle lastDest;

    void OnSurface(bool on, Rectangle dest)
    {
        lastOn = on; lastDest = dest;
        mirror.SetThumbnail(browser.Handle, browser.ClientSize, on, dest);
    }
}

sealed class MirrorForm : Form
{
    IntPtr thumb;
    IntPtr thumbSource;

    public MirrorForm(Screen? screen)
    {
        Text = "PDF Presenter Display";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(17, 17, 17);
        if (screen != null)
        {
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen.Bounds;
        }
        else
        {
            /* モニタが 1 枚の時は確認用に普通の窓で出す */
            var wa = Screen.PrimaryScreen!.WorkingArea;
            ClientSize = new Size(Math.Min(1280, wa.Width / 2), Math.Min(720, wa.Height / 2));
            Location = new Point(wa.Right - Width - 20, wa.Bottom - Height - 20);
        }
    }

    public void SetThumbnail(IntPtr source, Size sourceSize, bool on, Rectangle dest)
    {
        if (IsDisposed) return;
        if (thumb != IntPtr.Zero && thumbSource != source)
        {
            Native.DwmUnregisterThumbnail(thumb);
            thumb = IntPtr.Zero;
        }
        if (thumb == IntPtr.Zero)
        {
            if (!on) return;
            int hr = Native.DwmRegisterThumbnail(Handle, source, out thumb);
            Log.Write($"DWMサムネイル登録 hr=0x{hr:X8}");
            if (hr != 0) { thumb = IntPtr.Zero; return; }
            thumbSource = source;
        }
        /* 描画先はこの窓の左上基準。枠付き（確認用）の時は枠の分だけずらす */
        var clientOrigin = PointToScreen(Point.Empty);
        dest.Offset(clientOrigin.X - Left, clientOrigin.Y - Top);
        var props = new Native.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = Native.DWM_TNP_VISIBLE | Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_RECTSOURCE | Native.DWM_TNP_OPACITY | Native.DWM_TNP_SOURCECLIENTAREAONLY,
            fVisible = on,
            opacity = 255,
            fSourceClientAreaOnly = false,
            rcSource = new Native.RECT(new Rectangle(Point.Empty, sourceSize)),   // 写す範囲を明示しないと画面上の位置の分だけずれて描かれる
            rcDestination = new Native.RECT(dest),
        };
        Native.DwmUpdateThumbnailProperties(thumb, ref props);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(thumb);
        thumb = IntPtr.Zero;
        base.OnFormClosed(e);
    }
}

sealed class OverlayForm : Form
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent };
    Action<bool, Rectangle>? onSurface;

    public OverlayForm()
    {
        Text = "PDF Presenter Display Overlay";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(web);
    }

    protected override bool ShowWithoutActivation => true;

    /* リダイレクト用ビットマップを持たない窓にすると、WebView2 の透明部分がそのまま下の窓へ抜ける */
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_NOREDIRECTIONBITMAP | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    public async Task StartAsync(CoreWebView2Environment env, Action<bool, Rectangle> surface)
    {
        onSurface = surface;
        Log.Write("表示窓 WebView2 初期化開始 " + Bounds);
        await web.EnsureCoreWebView2Async(env);
        Log.Write("表示窓 WebView2 初期化完了");
        web.CoreWebView2.WebMessageReceived += OnMessage;
        web.CoreWebView2.NavigationCompleted += (_, e) => Log.Write("表示窓 読込 " + e.IsSuccess + " " + e.WebErrorStatus);
        web.CoreWebView2.ProcessFailed += (_, e) => Log.Write("表示窓 プロセス異常 " + e.ProcessFailedKind);
        web.CoreWebView2.Navigate(HostEnv.Origin + "/display.html?host=1");
    }

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement m;
        try { m = JsonDocument.Parse(e.WebMessageAsJson).RootElement; } catch { return; }
        if (!m.TryGetProperty("t", out var t) || t.GetString() != "surface") return;
        bool on = m.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
        double dpr = m.TryGetProperty("dpr", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 1;
        var r = m.GetProperty("rect");
        var dest = new Rectangle(
            (int)Math.Round(r.GetProperty("x").GetDouble() * dpr),
            (int)Math.Round(r.GetProperty("y").GetDouble() * dpr),
            (int)Math.Round(r.GetProperty("w").GetDouble() * dpr),
            (int)Math.Round(r.GetProperty("h").GetDouble() * dpr));
        Log.Write($"surface on={on} dest={dest}");
        onSurface?.Invoke(on, dest);
    }
}
