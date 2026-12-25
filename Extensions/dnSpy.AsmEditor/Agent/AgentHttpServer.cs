using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.AsmEditor.Agent {
	/// <summary>
	/// Loopback JSON-RPC 2.0 / OpenAI-tool-schema bridge consumed by the embedded Python agent
	/// (or any external agent implementing OpenAI native tool calling).
	/// </summary>
	sealed class AgentHttpServer : IDisposable {
		readonly AgentConfig config;
		readonly AgentEventBus events;
		readonly AgentDnSpyBridge bridge;
		readonly HttpListener listener = new HttpListener();
		Thread? worker;
		volatile bool running;
		public string BaseUrl { get; private set; } = "";
		public int Port { get; private set; }

		public AgentHttpServer(AgentConfig config, AgentEventBus events, AgentDnSpyBridge bridge) {
			this.config = config;
			this.events = events;
			this.bridge = bridge;
		}

		static int FindFreePort() {
			var l = new TcpListener(IPAddress.Loopback, 0);
			l.Start();
			int port = ((IPEndPoint)l.LocalEndpoint).Port;
			l.Stop();
			return port;
		}

		public void Start() {
			if (running)
				return;
			Port = config.BridgePort > 0 ? config.BridgePort : FindFreePort();
			BaseUrl = $"http://127.0.0.1:{Port}/";
			listener.Prefixes.Clear();
			listener.Prefixes.Add(BaseUrl);
			try {
				listener.Start();
			}
			catch (HttpListenerException ex) {
				events.Log("error", "bridge", $"HttpListener failed on {BaseUrl}: {ex.Message}");
				return;
			}
			running = true;
			worker = new Thread(ListenLoop) { IsBackground = true, Name = "dnSpyAgentBridge" };
			worker.Start();
			File.WriteAllText(config.BridgeFile, JsonConvert.SerializeObject(new {
				url = BaseUrl,
				port = Port,
				token = config.BridgeToken,
				pid = System.Diagnostics.Process.GetCurrentProcess().Id,
				env_file = config.EnvFile,
			}, Formatting.Indented), new UTF8Encoding(false));
			events.Log("info", "bridge", $"Agent tool bridge listening on {BaseUrl} (bridge.json written)");
		}

		void ListenLoop() {
			while (running) {
				HttpListenerContext ctx;
				try { ctx = listener.GetContext(); }
				catch (HttpListenerException) { break; }
				catch (ObjectDisposedException) { break; }
				catch (Exception ex) {
					events.Log("error", "bridge", "Listener error: " + ex.Message);
					continue;
				}
				ThreadPool.QueueUserWorkItem(_ => _ = HandleAsync(ctx));
			}
		}

		async Task HandleAsync(HttpListenerContext ctx) {
			try {
				var req = ctx.Request;
				var res = ctx.Response;
				string supplied = req.Headers["X-Agent-Token"] ?? req.QueryString["token"] ?? "";
				if (!string.Equals(supplied, config.BridgeToken, StringComparison.Ordinal)) {
					Write(res, 401, JObject.Parse("{\"error\":\"unauthorized\"}"));
					return;
				}
				string path = req.Url?.AbsolutePath ?? "/";
				if (req.HttpMethod == "GET" && path == "/health") {
					Write(res, 200, JObject.FromObject(await bridge.DispatchAsync("get_status", null)));
					return;
				}
				if (req.HttpMethod == "GET" && path == "/tools") {
					Write(res, 200, JObject.FromObject(new { tools = AgentToolSchemas.GetAll() }));
					return;
				}
				if (req.HttpMethod == "GET" && path == "/events") {
					Write(res, 200, JObject.FromObject(new { events = events.Snapshot(300) }));
					return;
				}
				if (req.HttpMethod != "POST" || path != "/rpc") {
					Write(res, 404, JObject.Parse("{\"error\":\"not_found\"}"));
					return;
				}
				string body;
				using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
					body = reader.ReadToEnd();
				var rpc = JObject.Parse(body);
				string method = rpc["method"]?.Value<string>() ?? "";
				JToken? id = rpc["id"];
				JObject? args = rpc["params"] as JObject;
				object result = await bridge.DispatchAsync(method, args);
				var reply = new JObject {
					["jsonrpc"] = "2.0",
					["id"] = id ?? JValue.CreateNull(),
					["result"] = JToken.FromObject(result),
				};
				Write(res, 200, reply);
			}
			catch (Exception ex) {
				events.Log("error", "bridge", "Request error: " + ex.Message);
				try {
					Write(ctx.Response, 500, new JObject { ["error"] = ex.Message });
				}
				catch { }
			}
		}

		static void Write(HttpListenerResponse res, int status, JObject payload) {
			var bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
			res.StatusCode = status;
			res.ContentType = "application/json; charset=utf-8";
			res.ContentLength64 = bytes.Length;
			res.Headers.Add("Access-Control-Allow-Origin", "*");
			res.OutputStream.Write(bytes, 0, bytes.Length);
			res.OutputStream.Close();
		}

		public void Dispose() {
			running = false;
			try { listener.Stop(); } catch { }
			try { listener.Close(); } catch { }
		}
	}
}
