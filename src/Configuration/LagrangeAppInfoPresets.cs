using System.Text.Json.Nodes;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeAppInfoPresets
{
    internal const string AutoPreset = "自动获取";

    internal static string? Protocol(string preset) => preset switch
    {
        AutoPreset => null,
        "Mac 7.0.3-54395" or "Mac 7.0.5-55173" or "Mac 7.0.6-55723" => "MacOs",
        "Linux 3.2.36-55173" or "Linux 3.2.36-55723" => "Linux",
        "AndroidPad 9.3.80-16750" => "AndroidPad",
        "iPad 9.3.86" or "iPad 9.5.0" => "IPad",
        "iPhone 9.5.0" => "IPhone",
        "Harmony 9.2.71" => "Harmony",
        "自定义" => null,
        _ => throw new ArgumentException("未知 AppInfo 预设。")
    };
    internal static JsonObject? Get(string preset)
    {
        var file = preset switch {
            AutoPreset => null,
            "Mac 7.0.3-54395" => "mac-7.0.3-54395",
            "Mac 7.0.5-55173" => "mac-7.0.5-55173",
            "Mac 7.0.6-55723" => "mac-7.0.6-55723",
            "Linux 3.2.36-55173" => "linux-3.2.36-55173",
            "Linux 3.2.36-55723" => "linux-3.2.36-55723",
            "AndroidPad 9.3.80-16750" => "android-pad-9.3.80-16750",
            "iPad 9.3.86" => "ipad-9.3.86",
            "iPad 9.5.0" => "ipad-9.5.0",
            "iPhone 9.5.0" => "iphone-9.5.0",
            "Harmony 9.2.71" => "harmony-9.2.71",
            "自定义" => null,
            _ => throw new ArgumentException("未知 AppInfo 预设。")
        };
        if (file is null) return null;
        using var stream = typeof(LagrangeAppInfoPresets).Assembly.GetManifestResourceStream(
            $"ShiroBot.LagrangeAdapter.Configuration.Presets.{file}.json")
            ?? throw new InvalidDataException("内置 AppInfo 缺失。");
        return JsonNode.Parse(stream)!.AsObject();
    }
}
