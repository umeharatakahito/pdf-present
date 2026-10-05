using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PdfPresenterHost;

public readonly record struct WebSplit(string A, string B, double Ratio);

/* ブラウザモードのタブ群。枠なしの窓 1 枚にタブごとの WebView2 を重ね、アクティブなものだけ見せる。
   ・ページ操作／ポインタ中は操作窓の舞台の真上に置き、そのまま触れる
   ・書き込み中は同じ大きさのまま画面外へ退避する（隠すと描画が止まり、表示窓の複製も止まるため）
   ・2画面分割中は2つのタブを左右に並べて同時に見せる（表示窓はこの窓全体を写しているだけなので、
     分割の中身は何もしなくても DWM サムネイル経由でそのまま映る）
   表示窓はこの窓を DWM サムネイルで写している。 */
sealed class BrowserForm : Form
{
    const int DividerPx = 10;          // 操作画面の境界線（WEB_DIVIDER_W）と同じ幅

    sealed class Tab
    {
        public required WebView2 View;
        public string Url = "";          // 実際に表示中の URL
        public string Requested = "";    // 最後にこちらから開かせた URL
        public int Nav;
        public bool Ready;
        public string? Pending;
        public string Profile = "";      // ブラウザのユーザー。作った後は変えられないので、変わったら作り直す
    }

    readonly Dictionary<string, Tab> tabs = new();
    CoreWebView2Environment? env;
    Action<object>? post;
    string activeId = "";
    WebSplit? split;
    readonly InkOverlayForm ink = new();   // 書き込みをこの窓の上に重ねる透明な窓

    /* 分割の境界線。操作画面の境界線はこの窓の下に隠れるので、左右の枠のすき間（この窓の地肌）で直接つかむ */
    Rectangle dividerRect;

    /* 並び（分割・幅・大きさ）が変わったら、書き込み用の下絵を撮り直す。
       撮り直さないと、1画面の時に撮った横長の写真が細い枠に押し込まれ、縦に引き伸ばされて見える */
    readonly System.Windows.Forms.Timer resnap = new() { Interval = 600 };
    string layoutSig = "";
    bool dividerDrag, dividerMoved;
    int dividerStartX;
    double dividerStartRatio;

    public BrowserForm()
    {
        Text = "PDF Presenter Browser";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        Resize += (_, _) => Relayout();
        resnap.Tick += (_, _) => { resnap.Stop(); if (Visible) _ = SnapshotShownAsync(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_TOOLWINDOW; return cp; }
    }

    public void Init(Form owner, CoreWebView2Environment environment, Action<object> poster)
    {
        Owner = owner;
        env = environment;
        post = poster;
        _ = Handle;
        ink.Owner = this;
        _ = ink.Handle;   // 表示窓がサムネイル登録できるよう、見せる前に窓を作っておく
    }

    public void Sync(IReadOnlyList<TabSpec> specs, string active, bool on, WebSplit? splitState)
    {
        activeId = active;
        /* 境界線をドラッグしている間は、ページから遅れて届く古い比率で位置を戻さない */
        if (dividerDrag && split is { } cur && splitState is { } inc && inc.A == cur.A && inc.B == cur.B) splitState = cur;
        split = splitState;
        var ids = specs.Select(s => s.Id).ToHashSet();
        var profileOf = specs.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First().Profile ?? "");
        /* 閉じたタブと、ユーザーが変わったタブ（ログインの入れ物ごと作り直す）を片付ける */
        foreach (var id in tabs.Keys.Where(k => !ids.Contains(k) || tabs[k].Profile != profileOf[k]).ToList())
        {
            var gone = tabs[id];
            tabs.Remove(id);
            Controls.Remove(gone.View);
            gone.View.Dispose();
        }

        foreach (var s in specs)
        {
            if (string.IsNullOrEmpty(s.Id)) continue;
            string target = HostEnv.Absolute(s.Url);
            if (!tabs.TryGetValue(s.Id, out var tab))
            {
                tab = new Tab { View = new WebView2 { Dock = DockStyle.None, Visible = false }, Nav = s.Nav, Pending = target, Profile = s.Profile ?? "" };
                tabs[s.Id] = tab;
                Controls.Add(tab.View);
                _ = InitTabAsync(s.Id, tab);
                continue;
            }
            if (!tab.Ready) { tab.Pending = target; tab.Nav = s.Nav; continue; }

            if (s.Nav != tab.Nav)
            {
                tab.Nav = s.Nav;   // ↻ か URL 入力。同じ URL なら読み直し
                if (HostEnv.SameUrl(target, tab.Url)) tab.View.CoreWebView2.Reload();
                else Go(tab, target);
            }
            else if (!HostEnv.SameUrl(target, tab.Url) && !HostEnv.SameUrl(target, tab.Requested))
            {
                Go(tab, target);
            }
        }

        if (split is { } sp)
            foreach (var (id, t) in tabs) t.View.Visible = on && (id == sp.A || id == sp.B);
        else
            foreach (var (id, t) in tabs) t.View.Visible = on && id == activeId;
        Relayout();
    }

