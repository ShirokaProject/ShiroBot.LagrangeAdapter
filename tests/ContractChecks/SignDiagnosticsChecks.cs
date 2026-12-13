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
        Console.WriteLine("Signing transport error categories, nested causes, HTTP status and credential redaction checks passed (8 cases).");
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
