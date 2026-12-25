using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace dnSpy.AsmEditor.Agent {
	sealed class AgentBackupInfo {
		public string Id { get; set; } = "";
		public string Timestamp { get; set; } = "";
		public string OriginalPath { get; set; } = "";
		public string BackupFile { get; set; } = "";
		public string Assembly { get; set; } = "";
		public string Type { get; set; } = "";
		public string Method { get; set; } = "";
		public string Token { get; set; } = "";
		public string Strategy { get; set; } = "";
		public string Reason { get; set; } = "";
		public string Sha256 { get; set; } = "";
		public long Size { get; set; }
		[JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
		public string[]? OriginalIl { get; set; }
	}

	/// <summary>
	/// Timestamped full-file backups created before every agent modification (C# or IL).
	/// Allows safe rollback when Roslyn compilation succeeds but produced IL is wrong,
	/// or when an IL patch breaks stack balance.
	/// </summary>
	sealed class AgentBackupManager {
		readonly AgentConfig config;
		readonly AgentEventBus events;

		public AgentBackupManager(AgentConfig config, AgentEventBus events) {
			this.config = config;
			this.events = events;
			Directory.CreateDirectory(config.BackupsDir);
		}

		static string SafeName(string s) {
			var chars = (s ?? "").ToCharArray();
			for (int i = 0; i < chars.Length; i++) {
				char c = chars[i];
				if (!char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
					chars[i] = '_';
			}
			var res = new string(chars).Trim('_', '.');
			return res.Length > 60 ? res.Substring(0, 60) : res;
		}

		public AgentBackupInfo Create(string originalPath, string assembly, string type, string method, string token, string strategy, string reason, string[]? originalIl = null) {
			if (!File.Exists(originalPath))
				throw new FileNotFoundException("Cannot back up missing assembly", originalPath);
			var now = DateTime.Now;
			var id = now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
			var name = $"{id}__{SafeName(assembly)}__{SafeName(type)}__{SafeName(method)}__{strategy}";
			var bakFile = Path.Combine(config.BackupsDir, name + ".bak");
			var metaFile = Path.Combine(config.BackupsDir, name + ".json");

			byte[] bytes = File.ReadAllBytes(originalPath);
			File.WriteAllBytes(bakFile, bytes);
			string sha;
			using (var sha256 = SHA256.Create())
				sha = BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();

			var info = new AgentBackupInfo {
				Id = id,
				Timestamp = now.ToString("o"),
				OriginalPath = Path.GetFullPath(originalPath),
				BackupFile = bakFile,
				Assembly = assembly,
				Type = type,
				Method = method,
				Token = token,
				Strategy = strategy,
				Reason = reason ?? "",
				Sha256 = sha,
				Size = bytes.Length,
				OriginalIl = originalIl,
			};
			File.WriteAllText(metaFile, JsonConvert.SerializeObject(info, Formatting.Indented), new UTF8Encoding(false));
			events.Log("info", "backup", $"Created backup {id} ({bytes.Length} bytes, sha256={sha.Substring(0, 12)}...) for {assembly}::{type}.{method} [{strategy}]");
			return info;
		}

		List<(AgentBackupInfo info, string metaFile)> Entries() {
			var list = new List<(AgentBackupInfo, string)>();
			if (!Directory.Exists(config.BackupsDir))
				return list;
			foreach (var meta in Directory.GetFiles(config.BackupsDir, "*.json").OrderByDescending(x => x)) {
				try {
					var info = JsonConvert.DeserializeObject<AgentBackupInfo>(File.ReadAllText(meta, Encoding.UTF8));
					if (info is not null)
						list.Add((info, meta));
				}
				catch { }
			}
			return list;
		}

		public AgentBackupInfo[] List(int limit = 100) =>
			Entries().Take(limit).Select(x => x.info).ToArray();

		public AgentBackupInfo? Get(string id) {
			foreach (var (info, _) in Entries()) {
				if (info.Id == id || info.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
					return info;
			}
			return null;
		}

		public AgentBackupInfo Restore(string id) {
			var found = Entries().FirstOrDefault(x => x.info.Id == id || x.info.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase));
			if (found.info is null)
				throw new InvalidOperationException("Backup not found: " + id);
			var info = found.info;
			if (!File.Exists(info.BackupFile))
				throw new FileNotFoundException("Backup file missing", info.BackupFile);
			var target = info.OriginalPath;
			var dir = Path.GetDirectoryName(target);
			if (!string.IsNullOrEmpty(dir))
				Directory.CreateDirectory(dir);
			// Safety backup of current state before restoring
			if (File.Exists(target)) {
				var curSha = Sha256(File.ReadAllBytes(target));
				if (curSha != info.Sha256) {
					var preRestore = Create(target, info.Assembly, info.Type, info.Method, info.Token, "pre-restore", "Before restoring " + info.Id);
					events.Log("info", "backup", $"Pre-restore snapshot {preRestore.Id}");
				}
			}
			File.Copy(info.BackupFile, target, true);
			events.Log("warn", "backup", $"Restored {info.Id} -> {target}");
			return info;
		}

		static string Sha256(byte[] bytes) {
			using (var sha = SHA256.Create())
				return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
		}
	}
}