    /* 分割中は2つのタブのWebView2を左右へ並べる。単独表示なら窓いっぱいに1つだけ広げる。
       表示窓はこの窓全体をDWMでそのまま複製しているだけなので、ここでの配置がそのまま両画面に映る。 */
    void Relayout()
    {
        if (split is { } sp && tabs.TryGetValue(sp.A, out var ta) && tabs.TryGetValue(sp.B, out var tb))
        {
            int w = ClientSize.Width, h = ClientSize.Height;
            int aw = Math.Max(10, (int)Math.Round(w * sp.Ratio) - DividerPx / 2);
            int bw = Math.Max(10, w - aw - DividerPx);
            ta.View.Bounds = new Rectangle(0, 0, aw, h);
            tb.View.Bounds = new Rectangle(aw + DividerPx, 0, bw, h);
            dividerRect = new Rectangle(aw, 0, DividerPx, h);
        }
        else
        {
            dividerRect = Rectangle.Empty;
            if (tabs.TryGetValue(activeId, out var t))
                t.View.Bounds = new Rectangle(0, 0, ClientSize.Width, ClientSize.Height);
        }
        Invalidate();
        string sig = $"{split?.A}|{split?.B}|{split?.Ratio:F3}|{activeId}|{ClientSize.Width}x{ClientSize.Height}";
        if (sig != layoutSig) { layoutSig = sig; resnap.Stop(); resnap.Start(); }   // 並べ終えて描き直された頃に撮る
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (dividerRect.IsEmpty) return;
        using var back = new SolidBrush(Color.FromArgb(0xE5, 0xE7, 0xEB));
        e.Graphics.FillRectangle(back, dividerRect);
        using var line = new SolidBrush(dividerDrag ? Color.FromArgb(0x25, 0x63, 0xEB) : Color.FromArgb(0x9C, 0xA3, 0xAF));
        e.Graphics.FillRectangle(line, dividerRect.X + dividerRect.Width / 2 - 1, dividerRect.Y, 2, dividerRect.Height);
    }

