using System.Text.RegularExpressions;

namespace ParkingPlateSystem.Services;

/// <summary>台灣車牌格式校正：常見 OCR 誤判字元互換、格式驗證。</summary>
public static partial class PlateFormat
{
    // 台灣現行格式：汽車 ABC-1234 / AB-1234 / 1234-AB 等；機車 ABC-123 / 123-ABC
    [GeneratedRegex(@"^([A-Z]{2,3}-?\d{3,4}|\d{3,4}-?[A-Z]{2,3})$")]
    private static partial Regex PlateRegex();

    public static string Normalize(string raw)
    {
        var s = new string(raw.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        return s;
    }

    /// <summary>嘗試校正：依位置判斷應為字母或數字，套用常見誤判對照。回傳 null 表示無法校正成合法格式。</summary>
    public static string? TryCorrect(string raw)
    {
        var s = Normalize(raw);
        if (s.Length is < 5 or > 7) return null;
        if (PlateRegex().IsMatch(s)) return InsertDash(s);

        // 嘗試每種「字母段+數字段」切分，逐字校正
        for (int letters = 2; letters <= 3; letters++)
        {
            var candidate = CorrectSegment(s, letters, lettersFirst: true);
            if (candidate is not null) return InsertDash(candidate);
            candidate = CorrectSegment(s, letters, lettersFirst: false);
            if (candidate is not null) return InsertDash(candidate);
        }
        return null;
    }

    private static string? CorrectSegment(string s, int letterCount, bool lettersFirst)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            bool wantLetter = lettersFirst ? i < letterCount : i >= chars.Length - letterCount;
            chars[i] = wantLetter ? ToLetter(chars[i]) : ToDigit(chars[i]);
            if (chars[i] == '\0') return null;
        }
        var result = new string(chars);
        return PlateRegex().IsMatch(result) ? result : null;
    }

    private static char ToLetter(char c) => c switch
    {
        '0' => 'O', '1' => 'I', '2' => 'Z', '5' => 'S', '8' => 'B',
        >= 'A' and <= 'Z' => c,
        _ => '\0'
    };

    private static char ToDigit(char c) => c switch
    {
        'O' or 'Q' or 'D' => '0', 'I' or 'L' => '1', 'Z' => '2', 'S' => '5',
        'G' => '6', 'T' => '7', 'B' => '8',
        >= '0' and <= '9' => c,
        _ => '\0'
    };

    /// <summary>兩車牌是否高度相似：易混字元等價（O/0、I/1、Z/2、S/5、B/8…）後相同，
    /// 或同長度僅差一字。用於 OCR 兩次讀值不一致時比對在場紀錄與投票合併。</summary>
    public static bool Similar(string a, string b)
    {
        var x = Normalize(a); var y = Normalize(b);
        if (x == y) return true;
        if (x.Length != y.Length) return false;
        if (Canonical(x) == Canonical(y)) return true;
        int diff = 0;
        for (int i = 0; i < x.Length; i++) if (x[i] != y[i] && ++diff > 1) return false;
        return diff == 1;
    }

    private static string Canonical(string s) => new(s.Select(c => c switch
    {
        'O' or 'Q' or 'D' => '0', 'I' or 'L' => '1', 'Z' => '2', 'S' => '5',
        'G' => '6', 'T' => '7', 'B' => '8', _ => c
    }).ToArray());

    private static string InsertDash(string s)
    {
        int split = 0;
        while (split < s.Length && char.IsLetter(s[split])) split++;
        if (split == 0) { while (split < s.Length && char.IsDigit(s[split])) split++; }
        return split > 0 && split < s.Length ? s[..split] + "-" + s[split..] : s;
    }
}
