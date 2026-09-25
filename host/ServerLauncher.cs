using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace PdfPresenterHost;

/* 中継サーバーが 8787 で待っていなければ、近くにある server.js（node）か server.exe を
   コンソール窓を出さずに起動する。server.exe は起動時に 8787 を掴んでいる古い server.exe を
   落とすので、既に動いている時は触らない。
   iPad 用の URL はサーバーの出力から拾い、操作窓のタイトルに出す。 */
static class ServerLauncher
{
    static Process? started;

    /* サーバーが案内した iPad 用 URL（remote.html）。既に動いていたサーバーなら自前で組み立てる */
    public static string RemoteUrl { get; private set; } = "";
    public static event Action? RemoteUrlChanged;

    public static bool EnsureRunning(out string error)
    {
        error = "";
        if (IsListening())
        {
            RemoteUrl = GuessRemoteUrl();
            return true;
        }

        try { started = StartServer(); }
        catch (Exception ex) { error = "中継サーバーを起動できませんでした。\n" + ex.Message; return false; }
        if (started == null)
        {
            error = "server.exe（または server.js）が見つかりませんでした。\nPDF-Presenter.exe と同じフォルダーに置いてください。";
            return false;
        }

        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            if (IsListening()) return true;
            if (started.HasExited) break;
            Thread.Sleep(200);
        }
        error = "中継サーバーが応答しません（ポート " + HostEnv.Port + "）。\n" + string.Join("\n", output.TakeLast(8));
        return false;
    }

    public static void StopIfStarted()
    {
        try { if (started is { HasExited: false }) started.Kill(true); } catch { }
    }

    static bool IsListening()
    {
        using var c = new TcpClient();
        try
        {
            var connect = c.ConnectAsync("127.0.0.1", HostEnv.Port);
            bool done = connect.Wait(300);
            _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // 待ち切れなかった失敗を未処理にしない
            return done && c.Connected;
        }
        catch { return false; }
    }

    /* exe の隣、その親フォルダー、ビルド時のリポジトリの順に探す。
       node があれば server.js を優先する（server.exe は作った時点の HTML を内蔵していて古いことがあるため） */
    static IEnumerable<string> SearchDirs()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            yield return dir.FullName;
        var repo = typeof(ServerLauncher).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "RepoDir")?.Value;
        if (!string.IsNullOrEmpty(repo)) yield return repo;
    }

    static Process? StartServer()
    {
        foreach (var dir in SearchDirs())
        {
            var js = Path.Combine(dir, "server.js");
            if (File.Exists(js) && File.Exists(Path.Combine(dir, "pdf-present.html")))
            {
                try { return Launch("node", "\"" + js + "\"", dir); }
                catch (System.ComponentModel.Win32Exception) { }   // node が入っていない
            }
            var exe = Path.Combine(dir, "server.exe");
            if (File.Exists(exe)) return Launch(exe, "", dir);
        }
        return null;
    }

    static readonly List<string> output = new();

    static Process Launch(string file, string args, string dir)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,   // エラー時の「Enterで閉じる」待ちで止まらないよう、入力は閉じておく
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["PORT"] = HostEnv.Port.ToString();   // server.js は PORT を見る
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => OnLine(e.Data);
        p.ErrorDataReceived += (_, e) => OnLine(e.Data);
        p.Start();
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    static void OnLine(string? line)
    {
        if (line == null) return;
        lock (output) { output.Add(line); if (output.Count > 200) output.RemoveAt(0); }
        Log.Write("[server] " + line);
        var m = System.Text.RegularExpressions.Regex.Match(line, @"https?://(?!localhost)[^\s]+/remote\.html\S*");
        if (m.Success && RemoteUrl == "")
        {
            RemoteUrl = m.Value;
            RemoteUrlChanged?.Invoke();
        }
    }

    static string GuessRemoteUrl()
    {
        try
        {
            var ip = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a));
            return ip == null ? "" : $"http://{ip}:{HostEnv.Port}/remote.html";
        }
        catch { return ""; }
    }
}
