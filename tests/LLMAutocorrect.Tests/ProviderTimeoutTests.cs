using System.Net;
using System.Net.Http;
using LLMAutocorrect.Configuration;
using LLMAutocorrect.Providers;

internal static class ProviderTimeoutTests
{
    internal static void OllamaKeepsColdStartDeadline() => OllamaWaitsForSlowResponse(TimeSpan.Zero);

    internal static void OllamaWaitsForSlowResponse(TimeSpan responseDelay)
    {
        using var http = new HttpClient(new TestHttp(async (request, cancellationToken) =>
        {
            if (request.RequestUri?.AbsolutePath != "/api/chat") throw new InvalidOperationException("Expected Ollama chat.");
            await Task.Delay(responseDelay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"message":{"content":"{\"result\":true}"}}""")
            };
        }));
        var settings = new SettingsManager();
        settings.Current.Provider = AiProviderKind.Ollama;
        using var provider = new ProviderClient(settings, new MemorySecretStore(), http);
        if (http.Timeout != TimeSpan.FromMinutes(2)) throw new InvalidOperationException("Ollama's transport deadline changed.");
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var result = provider.GenerateJsonAsync("test", new { sample = "synthetic" }, new { type = "object" }, cancel.Token)
            .GetAwaiter().GetResult();
        if (!result.RootElement.GetProperty("result").GetBoolean()) throw new InvalidOperationException("Expected provider result.");
    }

    internal static void GeminiHasOwnDeadline()
    {
        using var http = new HttpClient(new TestHttp(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Expected cancellation.");
        })) { Timeout = TimeSpan.FromMinutes(2) };
        using var gemini = new GeminiClient(http, TimeSpan.FromMilliseconds(50));
        using var outerGuard = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { Generate(gemini, outerGuard.Token); }
        catch (ProviderUnavailableException ex) when (ex.ProviderStatus == "TIMEOUT" && ex.IsRetryable &&
            !outerGuard.IsCancellationRequested && http.Timeout == TimeSpan.FromMinutes(2)) { return; }
        throw new InvalidOperationException("Expected a Gemini-only timeout.");
    }

    internal static void GeminiHonorsCallerCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var http = new HttpClient(new TestHttp((_, token) =>
        {
            caller.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        }));
        using var gemini = new GeminiClient(http);
        try { Generate(gemini, caller.Token); }
        catch (OperationCanceledException) when (caller.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Caller cancellation should not become a provider timeout.");
    }

    private static void Generate(GeminiClient gemini, CancellationToken cancellationToken) =>
        gemini.GenerateJsonAsync(new Uri("https://gemini.example/v1beta/"), "gemini-test", "synthetic-key", "test",
            new { sample = "synthetic" }, new { type = "object" }, cancellationToken).GetAwaiter().GetResult().Dispose();

    private sealed class TestHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
