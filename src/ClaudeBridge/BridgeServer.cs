namespace ClaudeBridge;

using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using Godot;

/// <summary>
///   Small local HTTP server. Only listens on localhost. Every route returns JSON.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    private static readonly TimeSpan MainThreadTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly HttpListener listener = new();
    private readonly MainThreadDispatcher dispatcher;
    private readonly Dictionary<string, Func<HttpListenerRequest, object>> mainThreadRoutes = new();
    private readonly Dictionary<string, Func<HttpListenerRequest, object>> backgroundRoutes = new();
    private Thread? thread;

    public BridgeServer(int port, MainThreadDispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        listener.Prefixes.Add($"http://localhost:{port}/");
    }

    public bool IsListening => listener.IsListening;

    /// <summary>
    ///   Registers a route whose handler runs on the main thread (needed for any game state access)
    /// </summary>
    public void OnMainThread(string path, Func<HttpListenerRequest, object> handler)
    {
        mainThreadRoutes[path] = handler;
    }

    /// <summary>
    ///   Registers a route that is answered directly on the server thread
    /// </summary>
    public void OnBackground(string path, Func<HttpListenerRequest, object> handler)
    {
        backgroundRoutes[path] = handler;
    }

    public void Start()
    {
        listener.Start();
        thread = new Thread(Loop) { IsBackground = true, Name = "ClaudeBridgeHttp" };
        thread.Start();
    }

    public void Dispose()
    {
        try
        {
            listener.Stop();
            listener.Close();
        }
        catch (Exception e)
        {
            GD.PrintErr("[ClaudeBridge] Error stopping server: ", e);
        }
    }

    private static void Write(HttpListenerContext context, int status, object body)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, JsonOptions));
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
        context.Response.OutputStream.Close();
    }

    private void Loop()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = listener.GetContext();
            }
            catch (Exception)
            {
                // Listener was stopped
                return;
            }

            ThreadPool.QueueUserWorkItem(_ => Handle(context));
        }
    }

    private void Handle(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath.TrimEnd('/') ?? string.Empty;
        if (path.Length == 0)
            path = "/";

        try
        {
            if (backgroundRoutes.TryGetValue(path, out var background))
            {
                Write(context, 200, background(context.Request));
            }
            else if (mainThreadRoutes.TryGetValue(path, out var handler))
            {
                var result = dispatcher.Run(() => handler(context.Request), MainThreadTimeout).GetAwaiter()
                    .GetResult();
                Write(context, 200, result);
            }
            else
            {
                Write(context, 404, new { ok = false, error = "unknown path", path });
            }
        }
        catch (TimeoutException)
        {
            Write(context, 503, new { ok = false, error = "game main thread did not respond in time" });
        }
        catch (Exception e)
        {
            GD.PrintErr("[ClaudeBridge] Request ", path, " failed: ", e);
            try
            {
                Write(context, 500, new { ok = false, error = e.GetType().Name, message = e.Message });
            }
            catch (Exception)
            {
                // Client already gone
            }
        }
    }
}
