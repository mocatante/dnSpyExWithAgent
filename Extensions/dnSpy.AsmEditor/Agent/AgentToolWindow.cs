using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using dnSpy.AsmEditor.Commands;
using dnSpy.AsmEditor.Compiler;
using dnSpy.AsmEditor.SaveModule;
using dnSpy.AsmEditor.UndoRedo;
using dnSpy.Contracts.Controls;
using dnSpy.Contracts.Extension;
using dnSpy.Contracts.Images;
using dnSpy.Contracts.Menus;
using dnSpy.Contracts.MVVM;
using dnSpy.Contracts.ToolWindows;
using dnSpy.Contracts.ToolWindows.App;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace dnSpy.AsmEditor.Agent {
	[ExportAutoLoaded, Export(typeof(AgentLoader))]
	sealed class AgentLoader : IAutoLoaded {
		public static readonly RoutedCommand OpenAgentWindow = new RoutedCommand("OpenAgentWindow", typeof(AgentLoader));
		internal static AgentLoader? Instance { get; private set; }

		public AgentConfig Config { get; }
		public AgentEventBus Events { get; }
		public AgentBackupManager Backups { get; }
		public AgentDnSpyBridge Bridge { get; }
		public AgentHttpServer Server { get; }
		public AgentToolWindowContent? WindowContent { get; internal set; }

		[ImportingConstructor]
		AgentLoader(IAppService appService, EditCodeVMCreator editCodeVMCreator,
			Lazy<IUndoCommandService> undoCommandService,
			Lazy<IAddUpdatedNodesHelperProvider> addUpdatedNodesHelperProvider,
			Lazy<IMmapDisabler> mmapDisabler,
			IWpfCommandService wpfCommandService,
			IDsToolWindowService toolWindowService) {
			Instance = this;
			Config = new AgentConfig();
			Events = new AgentEventBus();
			Backups = new AgentBackupManager(Config, Events);
			Bridge = new AgentDnSpyBridge(Config, Events, Backups, appService, editCodeVMCreator,
				undoCommandService, addUpdatedNodesHelperProvider, mmapDisabler);
			Bridge.ApprovalCallback = ShowApprovalDialog;
			Server = new AgentHttpServer(Config, Events, Bridge);
			Server.Start();
			Events.Log("info", "agent", "dnSpyExWithAgent initialized. Fill in DEEPSEEK_API_KEY in agent\\.env and open View > Agent.");

			var cmds = wpfCommandService.GetCommands(ControlConstants.GUID_MAINWINDOW);
			cmds.Add(OpenAgentWindow, new RelayCommand(a => toolWindowService.Show(AgentToolWindowContent.THE_GUID)));
			cmds.Add(OpenAgentWindow, ModifierKeys.Control | ModifierKeys.Alt, Key.A);
		}

		static bool ShowApprovalDialog(ApprovalRequest req) {
			var win = new AgentApprovalDialog(req);
			win.Owner = Application.Current?.MainWindow;
			return win.ShowDialog() == true;
		}
	}

	[ExportMenuItem(OwnerGuid = MenuConstants.APP_MENU_VIEW_GUID, Header = "Agent (DeepSeek / OpenAI Tools)",
		InputGestureText = "Ctrl+Alt+A", Icon = DsImagesAttribute.CSInteractiveWindow,
		Group = MenuConstants.GROUP_APP_MENU_VIEW_WINDOWS, Order = 50)]
	sealed class ViewAgentToolWindowCommand : MenuItemCommand {
		ViewAgentToolWindowCommand() : base(AgentLoader.OpenAgentWindow) { }
	}

	[Export(typeof(IToolWindowContentProvider))]
	sealed class AgentToolWindowContentProvider : IToolWindowContentProvider {
		// AgentLoader is an AppLoaded auto-loaded part, so it may not exist yet when
		// dnSpy restores tool-window state during MainWindowControl.Initialize.
		// Importing it lazily makes MEF instantiate it on demand (same shared part as
		// the IAutoLoaded export) instead of dereferencing a null static Instance.
		[Import]
		Lazy<AgentLoader> agentLoader = null!;

		public AgentToolWindowContent? WindowContent {
			get {
				try {
					var loader = agentLoader.Value;
					return loader.WindowContent ??= new AgentToolWindowContent(loader);
				}
				catch {
					return null;
				}
			}
		}

		public IEnumerable<ToolWindowContentInfo> ContentInfos {
			get { yield return new ToolWindowContentInfo(AgentToolWindowContent.THE_GUID, AgentToolWindowContent.DEFAULT_LOCATION, 1, false); }
		}

		public ToolWindowContent? GetOrCreate(Guid guid) => guid == AgentToolWindowContent.THE_GUID ? WindowContent : null;
	}

	sealed class AgentToolWindowContent : ToolWindowContent {
		public static readonly Guid THE_GUID = new Guid("7B5C8A1E-4E92-4F3C-9E44-2A69B0D5C1F7");
		public const AppToolWindowLocation DEFAULT_LOCATION = AppToolWindowLocation.DefaultHorizontal;

		public override Guid Guid => THE_GUID;
		public override string Title => "Agent (dnSpyExWithAgent)";
		public override object? UIObject => control;
		public override IInputElement? FocusedElement => control.InputBox;
		public override FrameworkElement? ZoomElement => control;

		readonly AgentControl control;

		public AgentToolWindowContent(AgentLoader loader) {
			control = new AgentControl(loader);
		}
	}

	/// <summary>
	/// Built-in chat / tool-trace panel with settings, approval, backups and embedded Python runner.
	/// </summary>
	sealed class AgentControl : UserControl {
		readonly AgentLoader loader;
		readonly RichTextBox logBox;
		readonly TextBox inputBox;
		readonly Button startButton;
		readonly TextBlock statusText;
		Process? pythonProcess;
		bool appending;

		public TextBox InputBox => inputBox;

		public AgentControl(AgentLoader loader) {
			this.loader = loader;
			var root = new DockPanel { Margin = new Thickness(6) };

			// Top control bar
			var bar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
			startButton = new Button { Content = "启动 Agent", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0) };
			startButton.Click += (s, e) => ToggleAgent();
			var settingsBtn = new Button { Content = "设置 (.env)", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0) };
			settingsBtn.Click += (s, e) => {
				var dlg = new AgentSettingsDialog(loader.Config);
				dlg.Owner = Window.GetWindow(this);
				if (dlg.ShowDialog() == true)
					UpdateStatus();
			};
			var backupsBtn = new Button { Content = "备份 / 回退", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0) };
			backupsBtn.Click += (s, e) => {
				var dlg = new AgentBackupsDialog(loader.Backups, loader.Config.BackupsDir);
				dlg.Owner = Window.GetWindow(this);
				dlg.ShowDialog();
			};
			var clearBtn = new Button { Content = "清空日志", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(0, 0, 6, 0) };
			clearBtn.Click += (s, e) => logBox?.Document?.Blocks.Clear();
			var envBtn = new Button { Content = "打开 agent 目录", Padding = new Thickness(8, 3, 8, 3) };
			envBtn.Click += (s, e) => {
				try { Process.Start(new ProcessStartInfo("explorer.exe", loader.Config.AgentDir) { UseShellExecute = true }); }
				catch (Exception ex) { loader.Events.Log("error", "ui", ex.Message); }
			};
			statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Gray, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
			bar.Children.Add(startButton);
			bar.Children.Add(settingsBtn);
			bar.Children.Add(backupsBtn);
			bar.Children.Add(clearBtn);
			bar.Children.Add(envBtn);
			bar.Children.Add(statusText);
			DockPanel.SetDock(bar, Dock.Top);
			root.Children.Add(bar);

			// Input row
			var inputBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0), MinHeight = 54 };
			inputBox = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13 };
			inputBox.KeyDown += (s, e) => {
				if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) {
					e.Handled = true;
					SendPrompt();
				}
			};
			var sendBtn = new Button { Content = "发送", Width = 72, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Stretch };
			sendBtn.Click += (s, e) => SendPrompt();
			DockPanel.SetDock(sendBtn, Dock.Right);
			inputBar.Children.Add(sendBtn);
			inputBar.Children.Add(inputBox);
			DockPanel.SetDock(inputBar, Dock.Bottom);
			root.Children.Add(inputBar);

			logBox = new RichTextBox {
				IsReadOnly = true,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
				FontFamily = new FontFamily("Consolas, Microsoft YaHei"),
				FontSize = 12,
				Document = new FlowDocument(),
				BorderThickness = new Thickness(1),
				BorderBrush = Brushes.LightGray,
			};
			root.Children.Add(logBox);
			Content = root;

			loader.Events.Logged += OnLogged;
			foreach (var entry in loader.Events.Snapshot(200))
				Append(entry.Level, entry.Source, entry.Message);
			UpdateStatus();
			Unloaded += (s, e) => { };
		}

		void UpdateStatus() {
			string key = string.IsNullOrEmpty(loader.Config.DeepSeekApiKey) ? "[未填写 DEEPSEEK_API_KEY]" : "[API Key 已配置]";
			startButton.Content = pythonProcess is null ? "启动 Agent" : "停止 Agent";
			statusText.Text = $"Bridge {loader.Server.BaseUrl} | {key} | 模型 {loader.Config.DeepSeekModel} | 审批 {(loader.Config.RequireApproval ? "开" : "关")}";
		}

		// .NET Framework 4.8's Process.StandardInput uses the system ANSI code page (GBK on
		// Chinese Windows) while the embedded Python reads stdin as UTF-8. Write explicit
		// UTF-8 bytes to the underlying stream so non-ASCII prompts stay intact.
		static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

		void WriteStdinLine(Process proc, string json) {
			var bytes = Utf8NoBom.GetBytes(json + "\n");
			var stream = proc.StandardInput.BaseStream;
			stream.Write(bytes, 0, bytes.Length);
			stream.Flush();
		}

		void OnLogged(AgentLogEntry entry) {
			Application.Current?.Dispatcher.BeginInvoke(new Action(() => Append(entry.Level, entry.Source, entry.Message)));
		}

		void Append(string level, string source, string message) {
			if (appending) return;
			appending = true;
			try {
				Brush color = level switch {
					"error" => Brushes.IndianRed,
					"warn" => Brushes.DarkOrange,
					"tool" => Brushes.SteelBlue,
					"assistant" => Brushes.DarkGreen,
					"user" => Brushes.DarkBlue,
					_ => Brushes.DimGray,
				};
				var p = new Paragraph { Margin = new Thickness(0, 1, 0, 1) };
				p.Inlines.Add(new Run($"[{entryTime(level, source)}] ") { Foreground = Brushes.Gray });
				p.Inlines.Add(new Run(message) { Foreground = color });
				logBox.Document.Blocks.Add(p);
				while (logBox.Document.Blocks.Count > 600)
					logBox.Document.Blocks.Remove(logBox.Document.Blocks.FirstBlock!);
				logBox.ScrollToEnd();
			}
			finally { appending = false; }
		}

		string entryTime(string level, string source) => DateTime.Now.ToString("HH:mm:ss") + " " + source.ToUpperInvariant();

		void SendPrompt() {
			string prompt = inputBox.Text.Trim();
			if (prompt.Length == 0) return;
			inputBox.Clear();
			Append("user", "you", prompt);
			if (pythonProcess is null || pythonProcess.HasExited) {
				Append("warn", "ui", "嵌入式 Agent 未运行，点击「启动 Agent」后重试；或填写 .env 后使用外部 Agent 连接 Bridge 端口。");
				return;
			}
			try {
				var line = JsonConvert.SerializeObject(new { type = "user", prompt });
				WriteStdinLine(pythonProcess, line);
			}
			catch (Exception ex) {
				Append("error", "ui", "发送失败: " + ex.Message);
			}
		}

		void ToggleAgent() {
			if (pythonProcess is not null && !pythonProcess.HasExited) {
				try { WriteStdinLine(pythonProcess, JsonConvert.SerializeObject(new { type = "quit" })); } catch { }
				try { pythonProcess.Kill(); } catch { }
				pythonProcess = null;
				Append("info", "ui", "Agent stopped.");
				UpdateStatus();
				return;
			}
			if (!File.Exists(loader.Config.PythonExe)) {
				Append("error", "ui", $"找不到内嵌 Python: {loader.Config.PythonExe}。请先运行部署脚本复制运行时。");
				return;
			}
			if (!File.Exists(loader.Config.AgentScript)) {
				Append("error", "ui", $"找不到 {loader.Config.AgentScript}");
				return;
			}
			if (string.IsNullOrWhiteSpace(loader.Config.DeepSeekApiKey)) {
				Append("warn", "ui", "尚未填写 DEEPSEEK_API_KEY，请先点击「设置 (.env)」填写。");
			}
			try {
				var psi = new ProcessStartInfo(loader.Config.PythonExe, $"\"{loader.Config.AgentScript}\" --stdio") {
					WorkingDirectory = loader.Config.AgentDir,
					UseShellExecute = false,
					RedirectStandardInput = true,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true,
					StandardOutputEncoding = Encoding.UTF8,
					StandardErrorEncoding = Encoding.UTF8,
				};
				psi.Environment["PYTHONIOENCODING"] = "utf-8";
				psi.Environment["PYTHONUTF8"] = "1";
				var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start embedded Python");
				proc.EnableRaisingEvents = true;
				pythonProcess = proc;
				_ = Task.Run(() => ReadLines(proc.StandardOutput, "agent"));
				_ = Task.Run(() => ReadLines(proc.StandardError, "stderr"));
				proc.Exited += (s, e) => Application.Current?.Dispatcher.BeginInvoke(new Action(() => {
					if (pythonProcess == proc) pythonProcess = null;
					UpdateStatus();
				}));
				Append("info", "ui", $"Embedded Python Agent started (PID {proc.Id}). Ask anything below.");
				UpdateStatus();
			}
			catch (Exception ex) {
				Append("error", "ui", "启动 Agent 失败: " + ex.Message);
			}
		}

		void ReadLines(StreamReader reader, string src) {
			while (!reader.EndOfStream) {
				string? line;
				try { line = reader.ReadLine(); } catch { break; }
				if (line is null) break;
				Application.Current?.Dispatcher.BeginInvoke(new Action(() => HandleAgentLine(line, src)));
			}
		}

		void HandleAgentLine(string line, string src) {
			if (src == "stderr") {
				Append("warn", "stderr", line);
				return;
			}
			try {
				var obj = JObject.Parse(line);
				string type = obj["type"]?.Value<string>() ?? "raw";
				switch (type) {
				case "assistant":
					Append("assistant", "llm", obj["content"]?.Value<string>() ?? "");
					break;
				case "reasoning":
					Append("info", "reasoning", obj["content"]?.Value<string>() ?? "");
					break;
				case "tool_call":
					Append("tool", "call", $"{obj["name"]} {obj["arguments"]}");
					break;
				case "tool_result":
					string resStr = obj["result"]?.ToString(Formatting.None) ?? "";
					// The agent itself receives up to 24000 chars; keep the visible log
					// long enough to actually judge what the LLM saw (decompiled code
					// used to be cut off mid-method at 1500 chars).
					if (resStr.Length > 6000) resStr = resStr.Substring(0, 6000) + $" ...(truncated, total {resStr.Length} chars; agent received full result)";
					Append(obj["ok"]?.Value<bool>() == false ? "error" : "info", "result", resStr);
					break;
				case "error":
					Append("error", "agent", obj["message"]?.Value<string>() ?? line);
					break;
				case "status":
					Append("info", "agent", obj["message"]?.Value<string>() ?? line);
					break;
				default:
					Append("info", src, line);
					break;
				}
			}
			catch {
				Append("assistant", "llm", line);
			}
		}
	}

	static class AgentDialogStyle {
		public static void Apply(Window win) {
			try {
				if (Application.Current?.TryFindResource("DialogWindowStyle") is Style style) {
					win.Style = style;
					return;
				}
			}
			catch { }
			win.Background = SystemColors.WindowBrush;
			win.Foreground = SystemColors.WindowTextBrush;
		}
	}

	/// <summary>Settings dialog editing agent\.env</summary>
	sealed class AgentSettingsDialog : WindowBase {
		readonly AgentConfig cfg;
		readonly PasswordBox apiKeyBox;
		readonly TextBox baseUrlBox, modelBox, maxTurnsBox, portBox;
		readonly CheckBox approvalBox, autoSaveBox, autoStartBox, fallbackIlBox;

		public AgentSettingsDialog(AgentConfig cfg) {
			this.cfg = cfg;
			Title = "dnSpyExWithAgent 设置";
			Width = 520;
			SizeToContent = SizeToContent.Height;
			WindowStartupLocation = WindowStartupLocation.CenterOwner;
			AgentDialogStyle.Apply(this);
			var panel = new StackPanel { Margin = new Thickness(14) };

			panel.Children.Add(new TextBlock { Text = "DeepSeek API 配置 (.env)", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
			panel.Children.Add(new TextBlock { Text = "DEEPSEEK_API_KEY" });
			apiKeyBox = new PasswordBox { Password = cfg.DeepSeekApiKey, Margin = new Thickness(0, 2, 0, 8) };
			panel.Children.Add(apiKeyBox);
			panel.Children.Add(new TextBlock { Text = "DEEPSEEK_BASE_URL (OpenAI 兼容端点)" });
			baseUrlBox = new TextBox { Text = cfg.DeepSeekBaseUrl, Margin = new Thickness(0, 2, 0, 8) };
			panel.Children.Add(baseUrlBox);
			panel.Children.Add(new TextBlock { Text = "DEEPSEEK_MODEL (deepseek-chat / deepseek-reasoner)" });
			modelBox = new TextBox { Text = cfg.DeepSeekModel, Margin = new Thickness(0, 2, 0, 8) };
			panel.Children.Add(modelBox);
			panel.Children.Add(new TextBlock { Text = "AGENT_MAX_TOOL_TURNS" });
			maxTurnsBox = new TextBox { Text = cfg.MaxToolTurns.ToString(), Margin = new Thickness(0, 2, 0, 8) };
			panel.Children.Add(maxTurnsBox);
			panel.Children.Add(new TextBlock { Text = "AGENT_BRIDGE_PORT (0 = 自动)" });
			portBox = new TextBox { Text = cfg.BridgePort.ToString(), Margin = new Thickness(0, 2, 0, 8) };
			panel.Children.Add(portBox);

			approvalBox = new CheckBox { Content = "修改前弹出审批对话框（强烈建议开启，尤其 IL 补丁）", IsChecked = cfg.RequireApproval, Margin = new Thickness(0, 2, 0, 4) };
			autoSaveBox = new CheckBox { Content = "编译成功后自动保存回原文件", IsChecked = cfg.AutoSaveAfterEdit, Margin = new Thickness(0, 2, 0, 4) };
			autoStartBox = new CheckBox { Content = "dnSpy 启动时自动运行内嵌 Agent", IsChecked = cfg.AutoStartAgent, Margin = new Thickness(0, 2, 0, 4) };
			fallbackIlBox = new CheckBox { Content = "C# 编译失败时提示自动进入 IL 回退流程", IsChecked = cfg.AutoFallbackToIl, Margin = new Thickness(0, 2, 0, 10) };
			panel.Children.Add(approvalBox);
			panel.Children.Add(autoSaveBox);
			panel.Children.Add(autoStartBox);
			panel.Children.Add(fallbackIlBox);

			var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
			var ok = new Button { Content = "保存", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 8, 0) };
			ok.Click += (s, e) => { Apply(); DialogResult = true; Close(); };
			var cancel = new Button { Content = "取消", IsCancel = true, Width = 80 };
			buttons.Children.Add(ok);
			buttons.Children.Add(cancel);
			panel.Children.Add(buttons);
			Content = panel;
		}

		void Apply() {
			cfg.DeepSeekApiKey = apiKeyBox.Password.Trim();
			cfg.DeepSeekBaseUrl = baseUrlBox.Text.Trim();
			cfg.DeepSeekModel = modelBox.Text.Trim();
			if (int.TryParse(maxTurnsBox.Text, out int mt)) cfg.MaxToolTurns = mt;
			if (int.TryParse(portBox.Text, out int p)) cfg.BridgePort = p;
			cfg.RequireApproval = approvalBox.IsChecked == true;
			cfg.AutoSaveAfterEdit = autoSaveBox.IsChecked == true;
			cfg.AutoStartAgent = autoStartBox.IsChecked == true;
			cfg.AutoFallbackToIl = fallbackIlBox.IsChecked == true;
			cfg.Save();
		}
	}

	/// <summary>Approval dialog shown before any agent modification, displaying backup id and diff preview.</summary>
	sealed class AgentApprovalDialog : WindowBase {
		public AgentApprovalDialog(ApprovalRequest req) {
			Title = "Agent 修改审批";
			Width = 780;
			Height = 560;
			WindowStartupLocation = WindowStartupLocation.CenterOwner;
			AgentDialogStyle.Apply(this);
			var grid = new Grid { Margin = new Thickness(12) };
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

			var head = new TextBlock {
				Text = $"工具: {req.Tool}\n目标: {req.Target}\n策略: {req.Strategy}\n时间戳备份: {req.BackupId}",
				FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
			};
			Grid.SetRow(head, 0); grid.Children.Add(head);

			var warn = new TextBlock {
				Text = req.Strategy.StartsWith("il") || req.Strategy == "restore"
					? "⚠ 字节码/回退操作风险较高：已自动创建带时间戳的完整文件备份，审批前请仔细核对。"
					: "编译前已自动创建带时间戳的完整文件备份，可随时回退。",
				Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
			};
			Grid.SetRow(warn, 1); grid.Children.Add(warn);

			var label = new TextBlock { Text = "代码 / IL 预览:", Margin = new Thickness(0, 0, 0, 4) };
			Grid.SetRow(label, 2); grid.Children.Add(label);

			var preview = new TextBox {
				Text = req.Preview, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 11,
				VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
				TextWrapping = TextWrapping.NoWrap, Margin = new Thickness(0, 0, 0, 10),
			};
			Grid.SetRow(preview, 3); grid.Children.Add(preview);

			var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
			var ok = new Button { Content = "批准执行", Width = 100, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
			ok.Click += (s, e) => { DialogResult = true; Close(); };
			var no = new Button { Content = "拒绝", Width = 90, IsCancel = true };
			buttons.Children.Add(ok);
			buttons.Children.Add(no);
			Grid.SetRow(buttons, 4); grid.Children.Add(buttons);
			Content = grid;
		}
	}

	/// <summary>Timestamped backup browser & rollback dialog.</summary>
	sealed class AgentBackupsDialog : WindowBase {
		readonly AgentBackupManager backups;
		readonly string backupsDir;
		readonly ListBox list;
		readonly TextBlock detail;

		public AgentBackupsDialog(AgentBackupManager backups, string backupsDir) {
			this.backups = backups;
			this.backupsDir = backupsDir;
			Title = "带时间戳备份与回退";
			Width = 820;
			Height = 520;
			WindowStartupLocation = WindowStartupLocation.CenterOwner;
			AgentDialogStyle.Apply(this);
			var root = new DockPanel { Margin = new Thickness(10) };
			list = new ListBox { Margin = new Thickness(0, 0, 0, 8) };
			list.SelectionChanged += (s, e) => UpdateDetail();
			DockPanel.SetDock(list, Dock.Top);
			list.Height = 260;
			root.Children.Add(list);
			detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
			DockPanel.SetDock(detail, Dock.Top);
			root.Children.Add(detail);
			var bar = new WrapPanel { Orientation = Orientation.Horizontal };
			var restoreBtn = new Button { Content = "回退选中备份", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
			restoreBtn.Click += (s, e) => Restore();
			var folderBtn = new Button { Content = "打开备份目录", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
			folderBtn.Click += (s, e) => { try { Process.Start(new ProcessStartInfo("explorer.exe", backupsDir) { UseShellExecute = true }); } catch { } };
			var closeBtn = new Button { Content = "关闭", IsCancel = true, Padding = new Thickness(10, 4, 10, 4) };
			bar.Children.Add(restoreBtn);
			bar.Children.Add(folderBtn);
			bar.Children.Add(closeBtn);
			DockPanel.SetDock(bar, Dock.Bottom);
			root.Children.Add(bar);
			Content = root;
			Refresh();
		}

		void Refresh() {
			list.Items.Clear();
			foreach (var b in backups.List(200))
				list.Items.Add(b);
			if (list.Items.Count > 0) list.SelectedIndex = 0;
			else detail.Text = "尚无备份。每次 Agent 修改前都会自动创建带时间戳的备份。";
		}

		void UpdateDetail() {
			if (list.SelectedItem is not AgentBackupInfo b) return;
			detail.Text = $"ID: {b.Id}\n时间: {b.Timestamp}\n程序集: {b.Assembly}\n类型: {b.Type}\n成员: {b.Method} ({b.Token})\n策略: {b.Strategy}\n原因: {b.Reason}\nSHA256: {b.Sha256}\n原路径: {b.OriginalPath}\n备份文件: {b.BackupFile}\n大小: {b.Size} bytes\nIL 快照行数: {b.OriginalIl?.Length ?? 0}";
		}

		void Restore() {
			if (list.SelectedItem is not AgentBackupInfo b) return;
			var res = MessageBox.Show($"确定回退到备份 {b.Id}？\n\n目标文件：{b.OriginalPath}\n\n回退前会自动为当前文件再保存一份快照。", "确认回退", MessageBoxButton.YesNo, MessageBoxImage.Warning);
			if (res != MessageBoxResult.Yes) return;
			try {
				backups.Restore(b.Id);
				MessageBox.Show("已回退文件。若 dnSpy 内存中的文档未刷新，可使用 reload_assembly 工具或重新打开程序集。", "回退完成", MessageBoxButton.OK, MessageBoxImage.Information);
				Refresh();
			}
			catch (Exception ex) {
				MessageBox.Show("回退失败: " + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}
	}
}
