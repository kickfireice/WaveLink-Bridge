using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WaveLinkBridgeUnofficial.Tests;

/// <summary>
/// A minimal stand-in for Wave Link 3's local JSON-RPC WebSocket, listening on the first port the
/// client scans (1884). Answers the startup reads with empty lists and the Soundboard calls with the
/// shapes Elgato's own Stream Deck plugin reads. Records every request so tests assert the exact wire
/// payloads the plugin sends.
/// </summary>
internal sealed class FakeWaveLink : IAsyncDisposable
{
	public const int Port = 1884;

	private readonly HttpListener _listener = new();
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _accept;
	private readonly ConcurrentBag<WebSocket> _sockets = [];

	public FakeWaveLink()
	{
		_listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
		_listener.Start();
		_accept = Task.Run(AcceptLoopAsync);
	}

	public ConcurrentQueue<(string Method, JsonNode? Params)> Requests { get; } = new();

	/// <summary>The <c>getSounds</c> result; null makes <c>getSounds</c> answer with an RPC error
	/// (a Wave Link build without the Soundboard).</summary>
	public JsonNode? Sounds { get; set; } = JsonNode.Parse("""
		{ "sounds": [
			{ "id": "35162c39-ccf4-470b-8898-8a31f6f141fc", "friendlyName": "Death sound", "isPlaying": false,
			  "progress": 0, "image": { "imgData": "x", "isUserImage": true } },
			{ "id": "435bbcd9-7b87-445f-9505-82c7265d87de", "friendlyName": "ENRIQUE!", "categoryId": "cat-1", "isPlaying": false }
		] }
		""");

	/// <summary>The <c>getSoundCategories</c> result; null answers with an RPC error.</summary>
	public JsonNode? Categories { get; set; } = JsonNode.Parse("""{ "categories": [ { "id": "cat-1", "name": "Memes" } ] }""");

	public string RandomSoundId { get; set; } = "435bbcd9-7b87-445f-9505-82c7265d87de";

	public IEnumerable<JsonNode?> ParamsOf(string method) =>
		Requests.Where(r => r.Method == method).Select(r => r.Params);

	/// <summary>Sends a JSON-RPC notification to every connected client.</summary>
	public async Task NotifyAsync(string method, JsonNode @params)
	{
		var bytes = Encoding.UTF8.GetBytes(new JsonObject
		{
			["jsonrpc"] = "2.0",
			["method"] = method,
			["params"] = @params,
		}.ToJsonString());
		foreach (var socket in _sockets.Where(s => s.State == WebSocketState.Open))
		{
			await socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
		}
	}

	private async Task AcceptLoopAsync()
	{
		while (!_stop.IsCancellationRequested)
		{
			HttpListenerContext context;
			try
			{
				context = await _listener.GetContextAsync();
			}
			catch (Exception)
			{
				return;
			}

			if (!context.Request.IsWebSocketRequest)
			{
				context.Response.StatusCode = 400;
				context.Response.Close();
				continue;
			}

			_ = Task.Run(async () =>
			{
				try
				{
					var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
					_sockets.Add(ws);
					await ServeAsync(ws);
				}
				catch (Exception)
				{
					// Port probes connect and drop; that is expected.
				}
			});
		}
	}

	private async Task ServeAsync(WebSocket ws)
	{
		var buffer = new byte[65536];
		while (ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
		{
			var message = new List<byte>();
			WebSocketReceiveResult frame;
			do
			{
				frame = await ws.ReceiveAsync(buffer, _stop.Token);
				if (frame.MessageType == WebSocketMessageType.Close)
				{
					return;
				}

				message.AddRange(buffer.AsSpan(0, frame.Count).ToArray());
			}
			while (!frame.EndOfMessage);

			var request = JsonNode.Parse(Encoding.UTF8.GetString([.. message]))!;
			string method = request["method"]!.GetValue<string>();
			var @params = request["params"]?.DeepClone();
			Requests.Enqueue((method, @params));

			var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.GetValue<int>() };
			var result = Answer(method);
			if (result is null)
			{
				response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
			}
			else
			{
				response["result"] = result;
			}

			await ws.SendAsync(Encoding.UTF8.GetBytes(response.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);
		}
	}

	private JsonNode? Answer(string method) => method switch
	{
		"getApplicationInfo" => new JsonObject { ["appID"] = "EWL", ["version"] = "3.5.0.5259" },
		"setPluginInfo" => new JsonObject(),
		"getChannels" => new JsonObject { ["channels"] = new JsonArray() },
		"getMixes" => new JsonObject { ["mixes"] = new JsonArray() },
		"getInputDevices" => new JsonObject { ["inputDevices"] = new JsonArray() },
		"getOutputDevices" => new JsonObject { ["outputDevices"] = new JsonArray() },
		"getSounds" => Sounds?.DeepClone(),
		"getSoundCategories" => Categories?.DeepClone(),
		"triggerSound" => new JsonObject(),
		"triggerRandomSound" => new JsonObject { ["id"] = RandomSoundId },
		_ => null,
	};

	public async ValueTask DisposeAsync()
	{
		await _stop.CancelAsync();
		foreach (var socket in _sockets)
		{
			socket.Abort();
			socket.Dispose();
		}

		_listener.Stop();
		_listener.Close();
		try
		{
			await _accept;
		}
		catch (Exception)
		{
		}

		_stop.Dispose();
	}
}
