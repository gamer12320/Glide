using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Glide;

internal sealed class LiveError(string message, bool fatal) : Exception(message) { public bool Fatal { get; } = fatal; }

/// <summary>What both Gemini protocols have in common. Events are raised on the receive loop.</summary>
internal abstract class LiveClient(Settings settings) : IAsyncDisposable
{
    protected readonly Settings S = settings;
    protected ClientWebSocket? Ws;
    readonly SemaphoreSlim _send = new(1, 1);

    public event Action<byte[], int>? Audio;
    public event Action? Interrupted;
    public event Action<string, bool, bool>? Transcript; // text, isUser, final
    public event Action<List<ToolCall>>? ToolCalls;
    public event Action<string>? ToolCancelled;
    public event Action<bool>? Idle; // true = the model finished and waits
    /// <summary>The server asked to reconnect soon.</summary>
    public event Action? ReconnectWanted;

    public abstract bool AcceptsText { get; }
    /// <summary>After repeated failures: start a new session with fewer optional settings.</summary>
    public abstract void Simplify();
    public abstract Task ConnectAsync(CancellationToken ct);
    public abstract Task SendAudio(byte[] pcm16k, CancellationToken ct);
    public abstract Task SendImage(byte[] jpeg, CancellationToken ct);
    public abstract Task SendText(string text, CancellationToken ct);
    public abstract Task SendResults(List<(ToolCall call, JsonObject result)> results, CancellationToken ct);
    protected abstract void Handle(JsonObject msg);

    protected static string Endpoint => Environment.GetEnvironmentVariable("GLIDE_ENDPOINT") is { Length: > 0 } e ? e.TrimEnd('/') : "wss://generativelanguage.googleapis.com";

    protected async Task Open(string path, CancellationToken ct)
    {
        Ws?.Dispose();
        Ws = new ClientWebSocket();
        Ws.Options.SetRequestHeader("x-goog-api-key", S.ApiKey);
        Ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        Ws.Options.CollectHttpResponseDetails = true;
        try { await Ws.ConnectAsync(new Uri(Endpoint + path), ct).WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (Exception e) when (e is WebSocketException or TimeoutException or HttpRequestException)
        {
            int code = (int)Ws.HttpStatusCode;
            throw code switch
            {
                400 or 401 or 403 => new LiveError($"Google weigert de verbinding ({code}). Controleer de API-sleutel en of je project toegang heeft tot {S.Model}.", true),
                404 => new LiveError($"Model of adres niet gevonden (404) voor {S.Model}.", true),
                429 => new LiveError("De limiet van je Gemini-project is bereikt (429). Wacht even of controleer je abonnement.", true),
                _ => new LiveError("Geen verbinding met Google: " + e.Message, false),
            };
        }
    }

    protected async Task Send(JsonObject o, CancellationToken ct)
    {
        var ws = Ws;
        if (ws is not { State: WebSocketState.Open }) throw new LiveError("De verbinding is verbroken.", false);
        var bytes = Encoding.UTF8.GetBytes(o.ToJsonString());
        await _send.WaitAsync(ct);
        // A send may not be cancelled halfway: that would break the socket.
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        catch (Exception e) when (e is WebSocketException or ObjectDisposedException or InvalidOperationException) { throw new LiveError("Verzenden mislukt: " + e.Message, false); }
        finally { _send.Release(); }
    }

    protected async Task<JsonObject?> Receive(CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult r;
            try { r = await Ws!.ReceiveAsync(buf, ct); }
            catch (WebSocketException e) { throw new LiveError("De verbinding viel weg: " + e.Message, false); }
            if (r.MessageType == WebSocketMessageType.Close)
            {
                var why = Ws.CloseStatusDescription ?? "";
                int code = (int)(Ws.CloseStatus ?? 0);
                Log.Warn($"Server sloot de verbinding: {code} {why}");
                bool auth = why.Contains("API key", StringComparison.OrdinalIgnoreCase) || why.Contains("permission", StringComparison.OrdinalIgnoreCase);
                bool quota = why.Contains("quota", StringComparison.OrdinalIgnoreCase) || why.Contains("billing", StringComparison.OrdinalIgnoreCase);
                if (code is 1011 or 1013 or 1014) throw new LiveError($"Storing bij Google ({code}): {why} Probeer het later opnieuw of kies het andere model bij Instellingen.", quota) { Data = { ["code"] = code } };
                throw new LiveError(code == 1000 && why.Length == 0 ? "De sessie is beëindigd." : $"Google sloot de sessie ({code}): {why}", auth || quota || code is 1007) { Data = { ["code"] = code } };
            }
            ms.Write(buf, 0, r.Count);
            if (ms.Length > 64 * 1024 * 1024) throw new LiveError("Ongeldig groot bericht ontvangen.", false);
            if (r.EndOfMessage) break;
        }
        try { return JsonNode.Parse(ms.ToArray()) as JsonObject; }
        catch (JsonException) { Log.Warn("Onleesbaar bericht van de server overgeslagen."); return null; }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
            if (await Receive(ct) is { } m)
                try { Handle(m); }
                catch (Exception e) when (e is InvalidOperationException or FormatException) { Log.Warn("Onverwacht berichtformaat overgeslagen: " + e.Message); }
    }

