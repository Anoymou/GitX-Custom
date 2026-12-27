sealed class FakeAssistant : HttpMessageHandler
{
    public string? LastChatBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri?.AbsolutePath;
        if (path == "/v1/models")
        {
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status_code":200,"body":{"data":[{"id":"gpt-4o-mini"},{"id":"deepseek-chat"},{"id":"gpt-4o-mini"}]}}""")
            };
        }
        if (path == "/v1/chat/completions")
        {
            LastChatBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status_code":200,"body":{"choices":[{"message":{"content":"feat: example"}}]}}""")
            };
        }
        throw new Exception("Wrong endpoint: " + path);
    }
}
