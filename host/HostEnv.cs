using Microsoft.Web.WebView2.Core;

namespace PdfPresenterHost;

/* 全部の WebView2（操作画面・ブラウザタブ・表示窓）で 1 つの環境を共有する。
   ブラウザ本体と GPU プロセスが 1 組で済み、Chrome を別に立てるよりメモリが少ない。 */
static class HostEnv
{
    /* 試験用の上書き。PDF_PRESENTER_PORT を指定すると、そのポート・別のプロフィール・別のログで動く。
       本番（8787）で動いているアプリや中継サーバーに触れずに、もう1つ立てて確かめるため。 */
    public static readonly int Port = int.TryParse(Environment.GetEnvironmentVariable("PDF_PRESENTER_PORT"), out var p) && p > 0 ? p : 8787;
    public static readonly bool TestMode = Port != 8787;
    /* PDF_PRESENTER_WINDOWED=1 なら表示窓を隣のモニタ全面ではなく小さな普通の窓で出す（試験用） */
    public static readonly bool Windowed = Environment.GetEnvironmentVariable("PDF_PRESENTER_WINDOWED") == "1";
    public static readonly string Origin = "http://localhost:" + Port;

    /* 隠れた窓・画面外の窓でも描画を止めない。止まると表示窓の複製が固まる。 */
    const string BrowserArgs =
        "--disable-features=CalculateNativeWinOcclusion " +
        "--disable-backgrounding-occluded-windows " +
        "--disable-renderer-backgrounding " +
        "--disable-background-timer-throttling " +
        "--autoplay-policy=no-user-gesture-required";

    static Task<CoreWebView2Environment>? env;

    public static Task<CoreWebView2Environment> GetAsync() => env ??= CoreWebView2Environment.CreateAsync(
        null,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdfPresenterHost", TestMode ? "WebView2-" + Port : "WebView2"),
        new CoreWebView2EnvironmentOptions(BrowserArgs));

    public static string Absolute(string url) =>
        string.IsNullOrWhiteSpace(url) ? "about:blank" : url.StartsWith('/') ? Origin + url : url;

    /* 同じサーバーのページは操作画面の流儀（/localshare/... の相対パス）に戻して伝える */
    public static string Relative(string url) =>
        url == "about:blank" ? "" : url.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase) ? url[Origin.Length..] : url;

    public static bool SameUrl(string a, string b) =>
        string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
