using System.Reflection;
using System.Text.Json;
using Lagrange.Core.Common;
using ShiroBot.SDK.Config;

namespace ShiroBot.LagrangeAdapter;

internal static class LagrangeStorage
{
    private const string DataDirectoryKey = "data_directory";

    internal static string ResolveDataDir(IConfigContext context)
    {
        var configRoot = Path.GetDirectoryName(Path.GetFullPath(context.ConfigPath))!;
        if (ResolveInstanceId(context) is { } instanceId)
            return Path.GetFullPath(Path.Combine(configRoot, "data", instanceId));

        var values = context.Load<Dictionary<string, object>>();
        if (values.TryGetValue(DataDirectoryKey, out var stored))
        {
            if (stored is not string configured)
                throw new InvalidDataException($"{DataDirectoryKey} 必须是字符串。");
            if (!string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(configured, configRoot);
        }

        var relative = Path.Combine("data", Guid.NewGuid().ToString("N"));
        context.SetValue(DataDirectoryKey, relative);
        return Path.GetFullPath(relative, configRoot);
    }

    // Temporary bridge until the adapter SDK exposes the instance ID directly. Current ShiroBot
    // keeps it on ConfigContext; tests and newer hosts may expose a public InstanceId property.
    private static string? ResolveInstanceId(IConfigContext context)
    {
        object? value = null;
        for (var type = context.GetType(); type is not null && value is null; type = type.BaseType)
        {
            value = type.GetProperty("InstanceId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)?.GetValue(context)
                    ?? type.GetField("_instanceId", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)?.GetValue(context);
        }
        if (value is not string { Length: > 0 } id || id is "." or ".." || id.StartsWith('.') || id.EndsWith('.') ||
            id.Length > 64 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_') ||
            IsWindowsReservedName(id))
            return null;
        return id;
    }

    private static bool IsWindowsReservedName(string id)
    {
        var stem = id.IndexOf('.') is var dot && dot >= 0 ? id[..dot] : id;
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
               || (stem.Length == 4
                   && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                       || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                   && stem[3] is >= '1' and <= '9');
    }

    internal static FileStream Acquire(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        // Host shadow-copies package directories when another instance starts. Keep the lease
        // outside that tree so a running instance does not block its sibling's shadow copy.
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            normalized = normalized.ToUpperInvariant();
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(normalized)));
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

    internal static void ClearSession(IConfigContext context) =>
        context.SetValue("session_store", "");
}