    protected void OnAudio(string b64, int rate) => Audio?.Invoke(Convert.FromBase64String(b64), rate);
    protected void OnInterrupted() => Interrupted?.Invoke();
    protected void OnTranscript(string t, bool user, bool final) => Transcript?.Invoke(t, user, final);
    protected void OnTools(List<ToolCall> c) => ToolCalls?.Invoke(c);
    protected void OnToolCancelled(string id) => ToolCancelled?.Invoke(id);
    protected void OnIdle(bool idle) => Idle?.Invoke(idle);
    protected void OnReconnectWanted() => ReconnectWanted?.Invoke();

    /// <summary>"audio/pcm;rate=24000" to 24000.</summary>
    protected static int Rate(string? mime, int def)
    {
        var i = mime?.IndexOf("rate=", StringComparison.OrdinalIgnoreCase) ?? -1;
        return i >= 0 && int.TryParse(new string(mime![(i + 5)..].TakeWhile(char.IsDigit).ToArray()), out int r) ? r : def;
    }

    protected virtual Task Goodbye() => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Ws is { State: WebSocketState.Open })
            {
                await Goodbye();
                using var c = new CancellationTokenSource(1500);
                await Ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, c.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or LiveError or ObjectDisposedException) { }
        Ws?.Dispose();
    }
}

/// <summary>Gemini 4 Live over the BidiGenerateContent WebSocket (v1beta).</summary>
internal sealed class BidiClient(Settings s) : LiveClient(s)
{
    string? _handle;
    static int _tier; // remembered for the session: which optional settings the server accepted

    public override bool AcceptsText => true;
    public override void Simplify() { _handle = null; if (_tier < 2) _tier++; Log.Warn($"Nieuwe sessie met minder opties (niveau {_tier})."); }

