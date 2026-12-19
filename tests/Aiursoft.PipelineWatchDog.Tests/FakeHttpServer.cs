using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Aiursoft.PipelineWatchDog.Tests;

internal sealed class FakeHttpServer : IAsyncDisposable
{
    private readonly HttpListener listener;
    private readonly Func<HttpListenerRequest, string, FakeResponse> handler;
    private readonly CancellationTokenSource cts = new();
    private readonly Task loop;

    public string BaseUrl { get; }

    public FakeHttpServer(Func<HttpListenerRequest, string, FakeResponse> handler)
    {
        this.handler = handler;
        var port = GetFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        listener = new HttpListener();
        listener.Prefixes.Add(BaseUrl + "/");
        listener.Start();
        loop = Task.Run(ServeAsync);
    }

    private static int GetFreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private async Task ServeAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            try
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                var result = handler(context.Request, body);
                context.Response.StatusCode = (int)result.StatusCode;
                context.Response.ContentType = "application/json; charset=utf-8";
                if (result.Headers != null)
                {
                    foreach (var pair in result.Headers)
                    {
                        context.Response.Headers[pair.Key] = pair.Value;
                    }
                }

                var payload = Encoding.UTF8.GetBytes(result.Body);
                context.Response.ContentLength64 = payload.Length;
                await context.Response.OutputStream.WriteAsync(payload);
            }
            catch (Exception ex)
            {
                context.Response.StatusCode = 500;
                var payload = Encoding.UTF8.GetBytes(ex.Message);
                context.Response.ContentLength64 = payload.Length;
                await context.Response.OutputStream.WriteAsync(payload);
            }
            finally
            {
                context.Response.Close();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync();
        listener.Stop();
        listener.Close();
        try
        {
            await loop;
        }
        catch
        {
            // Ignore shutdown races.
        }

        cts.Dispose();
    }
}

internal sealed record FakeResponse(
    HttpStatusCode StatusCode,
    string Body,
    IReadOnlyDictionary<string, string>? Headers = null)
{
    public static FakeResponse Json(string body, IReadOnlyDictionary<string, string>? headers = null) =>
        new(HttpStatusCode.OK, body, headers);
}
