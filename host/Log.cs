namespace PdfPresenterHost;

/* 動作記録。%LOCALAPPDATA%\PdfPresenterHost\host.log に追記する（起動ごとに作り直す）。
   異常終了した直後に開き直しても原因を追えるよう、前回の記録は host.prev.log に残す。 */
static class Log
{
    static readonly string file = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PdfPresenterHost", HostEnv.TestMode ? $"host-{HostEnv.Port}.log" : "host.log");
    static readonly object gate = new();

    public static void Reset()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            if (File.Exists(file)) File.Copy(file, Path.ChangeExtension(file, ".prev.log"), true);
            File.WriteAllText(file, "");
        }
        catch { }
    }

    public static void Write(string text)
    {
        lock (gate)
        {
            try { File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + Environment.NewLine); } catch { }
        }
    }
}
