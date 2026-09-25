using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PdfPresenterHost;

/* 操作窓の書き込み（ペン・図形・文字）を、本物のブラウザ窓のさらに上へ重ねる透明な窓。
   ブラウザ窓は Windows の別の窓なので、ページの中のキャンバスはその下に隠れてしまう。
   受講者画面では書き込みが複製の上に出ているので、ここで操作画面にも同じ書き込みを出して見た目を揃える。
   ・クリックは素通し（WS_EX_TRANSPARENT）。下のページはそのまま操作できる
   ・画像はページから透明PNGで届く（ブラウザ窓が重なっている範囲だけを切り抜いたもの）
   ・表示窓の DWM 複製はブラウザ窓だけを写すので、この窓が受講者画面に二重に出ることはない */
sealed class InkOverlayForm : Form
{
    Bitmap? image;
    Rectangle target;
    bool wanted;

    public InkOverlayForm()
    {
        Text = "PDF Presenter Ink";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    /* data URL（空文字なら書き込みなし） */
    public void SetImage(string dataUrl)
    {
        Bitmap? next = null;
        int comma = dataUrl.IndexOf(',');
        if (comma > 0)
        {
            try
            {
                using var ms = new MemoryStream(Convert.FromBase64String(dataUrl[(comma + 1)..]));
                using var decoded = new Bitmap(ms);
                next = new Bitmap(decoded.Width, decoded.Height, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(next);
                g.DrawImage(decoded, 0, 0, decoded.Width, decoded.Height);
            }
            catch (Exception ex) { Log.Write("書き込みの重ね表示を読めない: " + ex.Message); next?.Dispose(); next = null; }
        }
        image?.Dispose();
        image = next;
        Apply();
    }

    /* ブラウザ窓に合わせて置く。show=false なら隠す（ブラウザ窓が退避・非表示の時） */
    public void Follow(Rectangle rect, bool show)
    {
        if (rect == target && show == wanted) return;
        target = rect; wanted = show;
        Apply();
    }

    void Apply()
    {
        if (!wanted || image == null || target.Width < 2 || target.Height < 2)
        {
            if (Visible) Hide();
            return;
        }
        Bitmap? scaled = null;
        try
        {
            var bmp = image;
            if (image.Width != target.Width || image.Height != target.Height)
            {
                scaled = new Bitmap(target.Width, target.Height, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(image, 0, 0, target.Width, target.Height);
                bmp = scaled;
            }
            if (!Visible) Show(Owner);
            Push(bmp, target.Location);
        }
        finally { scaled?.Dispose(); }
    }

    void Push(Bitmap bmp, Point at)
    {
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hbmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(mem, hbmp);
            var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
            var src = new POINT();
            var dst = new POINT { x = at.X, y = at.Y };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };   // AC_SRC_ALPHA
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);                     // ULW_ALPHA
        }
        finally
        {
            if (old != IntPtr.Zero) SelectObject(mem, old);
            if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { image?.Dispose(); image = null; }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
}
