using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PdfPresenterHost;

/* Profile：ブラウザのユーザー（"" はいつものユーザー）。ユーザーごとにログイン情報が分かれる */
public sealed record TabSpec(string Id, string Url, int Nav, string Profile = "");

/* 正面モニタの操作窓。中身は今までどおり pdf-present.html。
   ページから {t:"web"} で「舞台の位置」「タブ構成」「ブラウザを前に出すか」が届き、
   それに合わせてブラウザ窓を舞台の真上へ重ねる、または画面外へ退避させる。 */
sealed class OperatorForm : Form
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly BrowserForm browser = new();
    readonly System.Windows.Forms.Timer tick = new() { Interval = 30 };
    DisplayHost? display;

    RectangleF stageCss;          // 舞台の位置（ページ内の CSS px）
    double dpr = 1;
    bool webOn, webShow;

    bool cursorInside, lastDrag;
    Point lastCursor;
    long lastCursorSentAt;

    bool fullscreen;
    FormWindowState stateBeforeFullscreen;

    public OperatorForm()
    {
        Text = "PDF Presenter";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen!.WorkingArea;
        if (HostEnv.Windowed) { var wa = Screen.PrimaryScreen!.WorkingArea; Bounds = new Rectangle(wa.Left + 20, wa.Top + 20, Math.Min(1500, wa.Width - 40), Math.Min(900, wa.Height - 40)); }
        else WindowState = FormWindowState.Maximized;
        BackColor = Color.FromArgb(17, 17, 17);
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);

        /* サーバーのコンソールは出さないので、iPad 用の URL はタイトルに出しておく */
        ShowRemoteUrl();
        ServerLauncher.RemoteUrlChanged += () => { if (IsHandleCreated) BeginInvoke(ShowRemoteUrl); };

        Move += (_, _) => PlaceBrowser();
        Resize += (_, _) => PlaceBrowser();
        tick.Tick += (_, _) => ForwardCursor();
    }

    void ShowRemoteUrl() =>
        Text = ServerLauncher.RemoteUrl == "" ? "PDF Presenter" : "PDF Presenter　　iPad: " + ServerLauncher.RemoteUrl;

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ShowRemoteUrl();
        try
        {
            var env = await HostEnv.GetAsync();
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            core.WebMessageReceived += OnWebMessage;
            core.ContainsFullScreenElementChanged += (_, _) => SetFullscreen(core.ContainsFullScreenElement);

            Log.Write("操作画面 WebView2 準備完了");
            browser.Init(this, env, Post);
            display = new DisplayHost(browser);
            await display.StartAsync(env);
            Log.Write("表示窓 準備完了");

            core.Navigate(HostEnv.Origin + "/pdf-present.html?host=1");
            tick.Start();
        }
        catch (Exception ex)
        {
            Log.Write("起動失敗: " + ex);
            MessageBox.Show(this, "起動に失敗しました。\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Log.Write("操作窓を閉じた: " + e.CloseReason);
        tick.Stop();
        display?.Close();
        base.OnFormClosed(e);
    }

    void Post(object message)
    {
        if (IsDisposed || web.CoreWebView2 == null) return;
        web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement m;
        try { m = JsonDocument.Parse(e.WebMessageAsJson).RootElement; } catch { return; }
        string type = Str(m, "t");
        if (type == "hostGo") { browser.GoHistory(Str(m, "id"), (int)Num(m, "dir")); return; }
        if (type == "ink") { browser.SetInk(Str(m, "dataURL")); return; }
        if (type == "log") { var text = Str(m, "text"); Log.Write("[画面] " + (text.Length > 500 ? text[..500] : text)); return; }
        if (type != "web") return;

        bool wasOn = webOn;
        webOn = Bool(m, "on");
        bool show = webOn && Bool(m, "show");
        if (wasOn != webOn || show != webShow)
            Log.Write($"ブラウザ on={webOn} show={show} mode={Str(m, "mode")} 覆い={Str(m, "cover")}");
        if (m.TryGetProperty("rect", out var r))
            stageCss = new RectangleF((float)Num(r, "x"), (float)Num(r, "y"), (float)Num(r, "w"), (float)Num(r, "h"));
        dpr = Num(m, "dpr", 1);

        var tabs = new List<TabSpec>();
        if (m.TryGetProperty("tabs", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var t in list.EnumerateArray())
                tabs.Add(new TabSpec(Str(t, "id"), Str(t, "url"), (int)Num(t, "nav"), Str(t, "profile")));
        WebSplit? split = m.TryGetProperty("split", out var sp) && sp.ValueKind == JsonValueKind.Object
            ? new WebSplit(Str(sp, "a"), Str(sp, "b"), Num(sp, "ratio", .5)) : null;
        browser.Sync(tabs, Str(m, "active"), webOn, split);

        _ = SetShowAsync(show, Bool(m, "drag"));
    }

    async Task SetShowAsync(bool show, bool quick)
    {
        /* 書き込みへ切り替える直前の見た目を撮って、操作画面の舞台に敷いておく。
           タブ・リンクのドラッグで退避する時は撮らずにすぐ退く（ドロップを舞台で受けるため） */
        /* ブラウザを使い終えた（スライドに戻った）時は撮らない。中身はもう隠れていて撮れず、待ち続けてしまう */
        if (webShow && !show) { webShow = false; if (!quick && webOn) await browser.SnapshotShownAsync(); }
        webShow = show;
        PlaceBrowser();
    }

    void PlaceBrowser()
    {
        if (!IsHandleCreated || !web.IsHandleCreated) return;
        if (!webOn || stageCss.Width < 2 || stageCss.Height < 2) { browser.Retire(); return; }
        var origin = web.PointToScreen(Point.Empty);
        var rect = new Rectangle(
            origin.X + (int)Math.Round(stageCss.X * dpr),
            origin.Y + (int)Math.Round(stageCss.Y * dpr),
            (int)Math.Round(stageCss.Width * dpr),
            (int)Math.Round(stageCss.Height * dpr));
        if (webShow) browser.ShowAt(rect);
        else browser.Park(rect.Size, Screen.FromControl(this));
    }

    /* ブラウザ窓の上のマウスはページに届かないので、ここで拾って受講者画面のポインタへ回す。
       DWM の複製には OS のカーソルが写らないため、これが無いと指している場所が伝わらない。 */
    void ForwardCursor()
    {
        var p = Cursor.Position;
        bool inside = webOn && webShow && browser.Visible && browser.Bounds.Contains(p);
        if (!inside)
        {
            if (cursorInside) { cursorInside = false; Post(new { t = "hostCursor", visible = false }); }
            return;
        }
        bool drag = (MouseButtons & MouseButtons.Left) != 0;
        long now = Environment.TickCount64;
        if (cursorInside && p == lastCursor && drag == lastDrag && now - lastCursorSentAt < 400) return;
        cursorInside = true; lastCursor = p; lastDrag = drag; lastCursorSentAt = now;
        var b = browser.Bounds;
        Post(new
        {
            t = "hostCursor",
            visible = true,
            x = (p.X - b.X) / (double)b.Width,
            y = (p.Y - b.Y) / (double)b.Height,
            dragging = drag,
        });
    }

    void SetFullscreen(bool on)
    {
        if (on == fullscreen) return;
        fullscreen = on;
        if (on)
        {
            stateBeforeFullscreen = WindowState;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal;
            Bounds = Screen.FromControl(this).Bounds;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = stateBeforeFullscreen;
        }
    }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static double Num(JsonElement e, string name, double fallback = 0) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
}
