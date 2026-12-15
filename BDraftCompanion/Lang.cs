using System.Globalization;
using System.Text.Json;

namespace BDraftCompanion;

/// <summary>
/// 앱이 만드는 사용자 대면 글자의 언어(ko · en). 정하는 곳은 추천 페이지의 KO/EN 버튼 — 페이지가 ready에 lang을 실어 보내면 따르고 설정에 남긴다.
/// 고른 적이 없으면 Windows 표시 언어가 한국어일 때 ko, 그 밖은 en. 기록(logs) · 서버로 가는 진단 글은 언어를 타지 않는다.
/// </summary>
internal static class Lang
{
    private static volatile bool _en;

    public static bool En => _en;

    public static string Code => _en ? "en" : "ko";

    public static string T(string ko, string en) => _en ? en : ko;

    /// <summary>저장된 값(ko · en)이 있으면 그것, 없거나 다른 값이면 Windows 표시 언어(문화 이름, 예: ko-KR)로 정한다.</summary>
    public static string Initial(string? saved, string uiCulture) =>
        saved is "ko" or "en" ? saved : uiCulture.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? "ko" : "en";

    public static void Init(string? saved) => _en = Initial(saved, CultureInfo.CurrentUICulture.Name) == "en";

    /// <summary>언어를 바꾼다. 바뀌었으면 true.</summary>
    public static bool Set(string code)
    {
        var en = code == "en";
        if (en == _en)
        {
            return false;
        }
        _en = en;
        return true;
    }

    /// <summary>페이지의 ready 메시지에 실린 언어 — lang이 없거나(옛 페이지) ko · en이 아니면 null.</summary>
    public static string? FromReady(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("lang", out var l) && l.ValueKind == JsonValueKind.String
            && l.GetString() is "ko" or "en" ? l.GetString() : null;

    /// <summary>ready의 언어를 따르고 설정에 남긴다(lang이 없으면 그대로). 앱의 언어가 바뀌었으면 true.</summary>
    public static bool Adopt(JsonElement readyRoot, Settings settings)
    {
        if (FromReady(readyRoot) is not { } code)
        {
            return false;
        }
        if (settings.Lang != code)
        {
            settings.Lang = code;
            settings.Save();
        }
        return Set(code);
    }
}

/// <summary>두 언어로 적은 글 — 보일 때의 언어로 읽는다(남겨 둔 상태 글자가 언어를 바꾼 뒤에도 그 언어로 나오게).</summary>
internal readonly record struct LText(string Ko, string En)
{
    public static readonly LText Empty = new("", "");

    public override string ToString() => Lang.T(Ko, En);
}
