using System.Reflection;

namespace StockPatternApi.Helpers;

internal static class AppVersion
{
    public const string Fallback = "1.1";

    public static string Number
    {
        get
        {
            var asm = typeof(AppVersion).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrWhiteSpace(info))
            {
                info = asm.GetName().Version?.ToString() ?? Fallback;
            }

            return Format(info);
        }
    }

    public static string Label =>
        Number.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? Number : "v" + Number;

    /// <summary>
    /// Uses only Assembly.GetName().Version so the email path does not walk custom attributes.
    /// </summary>
    public static string LabelFromAssemblyName()
    {
        var info = typeof(AppVersion).Assembly.GetName().Version?.ToString() ?? Fallback;
        var number = Format(info);
        return number.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? number : "v" + number;
    }

    public static string Format(string info)
    {
        var plus = info.IndexOf('+');
        if (plus >= 0)
        {
            info = info[..plus];
        }

        info = info.Trim();
        if (Version.TryParse(info, out var v))
        {
            if (v.Revision > 0)
            {
                return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
            }

            if (v.Build > 0)
            {
                return $"{v.Major}.{v.Minor}.{v.Build}";
            }

            return $"{v.Major}.{v.Minor}";
        }

        return string.IsNullOrWhiteSpace(info) ? Fallback : info;
    }
}
