using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AirToss.Core;

public static class L
{
    private static readonly Dictionary<string, string> Chinese = LoadDictionary("AirToss.Core.Strings.zh.json");
    private static readonly Dictionary<string, string> English = LoadDictionary("AirToss.Core.Strings.en.json");
    private static readonly Dictionary<string, string> EnglishFromChinese = BuildChineseLookup();
    private static readonly Dictionary<string, string> ChineseKeyForEnglish = BuildReverseLookup();
    private static readonly object Gate = new();
    private static volatile bool _isChinese;
    private static string _preference = "system";

    static L()
    {
        _isChinese = false;
        _preference = "en";
    }

    public static bool IsChinese => _isChinese;

    public static string CurrentLanguage
    {
        get { lock (Gate) return _preference; }
    }

    public static event Action? LanguageChanged;

    public static string SelectLanguage(IEnumerable<string> preferences)
    {
        foreach (var preference in preferences)
        {
            var language = (preference ?? "").Split('-')[0];
            if (language.Equals("zh", StringComparison.OrdinalIgnoreCase)) return "zh";
            if (language.Equals("en", StringComparison.OrdinalIgnoreCase)) return "en";
        }
        return "en";
    }

    public static void SetLanguage(string? preference)
    {
        string normalized = preference is "zh" or "en" ? preference : "system";
        bool changed;
        lock (Gate)
        {
            bool nextChinese = normalized == "zh" || (normalized == "system" && SelectLanguage(WindowsPreferences()) == "zh");
            changed = _isChinese != nextChinese || _preference != normalized;
            _isChinese = nextChinese;
            _preference = normalized;
            ApplyCulture(nextChinese);
        }
        if (!changed) return;
        foreach (var handler in LanguageChanged?.GetInvocationList() ?? [])
        {
            try { ((Action)handler).Invoke(); } catch { }
        }
    }

    public static void Initialize(IEnumerable<string>? preferences = null)
    {
        if (preferences is null)
        {
            ApplyPreference("system");
            return;
        }
        string selected = SelectLanguage(preferences);
        lock (Gate)
        {
            _isChinese = selected == "zh";
            _preference = selected;
            ApplyCulture(_isChinese);
        }
    }

    public static string Z(string chinese, params object?[] args)
    {
        string text = IsChinese || chinese.Length == 0 ? chinese : (EnglishFromChinese.TryGetValue(chinese, out var en) ? en : chinese);
        return args is { Length: > 0 } ? string.Format(CultureInfo.CurrentCulture, text, args) : text;
    }

    public static string Get(string english) => IsChinese && Chinese.TryGetValue(english, out var chinese) ? chinese : english;
    public static string Format(string english, params object?[] args) => string.Format(CultureInfo.CurrentCulture, Get(english), args);

    private static void ApplyPreference(string preference)
    {
        lock (Gate)
        {
            bool chinese = preference == "zh" || (preference != "en" && SelectLanguage(WindowsPreferences()) == "zh");
            _isChinese = chinese;
            _preference = preference is "zh" or "en" ? preference : "system";
            ApplyCulture(chinese);
        }
    }

    private static void ApplyCulture(bool chinese)
    {
        var culture = CultureInfo.GetCultureInfo(chinese ? "zh-CN" : "en-US");
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    private static Dictionary<string, string> BuildChineseLookup()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Chinese)
        {
            if (!result.ContainsKey(pair.Value)) result[pair.Value] = pair.Key;
        }
        foreach (var pair in English)
        {
            result[pair.Key] = pair.Value;
        }
        return result;
    }

    private static Dictionary<string, string> BuildReverseLookup()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var value in English.Values)
        {
            counts[value] = counts.TryGetValue(value, out var count) ? count + 1 : 1;
        }
        foreach (var pair in English)
        {
            if (counts[pair.Value] == 1 && !result.ContainsKey(pair.Value))
                result[pair.Value] = pair.Key;
        }
        return result;
    }

    /// <summary>Maps an already-localized English display string back to its canonical Chinese dictionary key when possible.</summary>
    public static string CanonicalKey(string text) =>
        ChineseKeyForEnglish.TryGetValue(text, out var key) ? key : text;

    private static Dictionary<string, string> LoadDictionary(string resourceName)
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream(resourceName);
        return stream is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new Dictionary<string, string>();
    }

    private static IEnumerable<string> WindowsPreferences()
    {
        if (OperatingSystem.IsWindows())
        {
            uint length = 0;
            if (GetUserPreferredUILanguages(8, out _, IntPtr.Zero, ref length) && length > 0)
            {
                var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
                try
                {
                    if (GetUserPreferredUILanguages(8, out _, buffer, ref length))
                        return (Marshal.PtrToStringUni(buffer, (int)length) ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        return [];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserPreferredUILanguages(uint flags, out uint count, IntPtr languages, ref uint length);
}
