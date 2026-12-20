using System.Text.Json;
using Lagrange.Core.Common;
using ShiroBot.SDK.Config;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeStorage
{
    internal static string ResolveDataDir(IConfigContext context) =>
        Path.GetDirectoryName(Path.GetFullPath(context.ConfigPath))!;

    internal static FileStream Acquire(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        // Host shadow-copies package directories when another instance starts. Keep the lease
        // outside that tree so a running instance does not block its sibling's shadow copy.
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir))));
        var lockRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "lagrange-session-locks");
        Directory.CreateDirectory(lockRoot);
        try
        {
            return new FileStream(Path.Combine(lockRoot, key + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("实例数据目录已被其他实例使用，请勿同时启动同一实例。", ex);
        }
    }

    internal static BotKeystore? ReadSession(IConfigContext context)
    {
        var values = context.Load<Dictionary<string, object>>();
        if (!values.TryGetValue("session_store", out var stored)) return null;
        if (stored is not string json) throw new InvalidDataException("session_store 必须是 JSON 字符串。");
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<BotKeystore>(json, LagrangeConnectionOptions.SessionJson) ??
              throw new InvalidDataException("session_store 内容为空。");
    }

    internal static void SaveSession(IConfigContext context, BotKeystore keystore) =>
        context.SetValue("session_store", JsonSerializer.Serialize(keystore, LagrangeConnectionOptions.SessionJson));
}