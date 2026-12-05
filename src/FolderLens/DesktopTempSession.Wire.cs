using System.Text.Json;

namespace FolderLens;

internal sealed partial class DesktopTempSession
{
    private static ArgumentException InvalidArgs() => new("临时文件操作参数无效。");

    private static void RequireEmpty(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().MoveNext()) throw InvalidArgs();
    }

    private static int ReadAge(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        var properties = args.EnumerateObject();
        if (!properties.MoveNext()) return 1;
        if (!properties.Current.NameEquals("ageDays") || properties.Current.Value.ValueKind != JsonValueKind.Number ||
            !properties.Current.Value.TryGetInt32(out int days) || !TempPreviewService.ValidTierAge(days) ||
            properties.MoveNext()) throw InvalidArgs();
        return days;
    }

    private static string CategoryName(TempSourceRule rule) => rule switch
    {
        TempSourceRule.UserTemp => "userTemp",
        TempSourceRule.CrashDumps => "crashDumps",
        TempSourceRule.ThumbnailCache => "thumbnails",
        TempSourceRule.ChromeCache => "chromeCache",
        TempSourceRule.EdgeCache => "edgeCache",
        TempSourceRule.FirefoxCache => "firefoxCache",
        TempSourceRule.WindowsReports => "windowsReports",
        TempSourceRule.ShaderCaches => "shaderCaches",
        TempSourceRule.AppCaches => "appCaches",
        TempSourceRule.DeveloperCaches => "developerCaches",
        _ => throw new ArgumentOutOfRangeException(nameof(rule))
    };

    private static string ReadToken(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        var properties = args.EnumerateObject();
        if (!properties.MoveNext() || !properties.Current.NameEquals("token")) throw InvalidArgs();
        var token = ReadOpaque(properties.Current.Value);
        if (properties.MoveNext()) throw InvalidArgs();
        return token;
    }

    private static string ReadOpaque(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 32 } text ||
            text.Any(ch => !char.IsAsciiDigit(ch) && ch is not (>= 'a' and <= 'f')))
            throw InvalidArgs();
        return text;
    }

    private static (Mode Mode, string[] Ids) ReadSelection(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) throw InvalidArgs();
        Mode? mode = null;
        string[]? ids = null;
        foreach (var item in args.EnumerateObject())
        {
            if (item.NameEquals("action") && mode is null && item.Value.ValueKind == JsonValueKind.String)
                mode = item.Value.GetString() switch
                {
                    "stage" => Mode.Stage,
                    "restore" => Mode.Restore,
                    "purge" => Mode.Purge,
                    _ => throw InvalidArgs()
                };
            else if (item.NameEquals("ids") && ids is null && item.Value.ValueKind == JsonValueKind.Array &&
                item.Value.GetArrayLength() is > 0 and <= MaxBatchSize)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                ids = item.Value.EnumerateArray().Select(value =>
                {
                    var id = ReadOpaque(value);
                    return seen.Add(id) ? id : throw InvalidArgs();
                }).ToArray();
            }
            else throw InvalidArgs();
        }
        if (mode is null || ids is null) throw InvalidArgs();
        return (mode.Value, ids);
    }
}
