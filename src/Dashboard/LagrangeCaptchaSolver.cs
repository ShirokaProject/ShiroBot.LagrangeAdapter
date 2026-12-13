using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ShiroBot.LagrangeAdapter;

/// <summary>
/// Ephemeral loopback-only HTTP server hosted by LagrangeAdapter itself to render
/// Tencent Captcha locally without coupling Shirobot.Dashboard or relying on public helper sites.
/// </summary>
internal sealed class LagrangeCaptchaSolver : IDisposable
{
    private readonly TcpListener _listener;
    private readonly string _nonce;
    private readonly string _pageHtml;
    private readonly Func<string, string, CancellationToken, Task> _onSubmit;
    private readonly CancellationTokenSource _cts;
    private int _disposed;

    internal string Url { get; }

    internal LagrangeCaptchaSolver(
        JsonObject captchaParams,
        Func<string, string, CancellationToken, Task> onSubmit,
        TimeSpan? lifetime = null)
    {
        _onSubmit = onSubmit;
        _nonce = RandomNumberGenerator.GetHexString(32, lowercase: true);
        _pageHtml = BuildPageHtml(captchaParams, $"/captcha/{_nonce}/submit");
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(8);
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"http://127.0.0.1:{port}/captcha/{_nonce}";
        _cts = new CancellationTokenSource(lifetime ?? TimeSpan.FromMinutes(5));
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }
                _ = HandleClientAsync(client);
            }
        }
        finally
        {
            Dispose();
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var ioTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

                var raw = await ReadHttpRequestAsync(stream, ioTimeout.Token);
                if (raw is null) return;

                var (method, path, body) = raw.Value;
                var pagePath = $"/captcha/{_nonce}";
                var submitPath = $"/captcha/{_nonce}/submit";

                if (path == pagePath)
                {
                    if (method != "GET")
                    {
                        await WriteResponseAsync(stream, "405 Method Not Allowed", "text/plain; charset=utf-8", "Method Not Allowed", ioTimeout.Token);
                        return;
                    }
                    await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", _pageHtml, ioTimeout.Token, includeCsp: true);
                    return;
                }

                if (path == submitPath)
                {
                    if (method != "POST")
                    {
                        await WriteResponseAsync(stream, "405 Method Not Allowed", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"Method Not Allowed\"}", ioTimeout.Token);
                        return;
                    }
                    string ticket = "", randstr = "";
                    try
                    {
                        var parsed = JsonNode.Parse(body)?.AsObject();
                        ticket = parsed?["ticket"]?.GetValue<string>()?.Trim() ?? "";
                        randstr = parsed?["randstr"]?.GetValue<string>()?.Trim() ?? "";
                    }
                    catch
                    {
                        await WriteResponseAsync(stream, "400 Bad Request", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"请求 JSON 格式无效。\"}", ioTimeout.Token);
                        return;
                    }

                    if (ticket.Length is 0 or > 8192 || ticket.StartsWith("terror_", StringComparison.OrdinalIgnoreCase) || randstr.Length > 1024)
                    {
                        await WriteResponseAsync(stream, "400 Bad Request", "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"验证码结果无效，请重新滑块验证。\"}", ioTimeout.Token);
                        return;
                    }

                    try
                    {
                        await _onSubmit(ticket, randstr, ioTimeout.Token);
                        await WriteResponseAsync(stream, "200 OK", "application/json; charset=utf-8", "{\"ok\":true}", ioTimeout.Token);
                        // Stop accepting further connections after delivering 200 OK.
                        Dispose();
                    }
                    catch (Exception ex)
                    {
                        var msg = JsonSerializer.Serialize(new { ok = false, error = ex.Message });
                        await WriteResponseAsync(stream, "400 Bad Request", "application/json; charset=utf-8", msg, ioTimeout.Token);
                    }
                    return;
                }

                await WriteResponseAsync(stream, "404 Not Found", "text/plain; charset=utf-8", "Not Found", ioTimeout.Token);
            }
            catch
            {
                // Ignore client disconnect or timeout noise.
            }
        }
    }

    private static async Task<(string Method, string Path, string Body)?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[16384];
        var total = 0;
        var headerEnd = -1;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token);
            if (read == 0) break;
            total += read;
            headerEnd = FindHeaderEnd(buffer, total);
            if (headerEnd >= 0) break;
        }
        if (headerEnd < 0) return null;

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;
        var method = requestLine[0].ToUpperInvariant();
        var rawTarget = requestLine[1];
        var queryIdx = rawTarget.IndexOf('?');
        var path = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;

        var contentLength = 0;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(lines[i][(colon + 1)..].Trim(), out var parsedLen) &&
                parsedLen is >= 0 and <= 16384)
            {
                contentLength = parsedLen;
            }
        }

        var bodyStart = headerEnd + 4;
        var haveBody = total - bodyStart;
        if (contentLength == 0) return (method, path, "");

        var bodyBytes = new byte[contentLength];
        var copy = Math.Min(haveBody, contentLength);
        if (copy > 0) Buffer.BlockCopy(buffer, bodyStart, bodyBytes, 0, copy);
        var offset = copy;
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), token);
            if (read == 0) break;
            offset += read;
        }
        return (method, path, Encoding.UTF8.GetString(bodyBytes, 0, offset));
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        string contentType,
        string body,
        CancellationToken token,
        bool includeCsp = false)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        if (includeCsp)
        {
            sb.Append("Content-Security-Policy: default-src 'self' https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://turing.captcha.qcloud.com https://ssl.captcha.qq.com; script-src 'unsafe-inline' 'unsafe-eval' https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://*.gtimg.com https://turing.captcha.qcloud.com https://ssl.captcha.qq.com; style-src 'unsafe-inline' https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://*.gtimg.com; img-src 'self' data: blob: https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://*.gtimg.com https://*.qpic.cn; frame-src https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://ti.qq.com; connect-src 'self' https://*.captcha.qq.com https://*.captcha.qcloud.com https://*.captcha.gtimg.com https://*.tencent-cloud.com;\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, token);
        await stream.WriteAsync(bodyBytes, token);
        await stream.FlushAsync(token);
    }

    internal static string BuildPageHtml(JsonObject captchaParams, string submitPath)
    {
        var payload = new JsonObject
        {
            ["captcha"] = captchaParams.DeepClone(),
            ["submitPath"] = submitPath
        };
        var safeJson = payload.ToJsonString().Replace("<", "\\u003c").Replace(">", "\\u003e");
        return """
<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>QQ 安全滑块验证</title>
<style>
:root{color-scheme:light dark;font-family:system-ui,sans-serif;--page:#f7f8f4;--surface:#fff;--text:#252a26;--muted:#606860;--border:#dce2d6;--primary:#385d38;--on-primary:#fff;--ok:#2d6a2d;--err:#a82424;color:var(--text);background:var(--page)}
@media(prefers-color-scheme:dark){:root{--page:#1b1d1a;--surface:#252823;--text:#e5e8df;--muted:#bec6b7;--border:#454c40;--primary:#b1d3a1;--on-primary:#1c3718;--ok:#9ad19a;--err:#ffb4ab}}
*{box-sizing:border-box}body{margin:0;padding:32px 16px;display:flex;justify-content:center}
.card{width:100%;max-width:460px;background:var(--surface);border:1px solid var(--border);border-radius:20px;padding:24px}
h1{font-size:20px;margin:0 0 8px}p{margin:8px 0;line-height:1.6;color:var(--muted)}
#status{color:var(--text);font-weight:500}#status.ok{color:var(--ok)}#status.err{color:var(--err)}
.actions{display:flex;gap:10px;flex-wrap:wrap;margin-top:16px}
button{font:inherit;cursor:pointer;border:0;border-radius:24px;background:var(--primary);color:var(--on-primary);padding:10px 18px}
button:disabled{opacity:.5;cursor:wait}
textarea{width:100%;min-height:84px;margin-top:12px;padding:10px;border-radius:10px;border:1px solid var(--border);background:var(--page);color:var(--text);font-family:ui-monospace,monospace;font-size:12px}
[hidden]{display:none!important}
</style></head><body><main class="card">
<h1>QQ 安全滑块验证</h1>
<p>由本地 LagrangeAdapter 提供，验证完成后将自动提交到当前 QQ 登录流程，无需经过公网中转页。</p>
<p id="status" role="status">正在加载腾讯滑块组件…</p>
<div class="actions"><button id="retry" type="button" hidden>重新打开滑块</button><button id="copy" type="button" hidden>复制结果 JSON</button></div>
<textarea id="fallback" readonly hidden></textarea>
</main><script>
const CFG=__CFG__;
const statusEl=document.getElementById('status'),retryBtn=document.getElementById('retry'),copyBtn=document.getElementById('copy'),fbEl=document.getElementById('fallback');
function setStatus(text,cls=''){statusEl.textContent=text;statusEl.className=cls;}
function loadScript(src){return new Promise((res,rej)=>{const s=document.createElement('script');s.src=src;s.referrerPolicy='no-referrer';const t=setTimeout(()=>{s.remove();rej(new Error('加载超时'))},15000);s.onload=()=>{clearTimeout(t);res()};s.onerror=()=>{clearTimeout(t);s.remove();rej(new Error('脚本加载失败'))};document.head.appendChild(s);})}
async function ensureSdk(){if(typeof window.TencentCaptcha==='function')return;try{await loadScript('https://turing.captcha.qcloud.com/TCaptcha.js')}catch{await loadScript('https://ssl.captcha.qq.com/TCaptcha.js')}if(typeof window.TencentCaptcha!=='function')throw new Error('未能初始化 TencentCaptcha');}
async function openCaptcha(){
  retryBtn.hidden=true;setStatus('正在加载腾讯滑块组件…');
  try{await ensureSdk()}catch(e){setStatus('腾讯滑块组件加载失败：'+(e.message||e),'err');retryBtn.hidden=false;return}
  const c=CFG.captcha||{};
  const aid=String(c.aid||'2053843612');
  const opts={needFeedBack:false};
  if(c.sid)opts.userLanguage='zh-cn';
  if(c.uin)opts.uin=String(c.uin);
  if(c.sid)opts.sid=String(c.sid);
  if(c.cap_cd)opts.cap_cd=String(c.cap_cd);
  if(c.login_appid)opts.login_appid=String(c.login_appid);
  if(c.fromOldPc!==undefined)opts.fromOldPc=c.fromOldPc;
  setStatus('请在弹出的腾讯滑块中完成验证…');
  try{
    const instance=new window.TencentCaptcha(aid,async res=>{
      if(!res||res.ret!==0){setStatus('滑块验证已取消或未完成，可点击下方重试。','err');retryBtn.hidden=false;return}
      const ticket=String(res.ticket||'').trim(),randstr=String(res.randstr||'').trim();
      if(!ticket||ticket.startsWith('terror_')){setStatus('验证结果异常（'+ticket+'），请重新验证。','err');retryBtn.hidden=false;return}
      const jsonText=JSON.stringify({ticket,randstr});
      fbEl.value=jsonText;fbEl.hidden=false;copyBtn.hidden=false;
      setStatus('验证完成，正在自动提交到 QQ 登录…');
      try{
        const r=await fetch(CFG.submitPath,{method:'POST',headers:{'Content-Type':'application/json'},body:jsonText});
        const data=await r.json().catch(()=>({}));
        if(r.ok&&data.ok){setStatus('验证成功并已自动提交！你可以关闭此页面回到 ShiroBot。','ok');retryBtn.hidden=true;}
        else{setStatus('自动提交失败：'+(data.error||('HTTP '+r.status))+'，可复制下方 JSON 手动粘贴提交。','err');retryBtn.hidden=false;}
      }catch(err){setStatus('回传本地适配器失败：'+(err.message||err)+'，可复制下方 JSON 手动粘贴提交。','err');retryBtn.hidden=false;}
    },opts);
    instance.show();
  }catch(e){setStatus('启动滑块失败：'+(e.message||e),'err');retryBtn.hidden=false;}
}
retryBtn.onclick=openCaptcha;
copyBtn.onclick=async()=>{try{await navigator.clipboard.writeText(fbEl.value);setStatus('已复制结果 JSON，可回到登录页粘贴提交。','ok')}catch{fbEl.select();}};
openCaptcha();
</script></body></html>
""".Replace("__CFG__", safeJson, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