    JsonObject Setup(int tier)
    {
        var gen = new JsonObject { ["responseModalities"] = new JsonArray("AUDIO") };
        if (tier == 0)
        {
            gen["mediaResolution"] = "MEDIA_RESOLUTION_HIGH";
            gen["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = S.ThinkingLevel.ToUpperInvariant() };
        }
        if (S.Voice.Length > 0) gen["speechConfig"] = new JsonObject { ["voiceConfig"] = new JsonObject { ["prebuiltVoiceConfig"] = new JsonObject { ["voiceName"] = S.Voice } } };
        var setup = new JsonObject
        {
            ["model"] = "models/" + S.Model.Replace("models/", ""),
            ["generationConfig"] = gen,
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = Tools.Prompt(S.Language) }) },
            ["tools"] = Tools.ForBidi(),
        };
        if (tier <= 1)
        {
            setup["inputAudioTranscription"] = new JsonObject();
            setup["outputAudioTranscription"] = new JsonObject();
            setup["contextWindowCompression"] = new JsonObject { ["slidingWindow"] = new JsonObject() };
            var res = new JsonObject();
            if (_handle != null) res["handle"] = _handle;
            setup["sessionResumption"] = res;
            setup["realtimeInputConfig"] = new JsonObject { ["turnCoverage"] = "TURN_INCLUDES_AUDIO_ACTIVITY_AND_ALL_VIDEO" };
        }
        return new() { ["setup"] = setup };
    }

    public override async Task ConnectAsync(CancellationToken ct)
    {
        while (true)
        {
            await Open("/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent", ct);
            await Send(Setup(_tier), ct);
            try
            {
                using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                t.CancelAfter(TimeSpan.FromSeconds(20));
                while (true)
                    if (await Receive(t.Token) is { } m) { if (m.ContainsKey("setupComplete")) return; Handle(m); }
            }
            catch (LiveError e) when (e.Data["code"] is 1007 or 1008 && _handle != null && e.Message.Contains("handle", StringComparison.OrdinalIgnoreCase)) { Log.Warn("Oude sessie kan niet worden hervat; nieuwe sessie."); _handle = null; }
            catch (LiveError e) when (e.Data["code"] is 1007 && _tier < 2 && !e.Message.Contains("API key", StringComparison.OrdinalIgnoreCase))
            {
                // A model that does not know an optional setting should still work.
                _tier++;
                Log.Warn($"Server accepteert een optionele instelling niet; opnieuw met minder opties (niveau {_tier}).");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LiveError("Google bevestigde de sessie niet op tijd.", false); }
        }
    }

    public override Task SendAudio(byte[] d, CancellationToken ct) => Send(new() { ["realtimeInput"] = new JsonObject { ["audio"] = new JsonObject { ["data"] = Convert.ToBase64String(d), ["mimeType"] = "audio/pcm;rate=16000" } } }, ct);
    public override Task SendImage(byte[] d, CancellationToken ct) => Send(new() { ["realtimeInput"] = new JsonObject { ["video"] = new JsonObject { ["data"] = Convert.ToBase64String(d), ["mimeType"] = "image/jpeg" } } }, ct);
    public override Task SendText(string t, CancellationToken ct) => Send(new() { ["realtimeInput"] = new JsonObject { ["text"] = t } }, ct);
    public override Task SendResults(List<(ToolCall call, JsonObject result)> rs, CancellationToken ct) => Send(new()
    {
        ["toolResponse"] = new JsonObject
        {
            ["functionResponses"] = new JsonArray(rs.Select(r => (JsonNode)new JsonObject { ["id"] = r.call.Id, ["name"] = r.call.Name, ["response"] = r.result.DeepClone() }).ToArray()),
        },
    }, ct);

    protected override void Handle(JsonObject m)
    {
        if (m["serverContent"] is JsonObject sc)
        {
            if (sc["interrupted"]?.GetValue<bool>() == true) OnInterrupted();
            if (sc["inputTranscription"]?["text"]?.GetValue<string>() is { Length: > 0 } it) OnTranscript(it, true, true);
            if (sc["outputTranscription"]?["text"]?.GetValue<string>() is { Length: > 0 } ot) OnTranscript(ot, false, true);
            if (sc["modelTurn"]?["parts"] is JsonArray parts)
                foreach (var p in parts)
                    if (p?["inlineData"] is JsonObject d && d["data"]?.GetValue<string>() is { } b64) OnAudio(b64, Rate(d["mimeType"]?.GetValue<string>(), 24000));
            if (sc["turnComplete"]?.GetValue<bool>() == true) OnIdle(sc["interactionStatus"]?.GetValue<string>() is not "IN_PROGRESS" and not "REQUIRES_ACTION");
        }
        if (m["toolCall"]?["functionCalls"] is JsonArray calls)
            OnTools(calls.OfType<JsonObject>().Select(c => new ToolCall(c["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"), c["name"]?.GetValue<string>() ?? "", c["args"]?.DeepClone() as JsonObject ?? [])).ToList());
        if (m["toolCallCancellation"]?["ids"] is JsonArray ids) foreach (var i in ids) if (i != null) OnToolCancelled(i.GetValue<string>());
        if (m["sessionResumptionUpdate"] is JsonObject ru && ru["newHandle"]?.GetValue<string>() is { Length: > 0 } h) _handle = h;
        if (m["goAway"] is JsonObject go) { Log.Info("Server vraagt om opnieuw te verbinden: " + go.ToJsonString()); OnReconnectWanted(); }
    }
}

/// <summary>Gemini Live Duplex 1 over the Live Interactions WebSocket (v1beta): hears, sees and speaks at the same time.</summary>
internal sealed class DuplexClient(Settings s) : LiveClient(s)
{
    string? _id;
    int _rate = 24000;
    readonly HashSet<string> _userTranscripts = [];

    public override bool AcceptsText => false; // Duplex 1 rejects separate text turns
    public override void Simplify() { _id = null; Log.Warn("Nieuwe sessie zonder de vorige te hervatten."); }

