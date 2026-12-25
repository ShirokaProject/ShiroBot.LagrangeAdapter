using System.Net;
using System.Security.Authentication;
using ShiroBot.LagrangeAdapter;

namespace ContractChecks;

internal static class SignDiagnosticsChecks
{
    internal static async Task RunAsync()
    {
        foreach (var pathToken in new[] { false, true })
        foreach (var error in new[] { HttpRequestError.ConnectionError, HttpRequestError.NameResolutionError,
                     HttpRequestError.SecureConnectionError, HttpRequestError.Unknown })
            await SigningTransportFailurePreservesRedactedCause(pathToken, error);
        await SigningTrafficLoggingToggleAndRedactionCheck();
        Console.WriteLine("Signing transport error categories, nested causes, HTTP status, traffic logging toggle and credential redaction checks passed.");
    }

    private static async Task SigningTrafficLoggingToggleAndRedactionCheck()
    {
        var defaultConfig = new LagrangeAdapterConfig();
        if (defaultConfig.LogSignTraffic)
            throw new Exception("LogSignTraffic must default to false.");

        var config = new LagrangeAdapterConfig
        {
            SignServer = "https://sign.example.test/ipad/ss_secret_path_token",
            RuntimePassword = "secret-password",
            LogSignTraffic = false
        };
        var logs = new List<string>();
        using var handler = new StaticReplyHandler(
            HttpStatusCode.OK,
            "{\"code\":0,\"data\":{\"sign\":\"aabb\",\"token\":\"ss_secret_path_token\",\"extra\":\"secret-password\"}}");
        using var client = new LagrangeSignClient(config, CancellationToken.None, handler);
        client.ConfigureTrafficLog(logs.Add, () => config.LogSignTraffic);

        // Disabled: must emit no logs.
        await client.RequestAsync("sign", new { uin = 123456L, cmd = "wtlogin.login", buffer = "abcd", seq = 1 });
        if (logs.Count != 0)
            throw new Exception("Signing traffic log emitted entries while LogSignTraffic was disabled.");

        // Enabled dynamically: must emit request and response with secrets redacted.
        config.LogSignTraffic = true;
        await client.RequestAsync("sign", new { uin = 123456L, cmd = "wtlogin.login", buffer = "abcd", seq = 2 });
        if (logs.Count != 2 ||
            !logs[0].Contains("--> POST sign", StringComparison.Ordinal) ||
            !logs[0].Contains("\"cmd\":\"wtlogin.login\"", StringComparison.Ordinal) ||
            !logs[1].Contains("<-- POST sign HTTP 200", StringComparison.Ordinal) ||
            !logs[1].Contains("\"sign\":\"aabb\"", StringComparison.Ordinal))
            throw new Exception("Signing traffic log did not capture request and response bodies.");
        foreach (var line in logs)
            if (line.Contains("ss_secret_path_token", StringComparison.Ordinal) ||
                line.Contains("secret-password", StringComparison.Ordinal))
                throw new Exception("Signing traffic log leaked credentials.");

        // Non-200 error response: must still capture raw HTTP status & body before throwing.
        logs.Clear();
        using var errorHandler = new StaticReplyHandler(HttpStatusCode.BadRequest, "{\"code\":-1,\"msg\":\"bad payload\"}");
        using var errorClient = new LagrangeSignClient(config, CancellationToken.None, errorHandler);
        errorClient.ConfigureTrafficLog(logs.Add);
        try
        {
            await errorClient.RequestAsync("energy", new { uin = 123456L, cmd = "810_2" });
            throw new Exception("Expected HTTP 400 signing request to fail.");
        }
        catch (HttpRequestException) { }
        if (logs.Count != 2 ||
            !logs[0].Contains("--> POST energy", StringComparison.Ordinal) ||
            !logs[1].Contains("<-- POST energy HTTP 400", StringComparison.Ordinal) ||
            !logs[1].Contains("bad payload", StringComparison.Ordinal))
            throw new Exception("Signing traffic log did not capture HTTP error response body.");
    }

    private sealed class StaticReplyHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }

    private static async Task SigningTransportFailurePreservesRedactedCause(bool pathToken, HttpRequestError error)
    {
        var options = new LagrangeAdapterConfig
        {
            SignServer = "https://sign.example.test/api" + (pathToken ? "/ss_synthetic_path_token" : ""),
            SignToken = pathToken ? "" : "synthetic-bearer-token",
            RuntimePassword = "synthetic/password"
        };
        HttpStatusCode? status = error == HttpRequestError.Unknown ? HttpStatusCode.ServiceUnavailable : null;
        var failure = new HttpRequestException(error, "An error occurred while sending the request.",
            new IOException($"fixture transport failure at {options.SignServer}: {options.SignToken}",
                new AuthenticationException($"fixture root cause {options.RuntimePassword} {Uri.EscapeDataString(options.RuntimePassword)}")), status);
        using var handler = new FailureHandler(failure);
        using var client = new LagrangeSignClient(options, CancellationToken.None, handler);
        try
        {
            await client.RequestAsync("api/sign/sec-sign", new { command = "fixture" });
            throw new Exception("A failed signing request was reported as successful.");
        }
        catch (HttpRequestException exception)
        {
            if (exception.HttpRequestError != error || exception.StatusCode != status || handler.Calls != 1 ||
                !exception.Message.Contains(error.ToString(), StringComparison.Ordinal) ||
                !exception.Message.Contains("IOException: fixture transport failure", StringComparison.Ordinal) ||
                !exception.Message.Contains("AuthenticationException: fixture root cause", StringComparison.Ordinal))
                throw new Exception("Signing failures lost their error category, HTTP status or nested cause.");

            var diagnostic = exception.ToString();
            foreach (var secret in new[] { options.SignServer, "ss_synthetic_path_token", "synthetic-bearer-token",
                         options.RuntimePassword, Uri.EscapeDataString(options.RuntimePassword) })
                if (diagnostic.Contains(secret, StringComparison.Ordinal))
                    throw new Exception("Signing failure diagnostics leaked credentials.");
        }
    }

    private sealed class FailureHandler(HttpRequestException failure) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromException<HttpResponseMessage>(failure);
        }
    }
}
