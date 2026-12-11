using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 판 뒤 평가(사용 메모 11-09): 히오스가 리플레이를 쓰면 postgame/postgame.py로 그 판을 읽어(승패 · 판 길이 · 열 명의 영웅 · 내 지표)
/// 결과 JSON을 추천 창에 넘기고 logs/postgame.jsonl에 쌓는다. 예상 승률 계산은 페이지가 한다(B-0.1 계산은 한 곳).
/// 파일마다 한 번만, 파일 쓰기가 끝난 뒤(크기가 두 번 같을 때) 돌린다. 실패는 기록만 하고 앱은 그대로 간다.
/// </summary>
internal sealed class PostGameRunner
{
    private readonly Home _home;
    private readonly Settings _settings;
    private readonly JsonlLog _log;
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>평가 결과 JSON(postgame.py 출력 그대로).</summary>
    public event Action<string>? Result;

    public PostGameRunner(Home home, Settings settings, JsonlLog log)
    {
        _home = home;
        _settings = settings;
        _log = log;
    }

    private string Dir => Path.Combine(_home.Dir, "postgame");
    private string Script => Path.Combine(Dir, "postgame.py");
    public bool Installed => File.Exists(Script) && File.Exists(Path.Combine(Dir, "config.json"));

    public void OnReplay(string path)
    {
        if (!Installed)
        {
            return;
        }
        lock (_seen)
        {
            if (!_seen.Add(path))
            {
                return;
            }
        }
        _ = Task.Run(() => RunAsync(path));
    }

    private async Task RunAsync(string path)
    {
        try
        {
            if (!await WaitWritten(path).ConfigureAwait(false))
            {
                _log.Write("postgame-fail", new { file = Path.GetFileName(path), reason = "file-not-ready" });
                return;
            }
            var outPath = Path.Combine(_home.LogDir, "postgame-last.json");
            File.Delete(outPath);
            var psi = new ProcessStartInfo(_settings.PythonPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Dir,
            };
            psi.ArgumentList.Add(Script);
            psi.ArgumentList.Add(path);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(outPath);
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                _log.Write("postgame-fail", new { file = Path.GetFileName(path), reason = "no-process" });
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch (InvalidOperationException) { }
                _log.Write("postgame-fail", new { file = Path.GetFileName(path), reason = "timeout" });
                return;
            }
            if (!File.Exists(outPath))
            {
                _log.Write("postgame-fail", new { file = Path.GetFileName(path), reason = "no-output", code = proc.ExitCode });
                return;
            }
            var json = File.ReadAllText(outPath, Encoding.UTF8);
            using (JsonDocument.Parse(json))
            {
            }
            _log.PostGame(json);
            Result?.Invoke(json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            _log.Error(e);
        }
    }

    /// <summary>히오스가 리플레이를 다 쓸 때까지 — 크기가 1초 간격으로 두 번 같고 0보다 크면 끝난 것으로 본다(최대 60초).</summary>
    private static async Task<bool> WaitWritten(string path)
    {
        long prev = -1;
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var len = fs.Length;
                if (len > 0 && len == prev)
                {
                    return true;
                }
                prev = len;
            }
            catch (IOException)
            {
            }
        }
        return false;
    }
}
