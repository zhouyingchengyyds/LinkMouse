using System.Globalization;

namespace LinkMouse.Core;

/// <summary>
/// 界面语言：中文系统默认中文，其他系统默认英文。
/// 可用命令行 --lang zh|en 或环境变量 LINKMOUSE_LANG 覆盖。
/// </summary>
public static class Loc
{
    public static bool IsEnglish { get; private set; } =
        Resolve(Environment.GetEnvironmentVariable("LINKMOUSE_LANG"))
        ?? (CultureInfo.CurrentUICulture.TwoLetterISOLanguageName != "zh");

    public static void ApplySavedPreference(string? code)
    {
        if (Resolve(code) is bool value)
            IsEnglish = value;
    }

    public static void ApplyArgs(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (arg.Equals("--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (Resolve(args[++i]) is bool value)
                    IsEnglish = value;
            }
            else if (arg.StartsWith("--lang=", StringComparison.OrdinalIgnoreCase))
            {
                if (Resolve(arg["--lang=".Length..]) is bool value)
                    IsEnglish = value;
            }
        }
    }

    public static string T(string zh, string en) => IsEnglish ? en : zh;

    private static bool? Resolve(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        string lower = code.Trim().ToLowerInvariant();
        switch (lower)
        {
            case "zh":
            case "zh-cn":
            case "zh-hans":
            case "chinese":
            case "cn":
                return false;
            case "en":
            case "en-us":
            case "en-gb":
            case "english":
                return true;
        }

        if (lower.StartsWith("zh-", StringComparison.Ordinal))
            return false;
        if (lower.StartsWith("en-", StringComparison.Ordinal))
            return true;
        return null;
    }
}