    /* 境界線のドラッグ。ドラッグ中は青いガイドの線（別の小さな窓）だけを動かし、左右のブラウザの大きさは
       指を離した時に1回だけ変える。ドラッグ中に毎回2つのブラウザ（別のプログラム）の大きさを変え、ページとも
       やり取りしていたところ、画面が固まって異常終了したことがあったため。 */
    double dividerDragRatio;
    DividerGuide? guide;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || split is not { } sp || !dividerRect.Contains(e.Location)) return;
        dividerDrag = true; dividerMoved = false;
        dividerStartX = e.X; dividerStartRatio = dividerDragRatio = sp.Ratio;
        Capture = true;
        Invalidate();
        Log.Write($"境界線ドラッグ開始（ブラウザ窓） ratio={sp.Ratio:F3}");
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = split != null && (dividerDrag || dividerRect.Contains(e.Location)) ? Cursors.SizeWE : Cursors.Default;
        if (!dividerDrag || split is null || ClientSize.Width <= 0) return;
        int dx = e.X - dividerStartX;
        if (Math.Abs(dx) > 3) dividerMoved = true;
        if (!dividerMoved) return;
        dividerDragRatio = Math.Clamp(dividerStartRatio + dx / (double)ClientSize.Width, .15, .85);
        ShowGuide(dividerDragRatio);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        EndDividerDrag();
    }

    /* 指を離す前にマウスの捕捉が外れた（別の窓が前に出た等）時も、途中の状態で止まらないよう同じように終える */
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (dividerDrag && !Capture) EndDividerDrag();
    }

    void EndDividerDrag()
    {
        if (!dividerDrag) return;
        dividerDrag = false;
        if (Capture) Capture = false;
        guide?.Hide();
        Invalidate();
        if (!dividerMoved)
        {
            Log.Write("境界線クリック（分割解除）");
            post?.Invoke(new { t = "hostSplitClose" });   // 動かさずにクリック＝分割解除
            return;
        }
        if (split is { } sp)
        {
            split = sp with { Ratio = dividerDragRatio };
            Relayout();                                                      // ここで1回だけ並べ直す
            post?.Invoke(new { t = "hostSplitRatio", ratio = dividerDragRatio });
        }
        Log.Write($"境界線ドラッグ終了（ブラウザ窓） ratio={dividerDragRatio:F3}");
    }

    void ShowGuide(double ratio)
    {
        guide ??= new DividerGuide { Owner = this };
        int w = ClientSize.Width, h = ClientSize.Height;
        int aw = Math.Max(10, (int)Math.Round(w * ratio) - DividerPx / 2);
        var at = PointToScreen(new Point(aw + DividerPx / 2 - 2, 0));
        guide.Bounds = new Rectangle(at.X, at.Y, 4, h);
        if (!guide.Visible) guide.Show(this);
    }

    /* ドラッグ中の位置を示す青い線。操作は受けない（クリックも素通し） */
    sealed class DividerGuide : Form
    {
        public DividerGuide()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(37, 99, 235);
            Text = "PDF Presenter Divider";
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED;
                return cp;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetLayeredWindowAttributes(Handle, 0, 255, 2);   // LWA_ALPHA：不透明のまま、クリックだけ素通しにする
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetLayeredWindowAttributes(IntPtr hwnd, int crKey, byte bAlpha, int dwFlags);
    }

    async Task InitTabAsync(string id, Tab tab)
    {
        try
        {
            if (string.IsNullOrEmpty(tab.Profile)) await tab.View.EnsureCoreWebView2Async(env);
            else
            {
                /* ユーザーごとに別の WebView2 プロフィールを使う（Cookie・ログイン・履歴が分かれる） */
                var options = env!.CreateCoreWebView2ControllerOptions();
                options.ProfileName = "user-" + tab.Profile;
                await tab.View.EnsureCoreWebView2Async(env, options);
            }
        }
        catch { return; }   // 初期化中にタブが閉じられた
        if (!tabs.TryGetValue(id, out var still) || still != tab) return;

        var core = tab.View.CoreWebView2;
        core.SourceChanged += (_, _) =>
        {
            tab.Url = core.Source;
            post?.Invoke(new { t = "hostNav", id, url = HostEnv.Relative(core.Source) });
        };
        core.DocumentTitleChanged += (_, _) => post?.Invoke(new { t = "hostTitle", id, title = core.DocumentTitle });
        core.HistoryChanged += (_, _) => post?.Invoke(new { t = "hostHistory", id, back = core.CanGoBack, fwd = core.CanGoForward });
        core.NavigationCompleted += async (_, _) =>
        {
            await Task.Delay(400);        // 描き終わるのを少し待ってから、書き込み用の下絵を撮る
            await SnapshotAsync(id);
        };
        core.NewWindowRequested += (_, e) =>
        {
            /* 大きさ指定のある小窓（ログイン画面など）は本物のポップアップのまま開かせる。
               それ以外（target=_blank のリンク）は新しいタブとして開く */
            if (e.WindowFeatures.HasSize || e.WindowFeatures.HasPosition) return;
            e.Handled = true;
            post?.Invoke(new { t = "hostNewTab", url = HostEnv.Relative(e.Uri) });
        };

        /* 分割中、直接クリックした側にツールバー（URL欄・戻る進む）の対象を合わせる */
        tab.View.GotFocus += (_, _) => post?.Invoke(new { t = "hostFocus", id });

        tab.Ready = true;
        Go(tab, tab.Pending ?? "about:blank");
        tab.Pending = null;
    }

    static void Go(Tab tab, string url)
    {
        tab.Requested = url;
        try { tab.View.CoreWebView2.Navigate(url); }
        catch (ArgumentException) { tab.View.CoreWebView2.Navigate("about:blank"); }
    }

    public void GoHistory(string id, int dir)
    {
        if (!tabs.TryGetValue(id, out var tab) || !tab.Ready) return;
        var core = tab.View.CoreWebView2;
        if (dir < 0 && core.CanGoBack) core.GoBack();
        else if (dir > 0 && core.CanGoForward) core.GoForward();
    }

    /* 書き込みへ退避する直前に、今見えているタブぶんだけ下絵を撮る（分割中は両方） */
    public Task SnapshotShownAsync()
    {
        var shot = split is { } sp ? Task.WhenAll(SnapshotAsync(sp.A), SnapshotAsync(sp.B)) : SnapshotAsync(activeId);
        return Task.WhenAny(shot, Task.Delay(800));   // 撮れない時に窓の退避まで止めない
    }

    async Task SnapshotAsync(string id)
    {
        if (!tabs.TryGetValue(id, out var tab) || !tab.Ready) return;
        using var ms = new MemoryStream();
        try { await tab.View.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, ms); }
        catch { return; }
        post?.Invoke(new { t = "hostSnap", id, dataURL = "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray()) });
    }

    public void ShowAt(Rectangle rect)
    {
        if (Bounds != rect) Bounds = rect;
        if (!Visible) Show(Owner);
        ink.Follow(rect, true);
    }

    /* 操作画面の書き込み（ブラウザ窓が重なっている範囲の透明PNG）。空文字なら書き込みなし */
    public void SetInk(string dataUrl) => ink.SetImage(dataUrl);

    /* 同じ大きさのまま、操作モニタの隣で他のモニタと重ならない場所へ置く。
       隣接させるのは、窓の DPI が操作モニタと同じに保たれ、段組みが変わらないようにするため。 */
    public void Park(Size size, Screen near)
    {
        var b = near.Bounds;
        var candidates = new[]
        {
            new Rectangle(b.Right, b.Top, size.Width, size.Height),
            new Rectangle(b.Left - size.Width, b.Top, size.Width, size.Height),
            new Rectangle(b.Left, b.Bottom, size.Width, size.Height),
            new Rectangle(b.Left, b.Top - size.Height, size.Width, size.Height),
        };
        var spot = candidates.FirstOrDefault(c => Screen.AllScreens.All(s => !s.Bounds.IntersectsWith(c)));
        if (spot.IsEmpty) spot = new Rectangle(b.Right + 20000, b.Top, size.Width, size.Height);
        if (Bounds != spot) Bounds = spot;
        if (!Visible) Show(Owner);
        ink.Follow(Rectangle.Empty, false);   // 退避中は操作画面のキャンバスに書き込みが見えている
    }

    /* ブラウザモードを抜けた。隠して描画を止める（タブ自体は戻った時のために残す） */
    public void Retire()
    {
        ink.Follow(Rectangle.Empty, false);
        if (Visible) Hide();
    }
}
