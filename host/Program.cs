namespace PdfPresenterHost;

/* PDF Presenter のデスクトップ版の入口。
   ・中継サーバー（server.exe）が動いていなければ起動する（iPad の remote.html 用に残す）
   ・操作画面 pdf-present.html を WebView2 の窓で開く
   ・ブラウザモードのタブは iframe ではなく本物の WebView2 で開き、
     隣のモニタの表示窓へ DWM サムネイルでそのまま写す */
static class Program
{
    [STAThread]
    static void Main()
    {
        Log.Reset();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write("UI例外: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("未処理例外: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => Log.Write("タスク例外: " + e.Exception);
        ApplicationConfiguration.Initialize();
        if (!ServerLauncher.EnsureRunning(out var error))
        {
            MessageBox.Show(error, "PDF Presenter", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Log.Write("起動");
        try { Application.Run(new OperatorForm()); }
        finally { Log.Write("終了"); ServerLauncher.StopIfStarted(); }
    }
}