    public override async Task ConnectAsync(CancellationToken ct)
    {
        await Open("/v1beta/interactions/live", ct);
        if (_id != null) await Send(new() { ["event_type"] = "interaction.connect", ["id"] = _id }, ct);
        else
        {
            var gen = new JsonObject { ["thinking_level"] = S.ThinkingLevel == "minimal" ? "low" : S.ThinkingLevel };
            if (S.Voice.Length > 0) gen["speech_config"] = new JsonArray(new JsonObject { ["voice"] = S.Voice, ["language"] = S.Language });
            await Send(new()
            {
                ["event_type"] = "interaction.create", ["model"] = S.Model, ["store"] = false,
                ["system_instruction"] = Tools.Prompt(S.Language), ["tools"] = Tools.ForInteractions(), ["generation_config"] = gen,
            }, ct);
        }
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (true)
                if (await Receive(t.Token) is { } m)
                    foreach (var e in Events(m))
                    {
                        var type = e["event_type"]?.GetValue<string>();
                        if (type == "error") { bool hadId = _id != null; _id = null; throw new LiveError("Google meldt: " + (e["error"]?["message"]?.GetValue<string>() ?? "onbekende fout"), !hadId); }
                        if (type is "interaction.created" or "interaction.connected") { _id = e["interaction_id"]?.GetValue<string>() ?? e["interaction"]?["id"]?.GetValue<string>() ?? _id; return; }
                    }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new LiveError("Google bevestigde de sessie niet op tijd.", false); }
    }

    static IEnumerable<JsonObject> Events(JsonObject m) => m["events"] is JsonArray a ? a.OfType<JsonObject>() : [m];

    public override Task SendAudio(byte[] d, CancellationToken ct) => Send(new() { ["event_type"] = "input.audio.append", ["data"] = Convert.ToBase64String(d) }, ct);
    public override Task SendImage(byte[] d, CancellationToken ct) => Send(new() { ["event_type"] = "input.video.append", ["mime_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(d) }, ct);
    public override Task SendText(string t, CancellationToken ct) => throw new LiveError("Live Duplex 1 accepteert geen getypte opdrachten. Spreek de opdracht in of kies Gemini 4 Live.", false);
    public override async Task SendResults(List<(ToolCall call, JsonObject result)> rs, CancellationToken ct)
    {
        foreach (var (call, result) in rs)
            await Send(new() { ["event_type"] = "function_result", ["call_id"] = call.Id, ["name"] = call.Name, ["is_error"] = result["ok"]?.GetValue<bool>() == false, ["result"] = result.DeepClone() }, ct);
    }
    protected override Task Goodbye() => Send(new() { ["event_type"] = "interaction.cancel" }, CancellationToken.None);

    protected override void Handle(JsonObject m)
    {
        foreach (var e in Events(m))
            switch (e["event_type"]?.GetValue<string>())
            {
                case "output.audio.start": _rate = Rate(e["mime_type"]?.GetValue<string>(), 24000); break;
                case "output.audio.append": if (e["data"]?.GetValue<string>() is { } b) OnAudio(b, _rate); break;
                case "output.interrupted": OnInterrupted(); break;
                case "output.transcript.start":
                    if (e["source"]?.GetValue<string>() == "user" && e["transcript_id"]?.GetValue<string>() is { } ut) _userTranscripts.Add(ut);
                    break;
                case "output.transcript.delta":
                    if (e["text"]?.GetValue<string>() is { Length: > 0 } t) OnTranscript(t, _userTranscripts.Contains(e["transcript_id"]?.GetValue<string>() ?? ""), e["transcription_type"]?.GetValue<string>() != "interim");
                    break;
                case "output.transcript.stop": _userTranscripts.Remove(e["transcript_id"]?.GetValue<string>() ?? ""); break;
                case "function_call":
                    var args = e["arguments"] is JsonObject o ? (JsonObject)o.DeepClone() : e["arguments"] is JsonValue v && v.TryGetValue(out string? js) ? JsonNode.Parse(js) as JsonObject ?? [] : [];
                    OnTools([new(e["call_id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N"), e["name"]?.GetValue<string>() ?? "", args)]);
                    break;
                case "interaction.status_update": OnIdle(e["status"]?.GetValue<string>() == "idle"); break;
                case "interaction.requires_reconnection": OnReconnectWanted(); break;
                case "interaction.completed" or "interaction.cancelled": _id = null; throw new LiveError("De sessie is door Google beëindigd.", false);
                case "error": throw new LiveError("Google meldt: " + (e["error"]?["message"]?.GetValue<string>() ?? "onbekende fout"), false);
            }
    }
}
