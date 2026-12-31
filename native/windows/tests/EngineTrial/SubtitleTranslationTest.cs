using System.Net;
using System.Text.Json;
using Viora.WinUI.EngineTrial;

internal static class SubtitleTranslationTest
{
    // Simulate a delayed response that finishes after the active cue changes.
    private sealed class Service : HttpMessageHandler
    {
        public readonly TaskCompletionSource Delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Superseded;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (request.RequestUri?.AbsoluteUri != "http://127.0.0.1:11434/v1/chat/completions") throw new Exception("unexpected translation destination");
            using var parsed = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var cue = parsed.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
            if (cue == "timeout") throw new TaskCanceledException("deadline");
            if (cue == "model") return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (cue == "old")
            {
                Delayed.SetResult();
                await Release.Task;
                Superseded = token.IsCancellationRequested;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(cue == "invalid" ? """{"choices":[]}""" :
                    JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "translated " + cue } } } })),
            };
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        using var service = new Service();
        using var http = new HttpClient(service);
        var session = new SubtitleTranslator(11434, "local-model", "英语", http);
        var previous = session.Translate("old");
        await service.Delayed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var next = await session.Translate("next");
        service.Release.SetResult();
        check(await previous is null && service.Superseded && next == "translated next", "late translation cannot overwrite a new subtitle");
        check(await session.Translate("") is null && await session.Translate(new string('A', 2049)) is null && service.Calls == 2,
            "blank and oversized subtitle events never reach the service");
        try { await session.Translate("invalid"); check(false, "invalid model response"); }
        catch (InvalidDataException) { check(true, "invalid model response is a visible error"); }
        async Task<bool> StopAfter(string text)
        {
            try { await session.Translate(text); throw new Exception("expected a translation failure"); }
            catch (Exception e) when (e is TaskCanceledException or HttpRequestException) { return session.ShouldStop(e); }
        }
        check(!await StopAfter("timeout") && await session.Translate("recovered") == "translated recovered" &&
            session.ConsecutiveFailures == 0, "one failed translation leaves the next cue available and success resets failures");
        check(!await StopAfter("timeout") && !await StopAfter("timeout") && await StopAfter("timeout"),
            "three consecutive timeouts disable the translator");
        await session.Translate("ready");
        check(await StopAfter("model"), "a missing local model fails on the first cue without retrying every line");
    }
}
