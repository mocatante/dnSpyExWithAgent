using System;
using System.Collections.Generic;

namespace dnSpy.AsmEditor.Agent {
	sealed class AgentLogEntry {
		public string Time { get; set; } = "";
		public string Level { get; set; } = "info";
		public string Source { get; set; } = "";
		public string Message { get; set; } = "";
	}

	/// <summary>
	/// Thread-safe event bus between the agent bridge, embedded Python process, and WPF tool window.
	/// </summary>
	sealed class AgentEventBus {
		readonly object gate = new object();
		readonly List<AgentLogEntry> history = new List<AgentLogEntry>();
		public event Action<AgentLogEntry>? Logged;

		public void Log(string level, string source, string message) {
			var entry = new AgentLogEntry {
				Time = DateTime.Now.ToString("HH:mm:ss.fff"),
				Level = level,
				Source = source,
				Message = message ?? "",
			};
			lock (gate) {
				history.Add(entry);
				if (history.Count > 2000)
					history.RemoveRange(0, history.Count - 2000);
			}
			Logged?.Invoke(entry);
		}

		public AgentLogEntry[] Snapshot(int max = 500) {
			lock (gate) {
				int start = Math.Max(0, history.Count - max);
				return history.GetRange(start, history.Count - start).ToArray();
			}
		}
	}
}
