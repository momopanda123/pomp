using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

/// <summary>Calls POMP's MCP endpoint the way agy does: one HTTP POST per message, from the descriptor of session/new.</summary>
internal sealed class AcpMcpClient
{
    private readonly string url, authorization;
    private string? session;
    private int id;

    internal AcpMcpClient(JObject descriptor)
    {
        url = (string)descriptor["url"]!;
        authorization = (string)descriptor["headers"]!.Single(header => (string?)header["name"] == "Authorization")["value"]!;
        // agy starts by probing for a newer protocol. The refusal must be a JSON-RPC error, not a failed connection.
        if ((int?)Request("server/discover", new JObject())["error"]?["code"] != -32601) throw new InvalidOperationException("The protocol probe was not declined.");
        if ((string?)Request("initialize", new JObject { ["protocolVersion"] = "2025-11-25" }).SelectToken("result.serverInfo.name") != "pomp-vs" || session == null)
            throw new InvalidOperationException("The VS MCP server was not initialized.");
        Post(new JObject { ["method"] = "notifications/initialized" });
    }

    /// <summary>The reply, or null when the server accepted the message without one.</summary>
    private JObject? Post(JObject message)
    {
        message["jsonrpc"] = "2.0";
        var body = Encoding.UTF8.GetBytes(message.ToString(Formatting.None));
        var reply = Send("POST", url, authorization, session, body, out var status, out var opened);
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Accepted)) throw new IOException("MCP HTTP status " + status + " for " + message["method"]);
        session = opened ?? session;
        return reply.Length == 0 ? null : JObject.Parse(reply);
    }

    internal static string Send(string method, string url, string? authorization, string? session, byte[]? body, out HttpStatusCode status, out string? opened, string? origin = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = method;
        request.Proxy = null;
        request.ServicePoint.Expect100Continue = false;
        request.Timeout = request.ReadWriteTimeout = 60000;
        if (authorization != null) request.Headers["Authorization"] = authorization;
        if (session != null) request.Headers["Mcp-Session-Id"] = session;
        if (origin != null) request.Headers["Origin"] = origin;
        if (body != null)
        {
            request.ContentType = "application/json";
            using var stream = request.GetRequestStream();
            stream.Write(body, 0, body.Length);
        }
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException ex) when (ex.Response is HttpWebResponse refused) { response = refused; }
        using (response)
        using (var reader = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false)))
        {
            status = response.StatusCode;
            opened = response.Headers["Mcp-Session-Id"];
            return reader.ReadToEnd();
        }
    }

    internal JObject Request(string method, JObject args)
    {
        var expected = Interlocked.Increment(ref id);
        var reply = Post(new JObject { ["id"] = expected, ["method"] = method, ["params"] = args }) ?? throw new IOException("No reply to " + method);
        if ((int?)reply["id"] != expected) throw new InvalidOperationException("A reply to another request: " + reply);
        return reply;
    }

    internal int Waits { get; private set; }

    internal static string? RunningId(string reply) => reply.Contains(" is still running, or waiting for the user's approval. ")
        ? reply.Split(' ').Single(word => word.StartsWith("acp-mcp-", StringComparison.Ordinal)) : null;

    internal string CallOnce(string name, JObject args)
    {
        var reply = Request("tools/call", new JObject { ["name"] = name, ["arguments"] = args });
        return (string?)reply.SelectToken("result.content[0].text") ?? (string?)reply.SelectToken("error.message") ?? reply.ToString();
    }

    /// <summary>The call's result, waiting for it as the reply asks.</summary>
    internal string Call(string name, JObject args)
    {
        var reply = CallOnce(name, args);
        for (; RunningId(reply) is string callId; Waits++) reply = CallOnce("wait_for_call", new JObject { ["callId"] = callId });
        return reply;
    }

    /// <summary>What agy does at its own limit or when the user stops: cancel the request, whose answer no longer matters.</summary>
    internal void Abandon(string name, JObject args)
    {
        var request = Interlocked.Increment(ref id);
        var call = Task.Run(() => Post(new JObject { ["id"] = request, ["method"] = "tools/call", ["params"] = new JObject { ["name"] = name, ["arguments"] = args } }));
        // The server ignores a cancellation that overtakes its request.
        while (!call.IsCompleted)
        {
            Post(new JObject { ["method"] = "notifications/cancelled", ["params"] = new JObject { ["requestId"] = request } });
            call.Wait(20);
        }
        if (call.GetAwaiter().GetResult() != null) throw new InvalidOperationException("An abandoned request was answered.");
    }

    internal void Close()
    {
        Send("DELETE", url, authorization, session, null, out var status, out _);
        if (status != HttpStatusCode.NoContent) throw new IOException("The MCP session did not close: " + status);
    }
}
