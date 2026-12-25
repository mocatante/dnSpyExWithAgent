/*
    dnSpyExWithAgent - Agent integrated into dnSpyEx
    Copyright (C) 2026 dnSpyExWithAgent contributors
    Licensed under GPLv3 (same as dnSpy).
*/
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace dnSpy.AsmEditor.Agent {
	/// <summary>
	/// Agent configuration stored in &lt;dnSpy install dir&gt;\agent\.env
	/// Keeps plain KEY=VALUE format so both C# and the embedded Python agent can share it.
	/// </summary>
	sealed class AgentConfig {
		public string AgentDir { get; }
		public string EnvFile => Path.Combine(AgentDir, ".env");
		public string BridgeFile => Path.Combine(AgentDir, "bridge.json");
		public string BackupsDir => Path.Combine(AgentDir, "backups");
		public string PythonExe => Path.Combine(AgentDir, "runtime", "python.exe");
		public string AgentScript => Path.Combine(AgentDir, "agent.py");

		public string DeepSeekApiKey { get; set; } = "";
		public string DeepSeekBaseUrl { get; set; } = "https://api.deepseek.com/v1";
		public string DeepSeekModel { get; set; } = "deepseek-chat";
		public int MaxToolTurns { get; set; } = 20;
		public bool RequireApproval { get; set; } = true;
		public bool AutoStartAgent { get; set; } = false;
		public bool AutoSaveAfterEdit { get; set; } = true;
		public bool AutoFallbackToIl { get; set; } = false;
		public int BridgePort { get; set; } = 0; // 0 = random free port
		public string BridgeToken { get; set; } = "";

		public AgentConfig() {
			// Base directory: dnSpy.exe's directory, fall back to assembly location
			string baseDir;
			try {
				baseDir = AppDomain.CurrentDomain.BaseDirectory;
			}
			catch {
				baseDir = Directory.GetCurrentDirectory();
			}
			AgentDir = Path.Combine(baseDir, "agent");
			Directory.CreateDirectory(AgentDir);
			Directory.CreateDirectory(BackupsDir);
			Load();
			if (string.IsNullOrEmpty(BridgeToken))
				BridgeToken = Guid.NewGuid().ToString("N");
		}

		public void Load() {
			var dict = ReadEnvFile(EnvFile);
			DeepSeekApiKey = Get(dict, "DEEPSEEK_API_KEY", "");
			DeepSeekBaseUrl = Get(dict, "DEEPSEEK_BASE_URL", "https://api.deepseek.com/v1");
			DeepSeekModel = Get(dict, "DEEPSEEK_MODEL", "deepseek-chat");
			MaxToolTurns = GetInt(dict, "AGENT_MAX_TOOL_TURNS", 20);
			RequireApproval = GetBool(dict, "AGENT_REQUIRE_APPROVAL", true);
			AutoStartAgent = GetBool(dict, "AGENT_AUTO_START", false);
			AutoSaveAfterEdit = GetBool(dict, "AGENT_AUTO_SAVE", true);
			AutoFallbackToIl = GetBool(dict, "AGENT_AUTO_FALLBACK_IL", false);
			BridgePort = GetInt(dict, "AGENT_BRIDGE_PORT", 0);
			BridgeToken = Get(dict, "AGENT_BRIDGE_TOKEN", "");
		}

		public void Save() {
			var lines = new List<string> {
				"# dnSpyExWithAgent configuration",
				"# Fill in your DeepSeek API key below; do not commit this file.",
				"DEEPSEEK_API_KEY=" + DeepSeekApiKey,
				"DEEPSEEK_BASE_URL=" + DeepSeekBaseUrl,
				"DEEPSEEK_MODEL=" + DeepSeekModel,
				"AGENT_MAX_TOOL_TURNS=" + MaxToolTurns,
				"AGENT_REQUIRE_APPROVAL=" + BoolStr(RequireApproval),
				"AGENT_AUTO_START=" + BoolStr(AutoStartAgent),
				"AGENT_AUTO_SAVE=" + BoolStr(AutoSaveAfterEdit),
				"AGENT_AUTO_FALLBACK_IL=" + BoolStr(AutoFallbackToIl),
				"AGENT_BRIDGE_PORT=" + BridgePort,
				"AGENT_BRIDGE_TOKEN=" + BridgeToken,
			};
			File.WriteAllLines(EnvFile, lines, new UTF8Encoding(false));
		}

		static string BoolStr(bool b) => b ? "true" : "false";

		static Dictionary<string, string> ReadEnvFile(string path) {
			var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (!File.Exists(path))
				return dict;
			foreach (var raw in File.ReadAllLines(path, Encoding.UTF8)) {
				var line = raw.Trim();
				if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
					continue;
				int idx = line.IndexOf('=');
				if (idx <= 0)
					continue;
				var key = line.Substring(0, idx).Trim();
				var val = line.Substring(idx + 1).Trim();
				if (val.Length >= 2 && ((val[0] == '"' && val[val.Length - 1] == '"') || (val[0] == '\'' && val[val.Length - 1] == '\'')))
					val = val.Substring(1, val.Length - 2);
				dict[key] = val;
			}
			return dict;
		}

		static string Get(Dictionary<string, string> dict, string key, string def) =>
			dict.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v) ? v : def;

		static int GetInt(Dictionary<string, string> dict, string key, int def) =>
			int.TryParse(Get(dict, key, def.ToString()), out var v) ? v : def;

		static bool GetBool(Dictionary<string, string> dict, string key, bool def) {
			var s = Get(dict, key, BoolStr(def)).ToLowerInvariant();
			return s == "1" || s == "true" || s == "yes" || s == "on";
		}
	}
}
