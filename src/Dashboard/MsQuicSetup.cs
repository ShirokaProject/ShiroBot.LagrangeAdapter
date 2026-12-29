using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Lagrange.Core.Common;

namespace ShiroBot.LagrangeAdapter;

internal static class MsQuicSetup
{
    private static string Library => OperatingSystem.IsMacOS() ? "libmsquic.dylib" : "libmsquic.so.2";
    private static string MacPrefix => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? "/opt/homebrew" : "/usr/local";
    private static bool HasBrewLibrary => File.Exists(MacPrefix + "/opt/libmsquic/lib/libmsquic.2.dylib");
    private static readonly (string Arch, string Hash)? MacPackage = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => ("x86_64", "7acae336bc04f76d923157bd5e86f126ae5d66c81703b0ed8d3b4e79d4dcf772"),
        Architecture.Arm64 => ("arm64", "5d3f24eb4efe58eba07abc4e31e09c69a6e8a310bb49d8b5d04cf7196018e308"),
        _ => null
    };
    private const string Version = "2.6.5";
    private sealed record Package(string Arch, string Triplet, string ArchiveHash, string LibraryHash);
    private static readonly Package? LinuxPackage = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => new("amd64", "x86_64-linux-gnu",
            "87a548ee7537e0845be02711cc3817e93b329f4585cc6bf60482098f5a199d21",
            "23de28ea273128174090f078778f645bfedbc5f1befdcb6d4655a66b80587a33"),
        Architecture.Arm64 => new("arm64", "aarch64-linux-gnu",
            "d41b0dda458521e36a6006de6d1b96c117e3c6cbae47760f1b6e979147e55bd8",
            "62a31fb5fe38e98fe16277b6dfd29f8f9d8d1cfee676542def569aa916bc2fc1"),
        _ => null
    };

    private static bool Eligible()
    {
        if (!OperatingSystem.IsLinux() || LinuxPackage == null || !File.Exists("/usr/bin/dpkg-deb")) return false;
        try
        {
            var os = File.ReadLines("/etc/os-release").Where(l => l.StartsWith("ID=") || l.StartsWith("VERSION_ID="))
                .Select(l => l.Split('=', 2)).ToDictionary(a => a[0], a => a[1].Trim('"'));
            return int.TryParse(os.GetValueOrDefault("VERSION_ID")?.Split('.')[0], out int major) &&
                (os.GetValueOrDefault("ID") switch { "debian" => major >= 12, "ubuntu" => major >= 24, _ => false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static string FilePath(string config) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config))!, Library);
    private static bool Matches(string path, string expected)
    {
        using var input = File.OpenRead(path);
        return input.Length <= 16 << 20 && Convert.ToHexStringLower(SHA256.HashData(input)) == expected;
    }

    internal static void Initialize(string config)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        string? local = null;
        string? expected = OperatingSystem.IsMacOS() ? MacPackage?.Hash : LinuxPackage?.LibraryHash;
        if (expected != null)
        {
            var path = FilePath(config);
            try { if (File.Exists(path) && Matches(path, expected)) local = path; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        MediaUploadRoutes.ProbeQuic(local);
    }

    internal static JsonObject Describe(string config)
    {
        bool eligible = Eligible();
        bool exists = eligible && File.Exists(FilePath(config));
        var arch = RuntimeInformation.ProcessArchitecture;
        string platform, hint, command = "";
        if (OperatingSystem.IsMacOS())
        {
            platform = "macOS";
            eligible = OperatingSystem.IsMacOSVersionAtLeast(12) && MacPackage != null && !HasBrewLibrary;
            exists = File.Exists(FilePath(config));
            hint = HasBrewLibrary ? "已找到 Homebrew 库。请退出宿主，在 ShiroBot 目录用以下命令启动。" :
                exists ? "适配器配置目录已有 libmsquic.dylib。请完整重启宿主，若仍不可用请检查版本和架构。" :
                "推荐使用 Homebrew 安装 MsQuic，依赖和安全更新由包管理器维护。安装后请完整重启 ShiroBot。";
            command = HasBrewLibrary ?
                $"DYLD_LIBRARY_PATH=\"{MacPrefix}/opt/libmsquic/lib${{DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}}\" DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP3SUPPORT=1 ./ShiroBot" :
                "brew install libmsquic";
        }
        else if (OperatingSystem.IsWindows())
        {
            platform = "Windows";
            hint = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || Environment.OSVersion.Version.Build == 20348
                ? "MsQuic 随 .NET 分发。请检查 TLS 1.3 和 HTTP/3 是否启用，修复匹配架构的 .NET 运行时或重新部署自包含宿主。"
                : "请使用 Windows 11、Windows Server 2022 或更新版本。单独下载 DLL 无法补齐旧系统缺少的加密接口。";
        }
        else if (OperatingSystem.IsLinux())
        {
            platform = "Linux";
            hint = exists ? "适配器目录已有同名库，不会覆盖。请重启宿主。若仍不可用，检查库版本、架构、OpenSSL 3 和 libnuma1。" :
                eligible ? "推荐通过系统包管理器安装 libmsquic，由系统维护依赖和安全更新。安装后请完整重启宿主。" :
                "请在宿主实际运行的系统或容器中安装匹配架构的 libmsquic 2，确认动态链接器能找到 libmsquic.so.2，然后重启宿主。";
            var missing = new List<string>();
            if (eligible && LinuxPackage is { } package)
            {
                var root = "/usr/lib/" + package.Triplet;
                if (!File.Exists(Path.Combine(root, "libnuma.so.1"))) missing.Add("libnuma1");
                if (!File.Exists(Path.Combine(root, "libcrypto.so.3")))
                    missing.Add("openssl");
            }
            if (missing.Count != 0)
            {
                hint += " 标准路径未找到部分依赖，请在宿主环境中先补齐。";
                command = "# 已配置微软软件源时\nsudo apt-get install libmsquic " + string.Join(" ", missing);
            }
            else if (File.Exists("/usr/bin/apt-get") && !exists)
                command = "# 已配置微软软件源时\nsudo apt-get install libmsquic";
            else if (File.Exists("/sbin/apk")) command = "apk add libmsquic";
            else if (File.Exists("/usr/bin/dnf")) command = "sudo dnf install libmsquic";
        }
        else { platform = RuntimeInformation.OSDescription; hint = "请检查当前系统是否支持 .NET QUIC 和 TLS 1.3。"; }
        var disabled = AppContext.TryGetSwitch("System.Net.SocketsHttpHandler.Http3Support", out var enabled)
            ? !enabled : Environment.GetEnvironmentVariable("DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP3SUPPORT")?.ToLowerInvariant() is "0" or "false";
        if (disabled)
        {
            hint = "宿主已关闭 HTTP/3。请检查运行时开关 System.Net.SocketsHttpHandler.Http3Support 和环境变量 DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_HTTP3SUPPORT，启用后重启宿主。";
            command = "";
        }
        return new JsonObject { ["platform"] = $"{platform} · {arch}", ["hint"] = hint, ["command"] = command,
            ["library"] = Library,
            ["source"] = OperatingSystem.IsMacOS() ? "项目独立 GitHub Release（含静态链接的 OpenSSL 3.5.9，未公证）" : "微软 Debian 软件源（需要 OpenSSL 3 和 libnuma1）",
            ["disabled"] = disabled, ["download"] = eligible && !exists && !disabled };
    }

    private static async Task DownloadMacAsync(string config, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(12) || MacPackage is not { } package)
            throw new InvalidOperationException("当前架构或系统版本不支持备用下载。");
        var target = FilePath(config);
        if (HasBrewLibrary || File.Exists(target)) throw new IOException("已发现 MsQuic，未覆盖现有库。");
        const string releases = "https://github.com/ShirokaProject/ShiroBot.LagrangeAdapter/releases/download";
        var uri = $"{releases}/msquic-macos-{Version}/libmsquic-{package.Arch}.dylib";
        using var client = new HttpClient(new SocketsHttpHandler { MaxAutomaticRedirections = 4, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 8 << 20 };
        var bytes = await client.GetByteArrayAsync(uri, token);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != package.Hash)
            throw new InvalidDataException("MsQuic 动态库校验失败。");
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await output.WriteAsync(bytes, token);
            token.ThrowIfCancellationRequested();
            File.Move(staging, target, false);
        }
        finally { File.Delete(staging); }
    }

    internal static async Task DownloadAsync(string config, CancellationToken token)
    {
        if (OperatingSystem.IsMacOS())
        {
            await DownloadMacAsync(config, token);
            return;
        }
        if (!Eligible() || LinuxPackage is not { } package) throw new InvalidOperationException("当前系统不支持自动下载。");
        var target = FilePath(config);
        if (File.Exists(target)) throw new IOException("同名文件已存在，不会覆盖。");
        var temp = Directory.CreateTempSubdirectory("shiro-msquic-");
        var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
                { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 8 << 20 };
            var uri = $"https://packages.microsoft.com/debian/12/prod/pool/main/libm/libmsquic/libmsquic_{Version}_{package.Arch}.deb";
            var bytes = await client.GetByteArrayAsync(uri, token);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != package.ArchiveHash)
                throw new InvalidDataException("MsQuic 安装包校验失败。");
            var archive = Path.Combine(temp.FullName, "msquic.deb");
            await File.WriteAllBytesAsync(archive, bytes, token);
            // Extract only. Never invoke package installation or maintainer scripts.
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/dpkg-deb")
            {
                UseShellExecute = false, ArgumentList = { "--extract", archive, temp.FullName }
            }) ?? throw new IOException("无法解包 MsQuic。");
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(true);
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode != 0) throw new IOException("MsQuic 解包失败。");
            File.Copy(Path.Combine(temp.FullName, "usr", "lib", package.Triplet, $"libmsquic.so.{Version}"), staging);
            if (!Matches(staging, package.LibraryHash)) throw new InvalidDataException("MsQuic 动态库校验失败。");
            token.ThrowIfCancellationRequested();
            File.Move(staging, target, false);
        }
        finally
        {
            File.Delete(staging);
            temp.Delete(true);
        }
    }
}
