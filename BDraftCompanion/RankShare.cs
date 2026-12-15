using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 로딩 화면 랭크의 '보낼 칸'(약속 문서 companion-ranks-v1 §1). 이 앱은 보내지 않는다 — 설치형 업로더가 같은 판 리플레이를 올릴 때 이 파일에서 골라 함께 보낸다.
/// 경로는 휴대용 설치여도 %LOCALAPPDATA%\HerosSearchCompanion\outbox\ranks.jsonl 고정(업로더가 찾는 자리).
/// 동의(rankShare = true)일 때만 덧붙이고, 동의를 끄면 지우고, 앱 시작 때 14일 지난 줄을 걸러 다시 쓴다.
/// 이름 · 배틀태그 · 화면 이미지 · 진단 칸(테두리 색 등)은 넣지 않는다.
/// </summary>
internal sealed class RankOutbox
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(14);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _lock = new();

    public string Path { get; }

    public RankOutbox(string path)
    {
        Path = path;
    }

    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Home.AppFolder, "outbox", "ranks.jsonl");

    /// <summary>한 판 = 한 줄. 칸 순서 v · t · map · usLeft · us · them · left · right, null은 null로 쓴다.</summary>
    public static string FormatLine(DateTimeOffset t, string? map, bool usLeft, IReadOnlyList<string?> us, IReadOnlyList<string?> them,
        IReadOnlyList<(string League, int? Division)> left, IReadOnlyList<(string League, int? Division)> right)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("t", t.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", System.Globalization.CultureInfo.InvariantCulture));
            if (map is null)
            {
                w.WriteNull("map");
            }
            else
            {
                w.WriteString("map", map);
            }
            w.WriteBoolean("usLeft", usLeft);
            Heroes(w, "us", us);
            Heroes(w, "them", them);
            Ranks(w, "left", left);
            Ranks(w, "right", right);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>판 상태 + 로딩 화면 판독 → 한 줄. 우리 영웅 = 밴픽 자리 순의 확정 영웅(가픽은 null), 상대 = 확정 픽.</summary>
    public static string LineFor(DateTimeOffset t, LoadingRanks.Result rk, BoardMessage board)
    {
        var us = board.Seats.Select(s => s.Locked ? s.Hero : null).ToList();
        var them = board.Slots.TryGetValue("themPick", out var tp) ? tp : Array.Empty<string?>();
        static (string, int?) Row(LoadingRanks.Slot s) => (s.League, s.Division);
        return FormatLine(t, board.Map, rk.UsLeft, us, them, rk.Left.Select(Row).ToList(), rk.Right.Select(Row).ToList());
    }

    private static void Heroes(Utf8JsonWriter w, string name, IReadOnlyList<string?> heroes)
    {
        w.WriteStartArray(name);
        for (var i = 0; i < 5; i++)
        {
            if (i < heroes.Count && heroes[i] is { Length: > 0 } h)
            {
                w.WriteStringValue(h);
            }
            else
            {
                w.WriteNullValue();
            }
        }
        w.WriteEndArray();
    }

    private static void Ranks(Utf8JsonWriter w, string name, IReadOnlyList<(string League, int? Division)> rows)
    {
        w.WriteStartArray(name);
        foreach (var (league, division) in rows)
        {
            w.WriteStartObject();
            w.WriteString("league", league);
            if (division is { } d)
            {
                w.WriteNumber("division", d);
            }
            else
            {
                w.WriteNull("division");
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    public void Append(string line)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, line.TrimEnd('\n') + "\n", Utf8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>동의를 끄면 지금까지 쌓인 줄을 모두 지운다.</summary>
    public void Delete()
    {
        lock (_lock)
        {
            try
            {
                File.Delete(Path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>t가 now − 14일보다 앞인 줄과 읽을 수 없는 줄을 버리고 다시 쓴다. 남은 줄 수를 돌려준다.</summary>
    public int Prune(DateTimeOffset now)
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(Path))
                {
                    return 0;
                }
                var cut = now - Keep;
                var lines = File.ReadAllLines(Path, Utf8);
                var keep = lines.Where(l => LineTime(l) is { } t && t >= cut).ToList();
                if (keep.Count != lines.Length)
                {
                    var tmp = Path + ".tmp";
                    File.WriteAllText(tmp, keep.Count == 0 ? "" : string.Join("\n", keep) + "\n", Utf8);
                    File.Move(tmp, Path, overwrite: true);
                }
                return keep.Count;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
        }
    }

    private static DateTimeOffset? LineTime(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(t.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var v)
                ? v : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>설치형 업로더가 이 PC에 있는가 — 자동 실행 등록(HKCU Run 'HotsUploader') 또는 실행 중인 HotsUploader 프로세스. 시험에서는 두 확인을 바꿔 끼운다.</summary>
internal sealed class UploaderProbe
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string Name = "HotsUploader";

    private readonly Func<bool> _runEntry;
    private readonly Func<bool> _process;

    public UploaderProbe(Func<bool>? runEntry = null, Func<bool>? process = null)
    {
        _runEntry = runEntry ?? RunEntryExists;
        _process = process ?? ProcessRunning;
    }

    public bool Present() => _runEntry() || _process();

    private static bool RunEntryExists()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(Name) is not null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static bool ProcessRunning()
    {
        var ps = Process.GetProcessesByName(Name);
        foreach (var p in ps)
        {
            p.Dispose();
        }
        return ps.Length > 0;
    }
}

/// <summary>이 PC의 최근 리플레이 수 — 문서\Heroes of the Storm\Accounts\*\*\Replays\Multiplayer\*.StormReplay 중 수정 시각이 기간 안인 것.</summary>
internal static class LocalReplays
{
    public static string DefaultAccountsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Heroes of the Storm", "Accounts");

    public static int CountRecent(string accountsDir, DateTime nowUtc, TimeSpan window)
    {
        var cut = nowUtc - window;
        var n = 0;
        try
        {
            if (!Directory.Exists(accountsDir))
            {
                return 0;
            }
            foreach (var account in Directory.EnumerateDirectories(accountsDir))
            {
                foreach (var toon in Directory.EnumerateDirectories(account))
                {
                    var dir = Path.Combine(toon, "Replays", "Multiplayer");
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }
                    n += Directory.EnumerateFiles(dir, "*.StormReplay").Count(f => File.GetLastWriteTimeUtc(f) >= cut);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return n;
    }
}

/// <summary>
/// 로딩 화면 랭크 동의 창. 맨 위에 얻는 것 · 묻는 말 · 동의 단추만 두고, 세부 설명(Body, 문구 2026-11-23 확정)은
/// '세부 설명 보기'로 접어 둔다(2026-12-06 사용자 검수 — 긴 글이 먼저 보이면 고르기 어렵다).
/// 동의했는데 업로더가 없으면 닫지 않고 같은 창에 업로더 안내와 [업로더 받기]를 보인다.
/// </summary>
internal sealed class RankConsentForm : Form
{
    public const string UploaderUrl = "https://hots.herossearch.com/uploader/download";

    internal static readonly LText Title = new("로딩 화면 랭크 읽기 (선택)", "Read loading-screen ranks (optional)");

    internal static readonly LText Lead = new("MMR 분석 결과를 확인할 수 있게 됩니다.", "This lets you see MMR analysis results.");

    internal static readonly LText Question = new("게임 로딩 화면의 랭크를 읽을 수 있도록 하시겠습니까?", "Allow the app to read the ranks on the game's loading screen?");

    internal static readonly LText ShowDetails = new("세부 설명 보기 ▾", "Show details ▾");

    internal static readonly LText HideDetails = new("세부 설명 접기 ▴", "Hide details ▴");

    internal static readonly LText Body = new(
        "등급전 로딩 화면에 보이는 10명의 리그와 단계를 읽어, 설치형 업로더가 같은 판 리플레이를 올릴 때 함께 보냅니다. 업로더가 없으면 보내지 않습니다.\r\n" +
        "\r\n" +
        "보내는 정보\r\n" +
        "· 로딩 화면을 읽은 시각, 맵, 양 팀 영웅\r\n" +
        "· 각 자리의 리그와 단계(예: 다이아몬드 3)\r\n" +
        "\r\n" +
        "보내지 않는 정보\r\n" +
        "· 배틀태그, 닉네임, 화면 이미지\r\n" +
        "\r\n" +
        "쓰는 곳 — 자료가 모이면 제공할 예정입니다\r\n" +
        "· 내 판의 양 팀 평균 랭크와 매칭 균형\r\n" +
        "· 랭크로 맞춘 MMR 추정치(내 플레이에서 본인에게만 표시)\r\n" +
        "· 사이트 통계에는 여러 판을 합친 집계만 공개하고, 특정 선수의 랭크는 공개하지 않습니다.\r\n" +
        "\r\n" +
        "서버는 함께 올라온 리플레이의 시각, 맵, 영웅으로 같은 판인지 확인한 뒤 저장합니다. 트레이 메뉴의 '로딩 화면 랭크 보내기…'에서 언제든 끌 수 있고, 지금까지 보낸 기록의 삭제는 건의함으로 요청할 수 있습니다.",
        "The app reads the league and division of the 10 players shown on the Storm League loading screen, and the installed uploader sends them along when it uploads the replay of the same game. Nothing is sent without the uploader.\r\n" +
        "\r\n" +
        "What is sent\r\n" +
        "· The time the loading screen was read, the map, and both teams' heroes\r\n" +
        "· The league and division of each slot (e.g. Diamond 3)\r\n" +
        "\r\n" +
        "What is not sent\r\n" +
        "· BattleTags, nicknames, screen images\r\n" +
        "\r\n" +
        "What it is used for — to be provided once enough data is collected\r\n" +
        "· The average rank of both teams in your games and how balanced the matchmaking was\r\n" +
        "· An MMR estimate fitted to ranks (shown only to you, in My Play)\r\n" +
        "· Site statistics publish only aggregates over many games; no individual player's rank is published.\r\n" +
        "\r\n" +
        "The server stores the ranks only after checking, by the time, map and heroes of the uploaded replay, that they belong to the same game. You can turn this off at any time from 'Send loading-screen ranks…' in the tray menu, and you can ask through Feedback to have the records sent so far deleted.");

    internal static readonly LText NoUploader = new("랭크는 설치형 업로더가 리플레이와 함께 보냅니다. 업로더가 없어 지금은 보내지 않습니다.",
        "Ranks are sent by the installed uploader together with replays. There is no uploader, so nothing is sent for now.");

    private const int ContentWidth = 500;

    private readonly UploaderProbe _probe;

    /// <summary>true = 동의, false = 비동의, null = 고르지 않고 닫음.</summary>
    public bool? Choice { get; private set; }

    public RankConsentForm(UploaderProbe probe, Icon? icon = null)
    {
        _probe = probe;
        Text = "HerosSearch Companion — " + Title;
        if (icon is not null)
        {
            Icon = icon;
        }
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Malgun Gothic", 9.5f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var stack = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(18, 16, 18, 14),
        };

        var leadFont = new Font(Font.FontFamily, 13f, FontStyle.Bold);
        var lead = new Label { AutoSize = true, Font = leadFont, Margin = new Padding(0, 0, 0, 8) };
        lead.Text = WrapAtSpaces(Lead.ToString(), leadFont, ContentWidth);
        var askFont = new Font(Font.FontFamily, 10.5f);
        var ask = new Label { AutoSize = true, Font = askFont, Margin = new Padding(0, 0, 0, 14) };
        ask.Text = WrapAtSpaces(Question.ToString(), askFont, ContentWidth);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
        var on = new Button { Text = Lang.T("동의", "Agree"), AutoSize = true, MinimumSize = new Size(110, 34), Margin = new Padding(0, 0, 8, 0) };
        var off = new Button { Text = Lang.T("비동의", "Decline"), AutoSize = true, MinimumSize = new Size(110, 34), Margin = new Padding(0) };
        buttons.Controls.Add(on);
        buttons.Controls.Add(off);

        var noUp = new Label { AutoSize = true, Margin = new Padding(0, 6, 8, 0) };
        noUp.Text = WrapAtSpaces(NoUploader.ToString(), Font, ContentWidth - 120);
        var getUp = new Button { Text = Lang.T("업로더 받기", "Get the uploader"), AutoSize = true };
        getUp.Click += (_, _) => OpenUploaderPage();
        var uploaderRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Visible = false, Margin = new Padding(0, 0, 0, 10) };
        uploaderRow.Controls.Add(noUp);
        uploaderRow.Controls.Add(getUp);

        var toggle = new LinkLabel { Text = ShowDetails.ToString(), AutoSize = true, Margin = new Padding(0, 0, 0, 4) };
        var details = new Label { AutoSize = true, Visible = false, Margin = new Padding(0, 6, 0, 0) };
        details.Text = WrapAtSpaces(Body.ToString(), Font, ContentWidth);
        toggle.LinkClicked += (_, _) =>
        {
            details.Visible = !details.Visible;
            toggle.Text = (details.Visible ? HideDetails : ShowDetails).ToString();
        };

        // 업로더 안내가 뜬 뒤의 두 번째 단추는 '닫기' — 동의를 되돌리지 않는다
        off.Click += (_, _) =>
        {
            if (Choice != true)
            {
                Choice = false;
            }
            Close();
        };
        on.Click += (_, _) =>
        {
            Choice = true;
            if (_probe.Present())
            {
                Close();
                return;
            }
            uploaderRow.Visible = true;
            on.Enabled = false;
            off.Text = Lang.T("닫기", "Close");
        };

        stack.Controls.Add(lead);
        stack.Controls.Add(ask);
        stack.Controls.Add(buttons);
        stack.Controls.Add(uploaderRow);
        stack.Controls.Add(toggle);
        stack.Controls.Add(details);
        Controls.Add(stack);
        Shown += (_, _) => on.Focus();
    }

    /// <summary>띄어쓰기에서만 줄을 바꾼 글 — GDI는 한글을 음절마다 끊어 '리플/레이'처럼 단어가 갈린다.</summary>
    internal static string WrapAtSpaces(string text, Font font, int width)
    {
        var sb = new StringBuilder();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = new StringBuilder();
            foreach (var word in lines[i].Split(' '))
            {
                var trial = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && TextRenderer.MeasureText(trial, font).Width > width)
                {
                    sb.Append(line).Append("\r\n");
                    line.Clear().Append(word);
                }
                else
                {
                    line.Clear().Append(trial);
                }
            }
            sb.Append(line);
            if (i < lines.Length - 1)
            {
                sb.Append("\r\n");
            }
        }
        return sb.ToString();
    }

    public static void OpenUploaderPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(UploaderUrl) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
